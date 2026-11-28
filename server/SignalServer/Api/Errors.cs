using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace SignalServer.Api;

/// <summary>Unified REST error envelope (docs/05 §7).</summary>
public static class Errors
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static IResult Http(int statusCode, string code, string message,
        int? retryAfterSec = null) =>
        Results.Json(new
        {
            error = new { code, message, retryAfterSec },
        }, Options, statusCode: statusCode);

    public static IResult BadRequest(string message) =>
        Http(400, "invalid_request", message);

    public static IResult Unauthorized(string code, string message) =>
        Http(401, code, message);

    public static IResult Forbidden(string code, string message) =>
        Http(403, code, message);

    public static IResult NotFound(string code, string message) =>
        Http(404, code, message);

    public static IResult Conflict(string code, string message) =>
        Http(409, code, message);

    public static IResult Locked(string message, int retryAfterSec) =>
        Http(423, "locked_out", message, retryAfterSec);

    public static IResult RateLimited(int retryAfterSec) =>
        Http(429, "rate_limited", "Too many requests.", retryAfterSec);
}

/// <summary>
/// Rate-limit policies per docs/05 §3 / docs/04 §6, all partitioned per client IP and
/// rejecting with the error envelope including retryAfterSec.
/// Every policy uses a fixed 1-minute window (all protocol limits are "per minute").
/// </summary>
public static class RateLimitPolicies
{
    public const string PairingCode = "pairing-code";      // 5/min per IP
    public const string PairingJoin = "pairing-join";      // 10/min per IP
    public const string AuthToken = "auth-token";          // 10/min per IP
    public const string PairingDecide = "pairing-decide";  // 10/min per IP
    public const string Mfa = "mfa";                       // 10/min per IP
    public const string SessionStop = "session-stop";      // 20/min per IP
    public const string Read = "read";                     // 60/min per IP

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    // First-request timestamp per partition, used to compute retryAfterSec on 429
    // (.NET 8 does not expose RetryAfter metadata from the fixed-window limiter).
    private static readonly ConcurrentDictionary<string, DateTimeOffset> WindowStarts =
        new(StringComparer.Ordinal);

    public static void AddPhoneBridgePolicies(this RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        AddFixedWindow(options, PairingCode, permitLimit: 5);
        AddFixedWindow(options, PairingJoin, permitLimit: 10);
        AddFixedWindow(options, AuthToken, permitLimit: 10);
        AddFixedWindow(options, PairingDecide, permitLimit: 10);
        AddFixedWindow(options, Mfa, permitLimit: 10);
        AddFixedWindow(options, SessionStop, permitLimit: 20);
        AddFixedWindow(options, Read, permitLimit: 60);

        options.OnRejected = async (context, cancellationToken) =>
        {
            int retryAfterSec = (int)Math.Ceiling(Window.TotalSeconds);
            string key = context.HttpContext.Connection.RemoteIpAddress?.ToString()
                ?? "unknown";
            if (WindowStarts.TryGetValue(key, out DateTimeOffset start))
            {
                double remaining = (start + Window - DateTimeOffset.UtcNow).TotalSeconds;
                retryAfterSec = Math.Max(1, (int)Math.Ceiling(remaining));
            }
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.HttpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "rate_limited",
                    message = "Rate limit exceeded.",
                    retryAfterSec,
                },
            }, cancellationToken);
        };
    }

    private static void AddFixedWindow(RateLimiterOptions options, string name, int permitLimit)
    {
        options.AddPolicy(name, httpContext =>
        {
            string key = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            DateTimeOffset now = DateTimeOffset.UtcNow;
            WindowStarts.AddOrUpdate(key, now,
                (_, existing) => now - existing >= Window ? now : existing);

            return RateLimitPartition.GetFixedWindowLimiter(key, _ =>
                new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitLimit,
                    Window = Window,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                });
        });
    }
}
