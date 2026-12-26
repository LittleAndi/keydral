using System.Net;
using Keydral.CLI.Commands;
using Keydral.CLI.Config;
using Keydral.CLI.Services;

namespace Keydral.CLI.Tests;

public class LoginCommandTests
{
    [Fact]
    public async Task SaveLoginAsync_WithPreviousSession_RevokesItAfterSaving()
    {
        using var config = new TemporaryConfig();
        string? contentDuringRequest = null;
        using var server = new StubServer(HttpStatusCode.OK, onRequest: _ =>
        {
            contentDuringRequest = File.ReadAllText(config.ConfigPath);
            return Task.CompletedTask;
        });
        config.WriteLoggedIn(server.Url, accessToken: TemporaryConfig.CreateAccessToken("old-session"));

        var warnings = await SaveLoginAsync(config, "new-session");

        Assert.Empty(warnings);
        Assert.Contains("new-refresh", contentDuringRequest);
        var request = Assert.Single(server.Requests);
        Assert.Equal("/realms/custom-realm/protocol/openid-connect/revoke", request.Path);
        Assert.Contains($"token={TemporaryConfig.RefreshToken}&", request.Body);
        Assert.Equal("new-refresh", (string?)config.ReadJson()["refresh_token"]);
    }

    [Fact]
    public async Task SaveLoginAsync_WhenRevocationFails_SavesAndWarns()
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(HttpStatusCode.InternalServerError);
        config.WriteLoggedIn(server.Url, accessToken: TemporaryConfig.CreateAccessToken("old-session"));

        var warnings = await SaveLoginAsync(config, "new-session");

        var warning = Assert.Single(warnings);
        Assert.Contains("previous session", warning);
        Assert.DoesNotContain(TemporaryConfig.RefreshToken, warning);
        Assert.Equal("new-refresh", (string?)config.ReadJson()["refresh_token"]);
    }

    [Theory]
    [InlineData("new-session", 0)]
    [InlineData(null, 1)]
    public async Task SaveLoginAsync_WhenSessionIsNotKnownToDiffer_DoesNotRevoke(
        string? previousSessionId, int expectedWarnings)
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(HttpStatusCode.OK);
        config.WriteLoggedIn(server.Url, accessToken: previousSessionId is null
            ? TemporaryConfig.AccessToken
            : TemporaryConfig.CreateAccessToken(previousSessionId));

        var warnings = await SaveLoginAsync(config, "new-session");

        Assert.Equal(expectedWarnings, warnings.Count);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task SaveLoginAsync_WhenPreviousLoginIsFromOtherServer_DoesNotSendTokenAndWarns()
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(HttpStatusCode.OK);
        config.WriteLoggedIn(
            server.Url,
            accessToken: TemporaryConfig.CreateAccessToken("old-session"),
            sessionServer: "https://other.example/realms/custom-realm");

        var warnings = await SaveLoginAsync(config, "new-session");

        Assert.Contains("previous session", Assert.Single(warnings));
        Assert.Empty(server.Requests);
        Assert.Equal($"{server.Url}/realms/custom-realm", (string?)config.ReadJson()["session_server"]);
    }

    [Theory]
    [InlineData("old-session", 1)]
    [InlineData("new-session", 0)]
    public async Task SaveLoginAsync_WhenSavingFails_EndsOnlyANewSession(string previousSessionId, int expectedRequests)
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(HttpStatusCode.OK);
        config.WriteLoggedIn(server.Url, accessToken: TemporaryConfig.CreateAccessToken(previousSessionId));
        var manager = new ConfigManager(
            config.ConfigPath, writeFile: (_, _, _) => throw new IOException("the disk is full"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveLoginAsync(config, "new-session", manager));

        Assert.Contains("the disk is full", exception.Message);
        Assert.Equal(expectedRequests, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Contains("token=new-refresh&", request.Body));
        Assert.Equal(TemporaryConfig.RefreshToken, (string?)config.ReadJson()["refresh_token"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveLoginAsync_WhenSavingFails_LooksAtTheLoginStoredNow(bool isReadable)
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(HttpStatusCode.OK);
        config.WriteLoggedIn(server.Url, accessToken: TemporaryConfig.CreateAccessToken("old-session"));
        var manager = new ConfigManager(
            config.ConfigPath, writeFile: (_, _, _) => throw new IOException("the disk is full"));
        await manager.LoadAsync();

        // Another process changes the file during the login.
        if (isReadable)
            config.WriteLoggedIn(server.Url, accessToken: TemporaryConfig.CreateAccessToken("new-session"));
        else
            config.WriteRaw("{ not json");

        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveLoginAsync(config, "new-session", manager));

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task SaveLoginAsync_WithoutPreviousSession_OnlySaves()
    {
        using var config = new TemporaryConfig();

        var warnings = await SaveLoginAsync(config, "new-session");

        Assert.Empty(warnings);
        Assert.Equal("new-refresh", (string?)config.ReadJson()["refresh_token"]);
    }

    private static async Task<IReadOnlyList<string>> SaveLoginAsync(
        TemporaryConfig config, string sessionId, ConfigManager? manager = null)
    {
        manager ??= config.CreateManager();
        return await new LoginCommand(manager).SaveLoginAsync(
            await manager.LoadAsync(),
            new TokenResponse
            {
                AccessToken = TemporaryConfig.CreateAccessToken(sessionId),
                RefreshToken = "new-refresh",
                ExpiresIn = 300
            },
            "bob",
            "bob-id");
    }

    [Fact]
    public void GetTokenLifetimeWarning_WithShortLivedToken_ReturnsWarning()
    {
        var now = new DateTimeOffset(2026, 5, 13, 22, 0, 0, TimeSpan.Zero);
        var claims = new Dictionary<string, object>
        {
            ["exp"] = now.AddMinutes(3).ToUnixTimeSeconds()
                .ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        var warning = LoginCommand.GetTokenLifetimeWarning(claims, now);

        Assert.Equal(
            "Token expires in 3 minutes — consider refreshing before running long commands",
            warning);
    }

    [Fact]
    public void GetTokenLifetimeWarning_WithTokenAtThreshold_DoesNotWarn()
    {
        var now = new DateTimeOffset(2026, 5, 13, 22, 0, 0, TimeSpan.Zero);
        var claims = new Dictionary<string, object>
        {
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds()
        };

        var warning = LoginCommand.GetTokenLifetimeWarning(claims, now);

        Assert.Null(warning);
    }

    [Fact]
    public void GetTokenLifetimeWarning_WithoutExpClaim_DoesNotWarn()
    {
        var warning = LoginCommand.GetTokenLifetimeWarning(
            new Dictionary<string, object>(),
            new DateTimeOffset(2026, 5, 13, 22, 0, 0, TimeSpan.Zero));

        Assert.Null(warning);
    }
}
