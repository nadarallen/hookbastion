using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using HookBastion.Web.Auth;
using Microsoft.AspNetCore.RateLimiting;

namespace HookBastion.Web.Api;

/// <summary>
/// Fixed one-minute windows per API key (SEC-009).
/// </summary>
public static class RateLimiting
{
    /// <summary>Publishing messages (<c>POST /api/v1/messages</c>).</summary>
    public const string Publish = "publish";

    /// <summary>All other API routes.</summary>
    public const string Admin = "admin";

    /// <summary>Registers the rate-limit policies; limits come from <c>RateLimits:*</c>.</summary>
    public static IServiceCollection AddHookBastionRateLimiting(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                TimeSpan wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter)
                    ? retryAfter
                    : TimeSpan.FromMinutes(1);
                context.HttpContext.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await Problems.CreateProblemResult(context.HttpContext, StatusCodes.Status429TooManyRequests)
                    .ExecuteAsync(context.HttpContext);
            };
            AddPolicy(options, Publish, "PublishPerMinute", 600);
            AddPolicy(options, Admin, "AdminPerMinute", 120);
        });

    private static void AddPolicy(RateLimiterOptions options, string name, string setting, int fallback) =>
        options.AddPolicy(name, context =>
        {
            string caller = context.User.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaim)
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = ReadLimit(context.RequestServices.GetRequiredService<IConfiguration>(), setting, fallback),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
        });

    private static int ReadLimit(IConfiguration configuration, string setting, int fallback) =>
        int.TryParse(configuration[$"RateLimits:{setting}"], NumberStyles.None, CultureInfo.InvariantCulture, out int limit)
        && limit > 0
            ? limit
            : fallback;
}
