using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

const string CorrelationIdHeader = "X-Correlation-Id";
const string ServiceName = "ApiGateway";

var builder = WebApplication.CreateBuilder(args);

// The appsettings.json "Console:FormatterOptions:IncludeScopes" config key
// alone did not actually turn scopes on when tested empirically -- configuring
// it directly in code is what reliably works.
builder.Logging.AddSimpleConsole(options => options.IncludeScopes = true);

// Ships logs to Loki and traces to Tempo, both via the OTLP protocol -- see
// EventService/Program.cs for the fuller explanation. AddHttpClientInstrumentation
// is the one addition specific to the Gateway: YARP forwards requests using
// HttpClient internally, and that's the outbound call that creates the
// intermediate span sitting between the Gateway's own incoming-request span
// and the backend's -- the one we could only speculate about earlier when
// checking TraceId/SpanId/ParentId by hand, with no way to actually see it.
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
        .AddHttpClientInstrumentation()
        .AddOtlpExporter(otlp =>
        {
            otlp.Endpoint = new Uri(builder.Configuration["Otel:TempoOtlpEndpoint"] ?? "http://localhost:4317");
            otlp.Protocol = OtlpExportProtocol.Grpc;
        }));

var permitLimit = builder.Configuration.GetValue("RateLimiting:PermitLimit", 100);
var windowSeconds = builder.Configuration.GetValue("RateLimiting:WindowSeconds", 60);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Global: applies to every proxied request, partitioned per client IP —
    // the standard way to rate-limit anonymous traffic when there's no real
    // auth yet to identify a client by anything more meaningful.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(clientKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSeconds),
            QueueLimit = 0
        });
    });

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = windowSeconds.ToString();
        await context.HttpContext.Response.WriteAsync(
            "Too many requests. Please try again later.", cancellationToken);
    };
});

// No frontend exists yet -- allowed origins are just the common local React
// dev server ports (Vite, Create React App) until a real one picks a port.
// Only origins listed here can read a response's *body* via JS; the browser
// enforces that client-side based on the Access-Control-Allow-Origin header
// this policy controls.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader() // needed for Authorization: Bearer ... and Content-Type: application/json
            .AllowAnyMethod()
            // Lets frontend JS read this specific response header -- browsers
            // hide all but a small "safe" set of response headers from JS by
            // default, and X-Correlation-Id isn't one of them.
            .WithExposedHeaders(CorrelationIdHeader);
        // No AllowCredentials(): auth here is a bearer token the client sends
        // explicitly, not a cookie the browser attaches automatically, so
        // there's nothing that needs credentialed-CORS mode.
    });
});

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

// The entry point for correlation ids: preserve one if the caller already
// sent it (lets an automated test or another system pass its own id
// through), otherwise mint a fresh one here. Setting it on the *request*
// (not just the response) is what makes YARP forward it to whichever
// backend ends up handling this -- YARP proxies request headers through by
// default, so nothing else needs to be configured for that to happen.
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers.TryGetValue(CorrelationIdHeader, out var existing)
        ? existing.ToString()
        : Guid.NewGuid().ToString();

    context.Request.Headers[CorrelationIdHeader] = correlationId;

    // OnStarting runs at the last possible moment before headers are actually
    // sent -- i.e. after YARP has already copied the proxied backend's own
    // response headers onto this response. Setting it here (rather than
    // before calling next()) guarantees exactly one value: YARP's header copy
    // uses an append-style copy (it has to, to handle multi-value headers
    // like Set-Cookie correctly), so setting it earlier produced a duplicate
    // -- the backend's own copy of this same header, plus this one.
    context.Response.OnStarting(() =>
    {
        context.Response.Headers[CorrelationIdHeader] = correlationId;
        return Task.CompletedTask;
    });

    using (app.Logger.BeginScope("CorrelationId:{CorrelationId}", correlationId))
    {
        await next(context);
    }
});

// Before the rate limiter: CORS preflight (OPTIONS) requests are just the
// browser asking permission, not a real call a client is making on purpose --
// they shouldn't eat into a legitimate client's rate-limit budget, and
// UseCors() short-circuits a preflight itself, so it never even reaches
// YARP/the backend.
app.UseCors();

app.UseRateLimiter();

app.MapReverseProxy();

app.Run();
