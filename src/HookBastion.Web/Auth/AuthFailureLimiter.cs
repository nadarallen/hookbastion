using System.Globalization;
using System.Threading.RateLimiting;
using HookBastion.Web.Api;

namespace HookBastion.Web.Auth;

/// <summary>
/// Limits failed authentication (401 and 403) per client address. A client that has used up its window
/// is turned away before authentication runs, so guessing keys costs it nothing but costs us no database
/// lookups either.
/// </summary>
public sealed class AuthFailureLimiter : IMiddleware, IDisposable
{
    private const int DefaultPerMinute = 20;

    private readonly PartitionedRateLimiter<HttpContext> _limiter;

    /// <summary>Reads <c>RateLimits:AuthFailuresPerMinute</c> (default 20).</summary>
    public AuthFailureLimiter(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int limit = int.TryParse(
            configuration["RateLimits:AuthFailuresPerMinute"],
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int configured) && configured > 0 ? configured : DefaultPerMinute;

        _limiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    }

    /// <summary>Runs the rest of the pipeline unless this client has failed too often.</summary>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // Asking for zero permits checks that some are left without spending one.
        using (RateLimitLease check = _limiter.AttemptAcquire(context, 0))
        {
            if (!check.IsAcquired)
            {
                TimeSpan wait = check.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter)
                    ? retryAfter
                    : TimeSpan.FromMinutes(1);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await Problems.CreateProblemResult(context, StatusCodes.Status429TooManyRequests).ExecuteAsync(context);
                return;
            }
        }

        await next(context);

        if (context.Items.ContainsKey(ApiKeyAuthenticationHandler.RejectedKeyItem)
            || context.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            _limiter.AttemptAcquire(context).Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _limiter.Dispose();
}
