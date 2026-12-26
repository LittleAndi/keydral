using System.Net;
using Keydral.CLI.Commands;
using Keydral.CLI.Config;
using Spectre.Console;

namespace Keydral.CLI.Tests;

public class LogoutCommandTests
{
    [Fact]
    public async Task ExecuteAsync_InNewProcess_RemovesSessionAndKeepsSettings()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Logged out", result.Output);
        Assert.DoesNotContain("may still be active", result.Output);
        config.AssertSessionRemoved();
        var json = config.ReadJson();
        Assert.Equal("https://api.example", (string?)json["api_url"]);
        Assert.Equal("https://keycloak.example", (string?)json["keycloak_url"]);
        Assert.Equal("custom-realm", (string?)json["realm"]);
        Assert.Equal("custom-client", (string?)json["client_id"]);
    }

    [Fact]
    public async Task ExecuteAsync_SendsRevocationRequestForRefreshToken()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var handler = new RecordingHandler(HttpStatusCode.OK);

        await RunAsync(config, handler);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(
            "POST https://keycloak.example/realms/custom-realm/protocol/openid-connect/revoke",
            request.Target);
        Assert.Equal(
            $"token={TemporaryConfig.RefreshToken}&token_type_hint=refresh_token&client_id=custom-client",
            request.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task ExecuteAsync_WhenServerDoesNotConfirm_RemovesSessionAndWarns(HttpStatusCode statusCode)
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();

        var result = await RunAsync(config, new RecordingHandler(statusCode));

        AssertLoggedOutWithWarning(config, result, $"status {(int)statusCode}");
    }

    [Fact]
    public async Task ExecuteAsync_WhenServerIsUnreachable_RemovesSessionAndWarns()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var handler = new RecordingHandler(_ =>
            throw new HttpRequestException($"failure that quotes {TemporaryConfig.RefreshToken}"));

        var result = await RunAsync(config, handler);

        AssertLoggedOutWithWarning(config, result, "could not be reached at https://keycloak.example:");
        Assert.Contains($"set keycloak_url in {config.ConfigPath}", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_WithMarkupAndControlCharactersInSetting_ShowsPlainText()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn("https://keycloak.example/\x1b[2J[red]\x9b");
        var handler = new RecordingHandler(_ => throw new HttpRequestException("no connection"));

        var result = await RunAsync(config, handler);

        AssertLoggedOutWithWarning(config, result, "could not be reached");
        Assert.Contains("at https://keycloak.example/[2J[red]:", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenServerDoesNotAnswer_RemovesSessionAndWarns()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var handler = new RecordingHandler(async cancellationToken =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await RunAsync(config, handler, TimeSpan.FromMilliseconds(50));

        AssertLoggedOutWithWarning(config, result, "did not answer in time");
    }

    [Fact]
    public async Task ExecuteAsync_WithInvalidKeycloakUrl_RemovesSessionAndWarns()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(keycloakUrl: "not a url");

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        AssertLoggedOutWithWarning(config, result, "could not be reached");
    }

    [Fact]
    public async Task ExecuteAsync_RemovesLocalSessionBeforeContactingServer()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        string? contentDuringRequest = null;
        var handler = new RecordingHandler(_ =>
        {
            contentDuringRequest = File.ReadAllText(config.ConfigPath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        await RunAsync(config, handler);

        Assert.NotNull(contentDuringRequest);
        Assert.DoesNotContain(TemporaryConfig.RefreshToken, contentDuringRequest);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNotLoggedIn_SaysSoAndLeavesFileAlone()
    {
        using var config = new TemporaryConfig();
        const string content = """{"api_url":"https://api.example"}""";
        config.WriteRaw(content);
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("not logged in", result.Output);
        Assert.DoesNotContain("Logged out", result.Output);
        Assert.Empty(handler.Requests);
        Assert.Equal(content, File.ReadAllText(config.ConfigPath));
    }

    [Fact]
    public async Task ExecuteAsync_WithoutConfigFile_SaysNotLoggedInAndCreatesNothing()
    {
        using var config = new TemporaryConfig();

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("not logged in", result.Output);
        Assert.False(Directory.Exists(config.ConfigDirectory));
    }

    [Fact]
    public async Task ExecuteAsync_WhenFileCannotBeWritten_FailsButStillRevokes()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var handler = new RecordingHandler(HttpStatusCode.OK);

        CommandResult result;
        using (config.BlockWrites())
        {
            result = await RunAsync(config, handler);
        }

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Logout failed", result.Output);
        Assert.DoesNotContain("Logged out", result.Output);
        Assert.Single(handler.Requests);
        Assert.Equal(["config.json"], config.FileNames());
    }

    [Theory]
    [InlineData("{ \"refresh_token\": \"stored-refresh-token\", ")]
    [InlineData("stored-refresh-token")]
    [InlineData("{ \"refresh_token\": \"stored-refresh-token\", \"token_expires_at\": \"stored-access-token\" }")]
    public async Task ExecuteAsync_WithCorruptFile_FailsAndLeavesFileAlone(string content)
    {
        using var config = new TemporaryConfig();
        config.WriteRaw(content);

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Logout failed", result.Output);
        Assert.Contains("not valid", result.Output);
        Assert.Contains(config.ConfigPath, result.Output);
        Assert.Equal(content, File.ReadAllText(config.ConfigPath));
    }

    [Fact]
    public async Task ExecuteAsync_DeletesTemporaryFilesFromInterruptedWrites()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        File.WriteAllText($"{config.ConfigPath}.keydral-1.tmp", TemporaryConfig.RefreshToken);

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["config.json"], config.FileNames());
    }

    [Fact]
    public async Task ExecuteAsync_WithoutRefreshToken_WarnsThatSessionMayBeActive()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(refreshToken: null);
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        AssertLoggedOutWithWarning(config, result, "no refresh token was stored");
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://other.example/realms/custom-realm")]
    [InlineData("https://keycloak.example/realms/other-realm")]
    [InlineData("")]
    public async Task ExecuteAsync_WithLoginFromOtherServer_DoesNotSendTokenAndWarns(string sessionServer)
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(sessionServer: sessionServer);
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        AssertLoggedOutWithWarning(config, result, "not made with the Keycloak server");
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://keycloak.example/realms/custom-realm", true)]
    [InlineData("https://other.example/realms/custom-realm", false)]
    [InlineData(null, false)]
    public async Task ExecuteAsync_WithoutRecordedServer_ComparesIssuer(string? issuer, bool isRevoked)
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(accessToken: issuer is null
            ? TemporaryConfig.AccessToken
            : TemporaryConfig.CreateAccessToken("session", issuer));
        config.SetValue("session_server", null);
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(isRevoked ? 1 : 0, handler.Requests.Count);
        Assert.Equal(!isRevoked, result.Output.Contains("may still be active"));
        config.AssertSessionRemoved();
    }

    [Theory]
    [InlineData("keycloak_url", null)]
    [InlineData("keycloak_url", "::")]
    [InlineData("realm", null)]
    public async Task ExecuteAsync_WithInvalidServerSetting_RemovesSessionAndWarns(string key, string? value)
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        config.SetValue(key, value);
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        AssertLoggedOutWithWarning(config, result, "not made with the Keycloak server");
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ExecuteAsync_WithTrailingSlashInUrl_StillRevokes()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(
            "https://keycloak.example/", sessionServer: "https://keycloak.example/realms/custom-realm");
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await RunAsync(config, handler);

        Assert.Equal(0, result.ExitCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSessionIsStillStored_Fails()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var manager = new ConfigManager(config.ConfigPath, writeFile: (_, _, _) => Task.CompletedTask);

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK), manager: manager);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Logout failed", result.Output);
        Assert.Contains("still in the configuration file", result.Output);
        Assert.DoesNotContain("Logged out", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_WhileFileStaysLocked_StillRemovesSession()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        using var configLock = await PrivateFile.TryLockAsync(config.ConfigPath, TimeSpan.Zero);

        var result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));

        Assert.NotNull(configLock);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(config.ReadJson()["refresh_token"]);
    }

    [UnixFact]
    public async Task ExecuteAsync_WithReadOnlyDirectory_UpdatesFileInPlace()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(refreshToken: TemporaryConfig.RefreshToken + new string('x', 5000));

        CommandResult result;
        using (config.BlockReplacing())
        {
            result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));
        }

        Assert.Equal(0, result.ExitCode);
        config.AssertSessionRemoved();
        Assert.Equal("custom-realm", (string?)config.ReadJson()["realm"]);
    }

    [WindowsFact]
    public async Task ExecuteAsync_WithOneTemporaryFileInUse_DeletesTheOthersAndFails()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var usedFile = $"{config.ConfigPath}.keydral-1.tmp";
        File.WriteAllText($"{config.ConfigPath}.keydral-2.tmp", "leftover");

        CommandResult result;
        using (new FileStream(usedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            result = await RunAsync(config, new RecordingHandler(HttpStatusCode.OK));
        }

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["config.json", "config.json.keydral-1.tmp"], config.FileNames().Order());
        Assert.Null(config.ReadJson()["refresh_token"]);
    }

    private static void AssertLoggedOutWithWarning(TemporaryConfig config, CommandResult result, string reason)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Logged out", result.Output);
        Assert.Contains("may still be active", result.Output);
        Assert.Contains(reason, result.Output);
        config.AssertSessionRemoved();
    }

    /// <summary>
    /// Run the command as a new process would, and check that the output never contains a token.
    /// </summary>
    private static async Task<CommandResult> RunAsync(
        TemporaryConfig config, RecordingHandler handler, TimeSpan? timeout = null, ConfigManager? manager = null)
    {
        using var httpClient = new HttpClient(handler);
        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 1000;

        var command = new LogoutCommand(
            manager ?? config.CreateManager(), console, httpClient, timeout ?? TimeSpan.FromSeconds(30));
        var exitCode = await command.ExecuteAsync();

        var output = writer.ToString();
        Assert.DoesNotContain(TemporaryConfig.AccessToken, output);
        Assert.DoesNotContain(TemporaryConfig.RefreshToken, output);
        return new CommandResult(exitCode, output);
    }

    private sealed record CommandResult(int ExitCode, string Output);

    private sealed class RecordingHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public RecordingHandler(HttpStatusCode statusCode)
            : this(_ => Task.FromResult(new HttpResponseMessage(statusCode)))
        {
        }

        public List<(string Target, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                $"{request.Method} {request.RequestUri}",
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            return await respond(cancellationToken);
        }
    }
}
