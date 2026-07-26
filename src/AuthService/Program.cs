using System.Security.Cryptography;
using AuthService.Data;
using AuthService.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;

const string ServiceName = "AuthService";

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

builder.Services.AddDbContext<AuthDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("AuthDb"),
        npgsql => npgsql.MigrationsHistoryTable("__AuthServiceMigrationsHistory")));

builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

// Only this service ever sees the private key -- it lives in User Secrets,
// never committed. Booking Service (and anything else that needs to validate
// a token) only ever gets the corresponding public key.
builder.Services.AddSingleton(_ =>
{
    var rsa = RSA.Create();
    rsa.ImportFromPem(builder.Configuration["Auth:JwtPrivateKey"]);
    return new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256);
});

builder.Services.AddHealthChecks();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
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

app.UseAuthorization();

app.MapHealthChecks("/health");
app.MapControllers();

app.Run();
