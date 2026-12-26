using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;

namespace Keydral.API.Networking;

/// <summary>
/// Reverse proxies whose <c>X-Forwarded-For</c> header is trusted.
/// </summary>
public class ReverseProxyOptions
{
    public const string SectionName = "ReverseProxy";

    /// <summary>
    /// Addresses (<c>10.0.0.5</c>) and CIDR networks (<c>10.0.1.0/28</c>) of trusted proxies.
    /// When empty, <c>X-Forwarded-For</c> is ignored.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = new();

    /// <summary>
    /// Validate the configuration and return the trusted networks. A single address is a
    /// network of one.
    /// </summary>
    internal List<IPNetwork> GetTrustedNetworks()
    {
        var networks = new List<IPNetwork>();

        foreach (var entry in TrustedProxies)
        {
            if (!TryParseNetwork(entry, out var network))
                throw new InvalidOperationException(
                    $"{SectionName}:TrustedProxies contains an invalid IP address or CIDR network: '{entry}'");

            // A /0 network would let every client choose its own address.
            if (network.PrefixLength == 0)
                throw new InvalidOperationException(
                    $"{SectionName}:TrustedProxies must not contain a network that covers all addresses: '{entry}'");

            networks.Add(network);
        }

        return networks;
    }

    private static bool TryParseNetwork(string? entry, out IPNetwork network)
    {
        network = default;

        var parts = (entry ?? string.Empty).Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var original) || !ClientAddress.TryParse(parts[0], out var address))
            return false;

        var maxPrefix = address.GetAddressBytes().Length * 8;
        if (parts.Length == 1)
        {
            network = new IPNetwork(address, maxPrefix);
            return true;
        }

        // The base address must be the first address of the network: 10.0.0.5/24 is more likely a typo.
        if (!IPNetwork.TryParse(entry, out var parsed) || !parsed.BaseAddress.Equals(original))
            return false;

        // ::ffff:10.0.0.0/104 is 10.0.0.0/8
        var prefix = original.IsIPv4MappedToIPv6 ? parsed.PrefixLength - 96 : parsed.PrefixLength;
        if (prefix < 0)
            return false;

        network = new IPNetwork(address, prefix);
        return true;
    }
}

/// <summary>
/// Extension methods for running the API behind trusted reverse proxies.
/// </summary>
public static class ReverseProxyExtensions
{
    /// <summary>
    /// Reads and validates <see cref="ReverseProxyOptions"/> and applies it to the framework's
    /// forwarded headers middleware.
    /// </summary>
    public static IServiceCollection AddTrustedProxies(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(ReverseProxyOptions.SectionName);
        ClientAddress.EnsureList(section.GetSection(nameof(ReverseProxyOptions.TrustedProxies)));

        var reverseProxyOptions = new ReverseProxyOptions();
        section.Bind(reverseProxyOptions);
        var trustedNetworks = reverseProxyOptions.GetTrustedNetworks();

        // PostConfigure, because ASPNETCORE_FORWARDEDHEADERS_ENABLED=true makes the framework add the
        // middleware by itself and trust X-Forwarded-For from every sender. This runs after that setup.
        services.PostConfigure<ForwardedHeadersOptions>(options =>
        {
            if (trustedNetworks.Count == 0)
            {
                // With no known proxies the middleware would trust everyone, so turn the header off.
                options.ForwardedHeaders &= ~ForwardedHeaders.XForwardedFor;
                return;
            }

            options.ForwardedHeaders |= ForwardedHeaders.XForwardedFor;

            // Remove the default loopback entries: only configured proxies are trusted.
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var network in trustedNetworks)
                options.KnownIPNetworks.Add(network);

            // No fixed limit, so that chained proxies work. The header is read from the right, and
            // reading stops at the first address that is not a trusted proxy. That address was added
            // by a trusted proxy; anything to the left of it came from the client and is ignored.
            options.ForwardLimit = null;
        });

        services.AddSingleton(reverseProxyOptions);

        return services;
    }

    /// <summary>
    /// Replaces the connection's remote address with the client address from <c>X-Forwarded-For</c>
    /// when the request comes from a trusted proxy. Must be placed before everything that uses the
    /// client address. Does nothing when no proxies are configured.
    /// </summary>
    public static WebApplication UseTrustedProxies(this WebApplication app)
    {
        if (app.Services.GetRequiredService<ReverseProxyOptions>().TrustedProxies.Count > 0)
        {
            app.UseForwardedHeaders();
        }
        else if (string.Equals(app.Configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            app.Logger.LogWarning(
                "ASPNETCORE_FORWARDEDHEADERS_ENABLED is set, but X-Forwarded-For is ignored because {Setting} is empty",
                $"{ReverseProxyOptions.SectionName}:{nameof(ReverseProxyOptions.TrustedProxies)}");
        }

        return app;
    }
}
