using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Keydral.API.Networking;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Keydral.API.RateLimiting;

/// <summary>
/// Configuration for a named rate-limit policy, populated from appsettings.json.
/// </summary>
/// <param name="PermitLimit">Maximum requests allowed per window.</param>
/// <param name="WindowSeconds">Sliding window length in seconds.</param>
public sealed record RateLimitPolicyInfo(int PermitLimit, int WindowSeconds);

/// <summary>
/// Singleton lookup table from policy name to <see cref="RateLimitPolicyInfo"/>.
/// Registered as a DI factory so that test overrides (via ConfigureServices) are picked up
/// before any rate limiters are constructed.
/// </summary>
public sealed class RateLimitPolicyStore
{
    private readonly IReadOnlyDictionary<string, RateLimitPolicyInfo> _policies;

    public RateLimitPolicyStore(IReadOnlyDictionary<string, RateLimitPolicyInfo> policies)
        => _policies = policies;

    public bool TryGetPolicy(
        string name,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RateLimitPolicyInfo? policy)
        => _policies.TryGetValue(name, out policy);
}

/// <summary>
/// Metadata placed on endpoint groups to associate them with a named rate-limit policy.
/// The actual limits are resolved at runtime from <see cref="RateLimitPolicyStore"/>.
/// </summary>
/// <param name="PolicyName">Key into <see cref="RateLimitPolicyStore"/>.</param>
public sealed record EndpointRateLimitPolicy(string PolicyName);

/// <summary>
/// Extension methods for configuring API rate limiting.
/// </summary>
public static class RateLimitingExtensions
{
    // Policy name constants referenced by endpoint metadata and the header middleware.
    public const string GetSecretsPolicy   = "get-secrets";
    public const string PostSecretsPolicy  = "post-secrets";
    public const string GetAuditLogsPolicy = "get-audit-logs";

    /// <summary>DI key of the per-IP limiter used by <see cref="PerIpRateLimitMiddleware"/>.</summary>
    internal const string PerIpLimiterKey = "per-ip";

    /// <summary>
    /// Registers rate limiting services.
    ///
    /// Two limiters are applied at different points in the pipeline:
    ///   1. Per-IP sliding-window limiter  – protects against DDoS / noisy neighbours.
    ///      Applied by <c>UsePerIpRateLimit()</c>, before audit logging and authentication.
    ///   2. Per-endpoint per-user limiter  – enforces fair-usage quotas.
    ///      Applied by <c>UseRateLimiter()</c>, after authentication.
    ///
    /// All limiters are registered as lazy DI factories so that test suites can replace
    /// <see cref="RateLimitPolicyStore"/> in ConfigureServices before the first request.
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection("RateLimiting");

        // Always register AddRateLimiter so that app.UseRateLimiter() is safe to call
        // unconditionally in Program.cs, regardless of the Enabled flag.
        // When disabled, no GlobalLimiter is configured, making it a transparent pass-through.
        services.AddRateLimiter(opts =>
        {
            opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            opts.OnRejected = (ctx, ct) => new ValueTask(WriteRejectionAsync(ctx.HttpContext, ctx.Lease, ct));

            // GlobalLimiter is set lazily by GlobalLimiterConfigurator (IPostConfigureOptions)
            // to allow DI-resolved dependencies (perEndpointLimiter) to be overridden in tests.
        });

        if (!section.GetValue("Enabled", true))
            return services; // UseRateLimiter will be a transparent pass-through

