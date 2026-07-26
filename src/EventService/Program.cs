using Elastic.Clients.Elasticsearch;
using EventService.Data;
using EventService.Search;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;

const string ServiceName = "EventService";

var builder = WebApplication.CreateBuilder(args);

// The appsettings.json "Console:FormatterOptions:IncludeScopes" config key
// alone did not actually turn scopes on when tested empirically -- configuring
// it directly in code is what reliably works.
builder.Logging.AddSimpleConsole(options => options.IncludeScopes = true);

// Ships logs to Loki and traces to Tempo, both via the OTLP protocol -- no
// collector in between, each service exports directly, proportionate to
// running 4 local services rather than a real fleet. AddAspNetCoreInstrumentation
// auto-creates a span per incoming request; the CorrelationId scope set by our
// own middleware below rides along as a log attribute for free, since
// IncludeScopes picks up whatever's on the ambient scope stack.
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

builder.Services.AddDbContext<EventDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("EventDb")));

builder.Services.AddSingleton(_ =>
{
    var settings = new ElasticsearchClientSettings(new Uri(builder.Configuration["Elasticsearch:Url"]!))
        .DefaultIndex(EventSearchSyncService.IndexName);
    return new ElasticsearchClient(settings);
});

builder.Services.AddHostedService<EventSearchSyncService>();

builder.Services.AddHealthChecks();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();

    // Dev-only convenience: auto-apply pending migrations and seed test data on
    // startup. A real deployment would run migrations as a separate release step
    // instead, so multiple app instances starting at once can't race each other
    // to migrate the same database.
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<EventDbContext>();
    await db.Database.MigrateAsync();
    await DbSeeder.SeedAsync(db);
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
