using System.Net;
using Keydral.CLI.Commands;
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
    public async Task SaveLoginAsync_WithoutPreviousSession_OnlySaves()
    {
        using var config = new TemporaryConfig();

        var warnings = await SaveLoginAsync(config, "new-session");

        Assert.Empty(warnings);
        Assert.Equal("new-refresh", (string?)config.ReadJson()["refresh_token"]);
    }

    private static Task<IReadOnlyList<string>> SaveLoginAsync(TemporaryConfig config, string sessionId) =>
        new LoginCommand(config.CreateManager()).SaveLoginAsync(
            new TokenResponse
            {
                AccessToken = TemporaryConfig.CreateAccessToken(sessionId),
                RefreshToken = "new-refresh",
                ExpiresIn = 300
            },
            "bob",
            "bob-id");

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
