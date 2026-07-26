using System.Security.Cryptography;
using BookingService;
using BookingService.Data;
using BookingService.RealTime;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;
using StackExchange.Redis;
using Stripe;

const string ServiceName = "BookingService";

var builder = WebApplication.CreateBuilder(args);

// The appsettings.json "Console:FormatterOptions:IncludeScopes" config key
// alone did not actually turn scopes on when tested empirically -- configuring
// it directly in code is what reliably works.
builder.Logging.AddSimpleConsole(options => options.IncludeScopes = true);

// Ships logs to Loki and traces to Tempo, both via the OTLP protocol -- see
// EventService/Program.cs for the fuller explanation, identical here.
builder.Logging.AddOpenTelemetry(options =>
{
    options.IncludeScopes = true;
    options.IncludeFormattedMessage = true;
    options.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(ServiceName));
    options.AddOtlpExporter(otlp =>
    {
        otlp.Endpoint = new Uri(builder.Configuration["Otel:LokiOtlpEndpoint"] ?? "http://localhost:3100/otlp/v1/logs");
        otlp.Protocol = OtlpExportProtocol.HttpProtobuf;
    });
});

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(ServiceName))
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter(otlp =>
        {
            otlp.Endpoint = new Uri(builder.Configuration["Otel:TempoOtlpEndpoint"] ?? "http://localhost:4317");
            otlp.Protocol = OtlpExportProtocol.Grpc;
        }));

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Without this, "sub" gets silently remapped to a legacy long-form
        // claim URI (leftover from WS-Federation-era claims systems), so
        // FindFirstValue(JwtRegisteredClaimNames.Sub) would find nothing.
        options.MapInboundClaims = false;

        var rsa = RSA.Create();
        rsa.ImportFromPem(builder.Configuration["Auth:JwtPublicKey"]);

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new RsaSecurityKey(rsa),
            ValidateIssuer = false,
            ValidateAudience = false
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddDbContext<BookingDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("BookingDb"),
        npgsql => npgsql.MigrationsHistoryTable("__BookingServiceMigrationsHistory")));

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Redis")!));

builder.Services.AddSingleton<IStripeClient>(new StripeClient(builder.Configuration["Stripe:SecretKey"]));
builder.Services.AddScoped<PaymentIntentService>();

builder.Services.AddHostedService<QueueAdmissionService>();

builder.Services.AddSingleton<SeatUpdatePublisher>();
builder.Services.AddHostedService<TicketLockExpiryListener>();

builder.Services.AddHealthChecks();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
    await db.Database.MigrateAsync();
}

const string CorrelationIdHeader = "X-Correlation-Id";

// Reads the id the Gateway generated (or preserved) for this request. Also
// generates its own if missing entirely -- this service is still directly
// reachable on its own port, not only through the Gateway, so it can't
// assume the header is always there.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers.TryGetValue(CorrelationIdHeader, out var existing)
        ? existing.ToString()
        : Guid.NewGuid().ToString();

    context.Response.Headers[CorrelationIdHeader] = correlationId;

    using (app.Logger.BeginScope("CorrelationId:{CorrelationId}", correlationId))
    {
        await next(context);
    }
});

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health");
app.MapControllers();

app.Run();