        // ---- per-endpoint policy store (lazy factory — replaceable in tests) ----------
        // Reads from IConfiguration at first resolve time, NOT at registration time.
        services.AddSingleton<RateLimitPolicyStore>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>().GetSection("RateLimiting");
            return new RateLimitPolicyStore(new Dictionary<string, RateLimitPolicyInfo>
            {
                [GetSecretsPolicy]   = new(cfg.GetValue("SecretsGet:PermitLimit",   100),
                                           cfg.GetValue("SecretsGet:WindowSeconds",  60)),
                [PostSecretsPolicy]  = new(cfg.GetValue("SecretsPost:PermitLimit",   10),
                                           cfg.GetValue("SecretsPost:WindowSeconds",  60)),
                [GetAuditLogsPolicy] = new(cfg.GetValue("AuditLogsGet:PermitLimit",  50),
                                           cfg.GetValue("AuditLogsGet:WindowSeconds", 60)),
            });
        });

        // ---- per-endpoint per-user limiter (lazy factory — replaceable in tests) ------
        // Reads RateLimitPolicyStore from DI on first resolve so test overrides apply.
        services.AddSingleton<PartitionedRateLimiter<HttpContext>>(sp =>
        {
            var policyStore = sp.GetRequiredService<RateLimitPolicyStore>();

            return PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var policyName = context.GetEndpoint()
                    ?.Metadata.GetMetadata<EndpointRateLimitPolicy>()
                    ?.PolicyName;

                if (policyName == null || !policyStore.TryGetPolicy(policyName, out var policyInfo))
                    return RateLimitPartition.GetNoLimiter("no-policy");

                var userId  = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                           ?? context.User?.FindFirst("sub")?.Value;
                var userKey = userId != null ? $"user:{userId}" : $"ip:{GetPerIpKey(context)}";

                return RateLimitPartition.GetSlidingWindowLimiter(
                    $"{policyName}:{userKey}",
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = policyInfo.PermitLimit,
                        Window = TimeSpan.FromSeconds(policyInfo.WindowSeconds),
                        SegmentsPerWindow = 6,
                        AutoReplenishment = true
                    });
            });
        });

        // ---- per-IP limiter -----------------------------------------------------------
        services.AddKeyedSingleton<PartitionedRateLimiter<HttpContext>>(
            PerIpLimiterKey,
            (sp, _) => CreatePerIpLimiter(sp.GetRequiredService<IConfiguration>().GetSection("RateLimiting")));
        services.AddSingleton<PerIpRejectionSummary>();
        services.AddHostedService(sp => sp.GetRequiredService<PerIpRejectionSummary>());

        // Register IPostConfigureOptions so GlobalLimiter can resolve DI services lazily.
        services.AddSingleton<IPostConfigureOptions<RateLimiterOptions>, GlobalLimiterConfigurator>();

        return services;
    }

    /// <summary>Per-IP partition key: the IPv4 address, or the /64 prefix of an IPv6 address.</summary>
    internal static string GetPerIpKey(HttpContext context)
        => ClientAddress.GetPartitionKey(context.Connection.RemoteIpAddress);

    /// <summary>Writes the 429 response shared by the per-IP and per-user limits.</summary>
    internal static async Task WriteRejectionAsync(HttpContext context, RateLimitLease lease, CancellationToken ct)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.ContentType = "application/json";

        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();
        else
            context.Response.Headers.RetryAfter = "60"; // default: retry in 60 s

        await context.Response.WriteAsync(
            "{\"type\":\"https://tools.ietf.org/html/rfc6585#section-4\"," +
            "\"title\":\"Too Many Requests\",\"status\":429," +
            "\"detail\":\"Rate limit exceeded. Please try again later.\"}",
            ct);
    }

    private static PartitionedRateLimiter<HttpContext> CreatePerIpLimiter(IConfigurationSection section)
    {
        var (whitelistedIps, whitelistUnknown) = ReadWhitelist(section.GetSection("WhitelistedIPs"));

        int perIpLimit = section.GetValue("PerIp:PermitLimit", 1000);
        int perIpWindow = section.GetValue("PerIp:WindowSeconds", 60);

        return PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            // The whitelist is matched on the full address, never on the /64 used as partition key.
            var address = context.Connection.RemoteIpAddress;
            var isWhitelisted = address == null
                ? whitelistUnknown
                : whitelistedIps.Contains(ClientAddress.Normalize(address));

            if (isWhitelisted)
                return RateLimitPartition.GetNoLimiter("whitelisted");

            return RateLimitPartition.GetSlidingWindowLimiter(
                $"ip:{GetPerIpKey(context)}",
                _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = perIpLimit,
                    Window = TimeSpan.FromSeconds(perIpWindow),
                    SegmentsPerWindow = 6,
                    AutoReplenishment = true
                });
        });
    }

    private static (HashSet<IPAddress> Addresses, bool IncludesUnknown) ReadWhitelist(IConfigurationSection section)
    {
        ClientAddress.EnsureList(section);

        var addresses = new HashSet<IPAddress>();
        var includesUnknown = false;

        foreach (var entry in section.Get<string[]>() ?? [])
        {
            if (string.Equals(entry, ClientAddress.Unknown, StringComparison.OrdinalIgnoreCase))
                includesUnknown = true;
            else if (ClientAddress.TryParse(entry, out var address))
                addresses.Add(address);
            else
                throw new InvalidOperationException($"{section.Path} contains an invalid IP address: '{entry}'");
        }

        return (addresses, includesUnknown);
    }
}

/// <summary>
/// Configures <see cref="RateLimiterOptions.GlobalLimiter"/> lazily via
/// <see cref="IPostConfigureOptions{TOptions}"/> so that the per-endpoint limiter
/// is resolved from DI (enabling test overrides to take effect).
/// </summary>
internal sealed class GlobalLimiterConfigurator : IPostConfigureOptions<RateLimiterOptions>
{
    private readonly IServiceProvider _sp;

    public GlobalLimiterConfigurator(IServiceProvider sp)
    {
        _sp = sp;
    }

    public void PostConfigure(string? name, RateLimiterOptions options)
        => options.GlobalLimiter = _sp.GetRequiredService<PartitionedRateLimiter<HttpContext>>();
}
