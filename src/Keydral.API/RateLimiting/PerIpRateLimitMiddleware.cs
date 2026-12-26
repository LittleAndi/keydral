using System.Threading.RateLimiting;

namespace Keydral.API.RateLimiting;

/// <summary>
/// Middleware that applies the per-IP limit. Each request takes exactly one permit from the
/// partition of its source address (the /64 prefix for IPv6). A rejected request gets a 429 and goes no further;
/// it is counted in <see cref="PerIpRejectionSummary"/>.
/// </summary>
public sealed class PerIpRateLimitMiddleware
{
    private readonly RequestDelegate _next;
    private readonly PartitionedRateLimiter<HttpContext> _perIpLimiter;
    private readonly PerIpRejectionSummary _rejections;

    public PerIpRateLimitMiddleware(
        RequestDelegate next,
        PartitionedRateLimiter<HttpContext> perIpLimiter,
        PerIpRejectionSummary rejections)
    {
        _next = next;
        _perIpLimiter = perIpLimiter;
        _rejections = rejections;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        using var lease = _perIpLimiter.AttemptAcquire(context);

        if (lease.IsAcquired)
        {
            await _next(context);
            return;
        }

        _rejections.Record(RateLimitingExtensions.GetPerIpKey(context));
        await RateLimitingExtensions.WriteRejectionAsync(context, lease, context.RequestAborted);
    }
}

/// <summary>
/// Extension methods for the per-IP rate-limit middleware.
/// </summary>
public static class PerIpRateLimitMiddlewareExtensions
{
    /// <summary>
    /// Adds <see cref="PerIpRateLimitMiddleware"/> to the pipeline. Must be placed
    /// <em>before</em> audit logging and authentication so that it covers every request.
    /// Does nothing when rate limiting is disabled.
    /// </summary>
    public static IApplicationBuilder UsePerIpRateLimit(this IApplicationBuilder app)
    {
        var perIpLimiter = app.ApplicationServices
            .GetKeyedService<PartitionedRateLimiter<HttpContext>>(RateLimitingExtensions.PerIpLimiterKey);

        return perIpLimiter == null
            ? app
            : app.UseMiddleware<PerIpRateLimitMiddleware>(perIpLimiter);
    }
}
