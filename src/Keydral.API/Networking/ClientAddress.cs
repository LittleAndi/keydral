using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Keydral.API.Networking;

/// <summary>
/// Normalizes and parses client addresses, so that limits, whitelists and logs agree on them.
/// </summary>
internal static class ClientAddress
{
    /// <summary>Name used when a connection has no remote address (for example TestServer).</summary>
    public const string Unknown = "unknown";

    /// <summary>NAT64 well-known prefix (RFC 6052). The last 32 bits hold the client's IPv4 address.</summary>
    private static readonly IPNetwork Nat64Prefix = IPNetwork.Parse("64:ff9b::/96");

    /// <summary>
    /// Turns an IPv4-mapped IPv6 address (<c>::ffff:a.b.c.d</c>), which dual-stack sockets report
    /// for IPv4 clients, into plain IPv4. Other addresses are returned unchanged.
    /// </summary>
    public static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// Key that identifies one client: the full address for IPv4 and the /64 prefix for IPv6,
    /// because a single IPv6 client normally controls a whole /64. The scope id is kept, so
    /// link-local clients on different interfaces have different keys. NAT64 addresses
    /// (<c>64:ff9b::/96</c>) also use the full address, because each one is a separate IPv4 client.
    /// They are not turned into IPv4, so they never match an IPv4 whitelist entry.
    /// </summary>
    public static string GetPartitionKey(IPAddress? address)
    {
        if (address == null)
            return Unknown;

        address = Normalize(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || Nat64Prefix.Contains(address))
            return address.ToString();

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return $"{new IPAddress(bytes, address.ScopeId)}/64";
    }

    /// <summary>
    /// Parses a complete address and normalizes it. Shorthand that <see cref="IPAddress"/> accepts,
    /// such as <c>10.1</c>, octal parts or <c>[::1]:443</c>, is rejected.
    /// </summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        if (!IPAddress.TryParse(value, out var parsed) || value.Contains('['))
            return false;

        if (parsed.AddressFamily == AddressFamily.InterNetwork && parsed.ToString() != value)
            return false;

        address = Normalize(parsed);
        return true;
    }

    /// <summary>
    /// Throws when a list setting has been given a single value, which would otherwise bind as an empty list.
    /// </summary>
    public static void EnsureList(IConfigurationSection section)
    {
        if (!string.IsNullOrEmpty(section.Value))
            throw new InvalidOperationException(
                $"{section.Path} must be a list. In environment variables, use {section.Path.Replace(":", "__")}__0, __1 and so on");
    }
}
