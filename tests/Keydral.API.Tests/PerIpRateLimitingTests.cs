using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Keydral.API.RateLimiting;
using Keydral.API.Tests.Utilities;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Keydral.API.Tests;

/// <summary>
/// Integration tests for the per-IP limit and its position in the request pipeline.
/// </summary>
public class PerIpRateLimitingTests
{
    private const string AddressA = "192.0.2.1";
    private const string AddressB = "192.0.2.2";

    [Fact]
    public async Task InvalidTokens_Return401UpToLimit_Then429()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 5);
        using var client = factory.CreateClientFrom(AddressA, "not-a-valid-token");

        var statuses = await SendAsync(client, "/api/secrets", 8);

        Assert.All(statuses.Take(5), status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.All(statuses.Skip(5), status => Assert.Equal(HttpStatusCode.TooManyRequests, status));
    }

    [Fact]
    public async Task InvalidTokens_AuditEntriesStopAtLimit()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 5);
        using var client = factory.CreateClientFrom(AddressA, "not-a-valid-token");

        await SendAsync(client, "/api/secrets", 5);
        Assert.Equal(5, factory.AuditEntryCount);

        await SendAsync(client, "/api/secrets", 20);
        Assert.Equal(5, factory.AuditEntryCount);
    }

    [Fact]
    public async Task AuthenticatedUser_GetsFullUserQuota_AndUsesOnePerIpPermitPerRequest()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 10, perUserLimit: 4);
        using var user1 = factory.CreateClientFrom(AddressA, TestJwtTokenFactory.CreateToken("user-1"));
        using var user2 = factory.CreateClientFrom(AddressA, TestJwtTokenFactory.CreateToken("user-2"));

        // Requests 1-4: the full per-user quota, counted down one at a time.
        for (var remaining = 3; remaining >= 0; remaining--)
        {
            using var response = await user1.GetAsync("/api/secrets");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("4", Assert.Single(response.Headers.GetValues("X-RateLimit-Limit")));
            Assert.Equal(remaining.ToString(), Assert.Single(response.Headers.GetValues("X-RateLimit-Remaining")));
        }

        // Requests 5-6: rejected by the per-user limit, so they carry its headers and are audited.
        for (var i = 0; i < 2; i++)
        {
            using var response = await user1.GetAsync("/api/secrets");
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("0", Assert.Single(response.Headers.GetValues("X-RateLimit-Remaining")));
        }

        // Requests 7-10: another user at the same address still fits within the per-IP limit.
        var user2Statuses = await SendAsync(user2, "/api/secrets", 4);
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, user2Statuses);
        Assert.Equal(10, factory.AuditEntryCount);

        // Request 11: rejected by the per-IP limit, so no quota headers and no audit entry.
        using var rejected = await user2.GetAsync("/api/secrets");
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.False(rejected.Headers.Contains("X-RateLimit-Limit"));
        Assert.Equal(10, factory.AuditEntryCount);
    }

    [Fact]
    public async Task PerIpRejection_HasSameResponseAsPerUserRejection()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 2, perUserLimit: 1);
        using var client = factory.CreateClientFrom(AddressA, TestJwtTokenFactory.CreateToken("user-1"));

        await client.GetAsync("/api/secrets");
        using var perUser = await client.GetAsync("/api/secrets");
        using var perIp = await client.GetAsync("/api/secrets");

        Assert.True(perUser.Headers.Contains("X-RateLimit-Limit"));
        Assert.False(perIp.Headers.Contains("X-RateLimit-Limit"));
        Assert.Equal(HttpStatusCode.TooManyRequests, perUser.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, perIp.StatusCode);
        Assert.Equal(perUser.Content.Headers.ContentType, perIp.Content.Headers.ContentType);
        Assert.Equal(await perUser.Content.ReadAsStringAsync(), await perIp.Content.ReadAsStringAsync());
        Assert.NotNull(perIp.Headers.RetryAfter?.Delta);
        Assert.Equal(perUser.Headers.RetryAfter, perIp.Headers.RetryAfter);
    }

    [Fact]
    public async Task DifferentAddresses_HaveSeparateLimits()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 3);
        using var clientA = factory.CreateClientFrom(AddressA, "not-a-valid-token");
        using var clientB = factory.CreateClientFrom(AddressB, "not-a-valid-token");

        var statusesA = await SendAsync(clientA, "/api/secrets", 4);
        var statusesB = await SendAsync(clientB, "/api/secrets", 4);

        Assert.Equal(HttpStatusCode.TooManyRequests, statusesA[3]);
        Assert.All(statusesB.Take(3), status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statusesB[3]);
    }

    [Fact]
    public async Task HealthEndpoints_CountTowardsPerIpLimit()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 2);
        using var client = factory.CreateClientFrom(AddressA);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/alive")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task HttpsRedirects_CountTowardsPerIpLimit()
    {
        await using var factory = new PerIpTestFactory(
            perIpLimit: 2,
            settings: new() { ["HTTPS_PORT"] = "443" });
        using var client = factory.CreateClientFrom(AddressA);

        var statuses = await SendAsync(client, "/api/secrets", 3);

        Assert.Equal(
            [HttpStatusCode.TemporaryRedirect, HttpStatusCode.TemporaryRedirect, HttpStatusCode.TooManyRequests],
            statuses);
    }

    [Fact]
    public async Task Disabled_PassesEveryRequestThrough()
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 2, enabled: false);
        using var client = factory.CreateClientFrom(AddressA, "not-a-valid-token");

        var statuses = await SendAsync(client, "/api/secrets", 6);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(6, factory.AuditEntryCount);
    }

    [Theory]
    [InlineData("2001:db8:0:1::1", "2001:db8:0:1:ffff::2", true)]
    [InlineData("2001:db8:0:1::1", "2001:db8:0:2::1", false)]
    [InlineData("::ffff:192.0.2.1", "::ffff:192.0.2.2", false)]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1", true)]
    [InlineData("64:ff9b::192.0.2.1", "64:ff9b::192.0.2.2", false)]
    [InlineData("64:ff9b::192.0.2.1", "192.0.2.1", false)]
    [InlineData("64:ff9b::1:c000:201", "64:ff9b::1:c000:202", true)]
    public async Task AddressForms_ShareLimitOnlyForSameClient(string first, string second, bool shared)
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 2);
        using var firstClient = factory.CreateClientFrom(first, "not-a-valid-token");
        using var secondClient = factory.CreateClientFrom(second, "not-a-valid-token");

        await SendAsync(firstClient, "/api/secrets", 2);
        var status = Assert.Single(await SendAsync(secondClient, "/api/secrets", 1));

        Assert.Equal(shared ? HttpStatusCode.TooManyRequests : HttpStatusCode.Unauthorized, status);
    }

    [Theory]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1", true)]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1", true)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    [InlineData("192.0.2.1", "64:ff9b::192.0.2.1", false)]
    [InlineData("64:ff9b::192.0.2.1", "64:ff9b::192.0.2.1", true)]
    [InlineData("64:ff9b::192.0.2.1", "64:ff9b::192.0.2.2", false)]
    [InlineData("2001:DB8:0:1:0::1", "2001:db8:0:1::1", true)]
    [InlineData("2001:db8:0:1::1", "2001:db8:0:1::2", false)]
    [InlineData("2001:db8:0:1::", "2001:db8:0:1::2", false)]
    public async Task WhitelistEntry_MatchesOnlyTheFullAddress(string entry, string address, bool whitelisted)
    {
        await using var factory = new PerIpTestFactory(
            perIpLimit: 1,
            settings: new() { ["RateLimiting:WhitelistedIPs:0"] = entry });
        using var client = factory.CreateClientFrom(address, "not-a-valid-token");

        var statuses = await SendAsync(client, "/api/secrets", 2);

        Assert.Equal(whitelisted ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests, statuses[1]);
    }

    [Theory]
    [InlineData("RateLimiting:WhitelistedIPs:0", "10.0.0.0/8")]
    [InlineData("RateLimiting:WhitelistedIPs:0", "10.1")]
    [InlineData("RateLimiting:WhitelistedIPs:0", "010.0.0.1")]
    [InlineData("RateLimiting:WhitelistedIPs:0", "[::1]:443")]
    [InlineData("RateLimiting:WhitelistedIPs:0", "")]
    [InlineData("RateLimiting:WhitelistedIPs", "10.0.0.1")]
    public async Task InvalidWhitelist_FailsAtStartup(string key, string value)
    {
        await using var factory = new PerIpTestFactory(perIpLimit: 1, settings: new() { [key] = value });

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("RateLimiting:WhitelistedIPs", exception.Message);
    }

    internal static async Task<List<HttpStatusCode>> SendAsync(HttpClient client, string path, int count)
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
        {
            using var response = await client.GetAsync(path);
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }
}

