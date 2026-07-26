using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// The appsettings.json "Console:FormatterOptions:IncludeScopes" config key
// alone did not actually turn scopes on when tested empirically -- configuring
// it directly in code is what reliably works.
builder.Logging.AddSimpleConsole(options => options.IncludeScopes = true);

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

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

const string CorrelationIdHeader = "X-Correlation-Id";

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

app.UseRateLimiter();

app.MapReverseProxy();

app.Run();
