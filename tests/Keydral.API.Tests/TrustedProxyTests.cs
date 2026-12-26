using System.Net;
using Keydral.API.Networking;

namespace Keydral.API.Tests;

/// <summary>
/// Integration tests for the client address behind reverse proxies.
/// </summary>
public class TrustedProxyTests
{
    private const string Proxy = "10.0.0.5";
    private const string ClientA = "192.0.2.1";
    private const string ClientB = "192.0.2.2";
    private const string Spoofed = "203.0.113.9";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoConfiguredProxies_HeaderHasNoEffect(bool frameworkSwitch)
    {
        await using var factory = CreateFactory(frameworkSwitch);
        using var client = factory.CreateClientFrom(Proxy, "not-a-valid-token");

        var first = await SendAsync(client, "203.0.113.1");
        var second = await SendAsync(client, "203.0.113.2");
        var third = await SendAsync(client, "203.0.113.3");

        Assert.Equal(HttpStatusCode.Unauthorized, first);
        Assert.Equal(HttpStatusCode.Unauthorized, second);
        Assert.Equal(HttpStatusCode.TooManyRequests, third);
        Assert.Equal([Proxy, Proxy], factory.AuditAddresses);
    }

    [Theory]
    [InlineData(Proxy, Proxy)]
    [InlineData("10.0.0.0/28", Proxy)]
    [InlineData("::ffff:10.0.0.0/124", Proxy)]
    [InlineData(Proxy, "::ffff:10.0.0.5")]
    [InlineData("2001:db8:5::/64", "2001:db8:5::7")]
    public async Task TrustedProxy_ClientsHaveSeparateLimits(string entry, string proxyAddress)
    {
        await using var factory = CreateFactory(frameworkSwitch: false, entry);
        using var proxy = factory.CreateClientFrom(proxyAddress, "not-a-valid-token");

        await SendAsync(proxy, ClientA);
        await SendAsync(proxy, ClientA);
        var overLimit = await SendAsync(proxy, ClientA);
        var otherClient = await SendAsync(proxy, ClientB);

        Assert.Equal(HttpStatusCode.TooManyRequests, overLimit);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient);
        Assert.Equal([ClientA, ClientA, ClientB], factory.AuditAddresses);
    }

    [Theory]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1")]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public async Task AuditEntries_HaveOneFormatPerSourceAddress(string address, string recorded)
    {
        await using var factory = CreateFactory(frameworkSwitch: false);
        using var client = factory.CreateClientFrom(address, "not-a-valid-token");

        await client.GetAsync("/api/secrets");

        Assert.Equal([recorded], factory.AuditAddresses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntrustedSender_HeaderIsIgnored(bool frameworkSwitch)
    {
        await using var factory = CreateFactory(frameworkSwitch, Proxy);
        using var direct = factory.CreateClientFrom(ClientA, "not-a-valid-token");
        using var loopback = factory.CreateClientFrom("127.0.0.1", "not-a-valid-token");

        await SendAsync(direct, Spoofed);
        await SendAsync(loopback, Spoofed);

        Assert.Equal([ClientA, "127.0.0.1"], factory.AuditAddresses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValuesAheadOfTheAppendedAddress_AreIgnored(bool frameworkSwitch)
    {
        await using var factory = CreateFactory(frameworkSwitch, Proxy);
        using var proxy = factory.CreateClientFrom(Proxy, "not-a-valid-token");

        await SendAsync(proxy, $"203.0.113.1, {ClientA}");
        await SendAsync(proxy, $"{Proxy}, {ClientA}");
        var overLimit = await SendAsync(proxy, $"203.0.113.3, {ClientA}");

        Assert.Equal(HttpStatusCode.TooManyRequests, overLimit);
        Assert.Equal([ClientA, ClientA], factory.AuditAddresses);
    }

    [Fact]
    public async Task ChainedTrustedProxies_ResolveToTheClient()
    {
        await using var factory = CreateFactory(frameworkSwitch: false, Proxy, "10.0.0.6");
        using var proxy = factory.CreateClientFrom(Proxy, "not-a-valid-token");

        await SendAsync(proxy, $"{Spoofed}, {ClientA}, 10.0.0.6");

        Assert.Equal([ClientA], factory.AuditAddresses);
    }

    [Theory]
    [InlineData("ReverseProxy:TrustedProxies:0", "ingress.example.com")]
    [InlineData("ReverseProxy:TrustedProxies:0", "")]
    [InlineData("ReverseProxy:TrustedProxies:0", "10.1")]
    [InlineData("ReverseProxy:TrustedProxies:0", "10.0.0.5/24")]
    [InlineData("ReverseProxy:TrustedProxies:0", "10.0.0.0/33")]
    [InlineData("ReverseProxy:TrustedProxies:0", "10.0.0.0/8/8")]
    [InlineData("ReverseProxy:TrustedProxies:0", "0.0.0.0/0")]
    [InlineData("ReverseProxy:TrustedProxies:0", "::/0")]
    [InlineData("ReverseProxy:TrustedProxies:0", "::ffff:0:0/96")]
    [InlineData("ReverseProxy:TrustedProxies", "10.0.0.5")]
    public async Task InvalidConfiguration_FailsAtStartup(string key, string value)
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 2, settings: new() { [key] = value });

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("ReverseProxy:TrustedProxies", exception.Message);
    }

    private static PerIpTestFactory CreateFactory(bool frameworkSwitch, params string[] trustedProxies)
    {
        // ForwardedHeaders_Enabled is the key that ASPNETCORE_FORWARDEDHEADERS_ENABLED sets.
        var settings = new Dictionary<string, string> { ["ForwardedHeaders_Enabled"] = frameworkSwitch.ToString() };
        for (var i = 0; i < trustedProxies.Length; i++)
            settings[$"{ReverseProxyOptions.SectionName}:{nameof(ReverseProxyOptions.TrustedProxies)}:{i}"] = trustedProxies[i];

        return new PerIpTestFactory(perIpLimit: 2, settings: settings);
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/secrets");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