/// <summary>
/// WebApplicationFactory with configurable limits. The source address of a request is taken
/// from a test-only header, because TestServer has no network connection.
/// </summary>
internal sealed class PerIpTestFactory(
    int perIpLimit,
    int perUserLimit = 1000,
    bool enabled = true,
    Dictionary<string, string>? settings = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    private const string AddressHeader = "X-Test-Address";
    private readonly ConcurrentQueue<string?> _auditAddresses = new();

    public int AuditEntryCount => _auditAddresses.Count;

    /// <summary>Source address of each audit entry, in order.</summary>
    public List<string?> AuditAddresses => [.. _auditAddresses];

    public HttpClient CreateClientFrom(string address, string? bearerToken = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(AddressHeader, address);
        if (bearerToken != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:ConnectionString", KeydralApiFactory.UnusedConnection);
        builder.UseSetting("RateLimiting:Enabled", enabled.ToString());
        builder.UseSetting("RateLimiting:PerIp:PermitLimit", perIpLimit.ToString());
        foreach (var (key, value) in settings ?? [])
            builder.UseSetting(key, value);

        builder.ConfigureServices(services =>
        {
            RateLimitingTestFactory.SetupTestInfrastructure(services);

            services.RemoveAll<RateLimitPolicyStore>();
            services.AddSingleton(new RateLimitPolicyStore(new Dictionary<string, RateLimitPolicyInfo>
            {
                [RateLimitingExtensions.GetSecretsPolicy] = new(perUserLimit, 60),
            }));

            var auditRepository = new Mock<IAuditLogRepository>();
            auditRepository
                .Setup(repository => repository.AddAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()))
                .Callback((AuditLog entry, CancellationToken _) => _auditAddresses.Enqueue(entry.SourceIp));
            services.RemoveAll<IAuditLogRepository>();
            services.AddScoped(_ => auditRepository.Object);

            // First, so that the address is set before middleware added by the framework runs.
            services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, SourceAddressStartupFilter>());
            configureServices?.Invoke(services);
        });
    }

    private sealed class SourceAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[AddressHeader], out var address))
                    context.Connection.RemoteIpAddress = address;

                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
