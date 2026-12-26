using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Keydral.CLI.Commands;
using Keydral.CLI.Config;

namespace Keydral.CLI.Tests;

public class ConfigManagerTests
{
    private const string Server = "https://keycloak.example/realms/custom-realm";
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode SharedFileMode =
        PrivateFileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    [Fact]
    public async Task UpdateTokenAsync_WithoutEarlierLoad_KeepsSettings()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();

        await config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id", Server);

        var json = config.ReadJson();
        Assert.Equal("new-access", (string?)json["access_token"]);
        Assert.Equal("new-refresh", (string?)json["refresh_token"]);
        Assert.Equal("https://api.example", (string?)json["api_url"]);
        Assert.Equal("custom-realm", (string?)json["realm"]);
        Assert.Equal(["config.json"], config.FileNames());
    }

    [Fact]
    public async Task UpdateTokenAsync_WithCorruptFile_FailsAndLeavesFileAlone()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("{ not json");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id", Server));

        Assert.Equal("{ not json", File.ReadAllText(config.ConfigPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task LoadAsync_WithEmptyFile_ReturnsDefaults(string content)
    {
        using var config = new TemporaryConfig();
        config.WriteRaw(content);

        var loaded = await config.CreateManager().LoadAsync();

        Assert.Equal("keydral-cli", loaded.ClientId);
        Assert.False(loaded.HasSession());
    }

    [Fact]
    public async Task SaveAsync_WhenItFails_KeepsOldFileAndLeavesNoTemporaryFile()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var before = File.ReadAllText(config.ConfigPath);

        using (config.BlockWrites())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id", Server));
        }

        Assert.Equal(before, File.ReadAllText(config.ConfigPath));
        Assert.Equal(["config.json"], config.FileNames());
    }

    [Fact]
    public async Task SaveAsync_DeletesOldTemporaryFilesOnly()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var oldFile = $"{config.ConfigPath}.keydral-old.tmp";
        var recentFile = $"{config.ConfigPath}.keydral-recent.tmp";
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(recentFile, "recent");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddHours(-1));

        await config.CreateManager().SaveAsync(new CliConfig());

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(recentFile));
    }

    [Theory]
    [InlineData("""{"access_token":"new-access","expires_in":300}""", TemporaryConfig.RefreshToken)]
    [InlineData("""{"access_token":"new-access","refresh_token":"new-refresh","expires_in":300}""", "new-refresh")]
    public async Task GetAuthenticatedConfigAsync_AfterRefresh_StoresRefreshTokenInUse(
        string response, string expectedRefreshToken)
    {
        using var server = new StubServer(HttpStatusCode.OK, response);
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(server.Url, expiresInSeconds: -60);

        await CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager());

        var json = config.ReadJson();
        Assert.Equal("new-access", (string?)json["access_token"]);
        Assert.Equal(expectedRefreshToken, (string?)json["refresh_token"]);
        Assert.Equal("custom-client", (string?)json["client_id"]);
    }

    [Fact]
    public async Task SaveAsync_WaitsForOtherProcess()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        Task save;

        using (var configLock = await PrivateFile.TryLockAsync(config.ConfigPath, TimeSpan.Zero))
        {
            Assert.NotNull(configLock);
            save = config.CreateManager().SaveAsync(new CliConfig());
            await Task.Delay(300);
            Assert.False(save.IsCompleted);
            Assert.NotNull(config.ReadJson()["refresh_token"]);
        }

        await save;
        Assert.Null(config.ReadJson()["refresh_token"]);
    }

    [Fact]
    public async Task GetAuthenticatedConfigAsync_WhenLoggedOutDuringRefresh_DropsAndRevokesNewTokens()
    {
        using var config = new TemporaryConfig();
        using var server = new StubServer(
            HttpStatusCode.OK,
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":300}""",
            path => path.EndsWith("/token") ? config.CreateManager().ClearCredentialsAsync() : Task.CompletedTask);
        config.WriteLoggedIn(server.Url, expiresInSeconds: -60);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager()));

        Assert.Contains("logged out", exception.Message);
        config.AssertSessionRemoved();
        Assert.DoesNotContain("new-", File.ReadAllText(config.ConfigPath));
        Assert.EndsWith("/revoke", server.Requests[^1].Path);
        Assert.Contains("token=new-refresh&", server.Requests[^1].Body);
    }

    [Theory]
    [InlineData("own-session", null)]
    [InlineData("other-session", "Please run the command again")]
    [InlineData(null, "may still be active")]
    public async Task GetAuthenticatedConfigAsync_WhenLoginChangedDuringRefresh_KeepsStoredLogin(
        string? storedSessionId, string? expectedError)
    {
        using var config = new TemporaryConfig();
        var refreshed = TemporaryConfig.CreateAccessToken("own-session");
        var stored = storedSessionId is null ? "opaque" : TemporaryConfig.CreateAccessToken(storedSessionId);
        using var server = new StubServer(
            HttpStatusCode.OK,
            $$"""{"access_token":"{{refreshed}}","refresh_token":"dropped-refresh","expires_in":300}""",
            path => path.EndsWith("/token")
                ? config.CreateManager().UpdateTokenAsync(stored, "kept-refresh", 300, "bob", "bob-id", Server)
                : Task.CompletedTask);
        config.WriteLoggedIn(server.Url, expiresInSeconds: -60);

        var command = CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager());

        if (expectedError is null)
        {
            Assert.Equal("kept-refresh", (await command).RefreshToken);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => command);
            Assert.Contains(expectedError, exception.Message);
        }

        // Only a session that certainly is another one is ended.
        var revocations = server.Requests.Where(request => request.Path.EndsWith("/revoke")).ToArray();
        Assert.Equal(storedSessionId == "other-session" ? 1 : 0, revocations.Length);
        Assert.All(revocations, request => Assert.Contains("token=dropped-refresh&", request.Body));

        Assert.Equal("kept-refresh", (string?)config.ReadJson()["refresh_token"]);
    }

    [Theory]
    [InlineData("https://other.example/realms/custom-realm", -60)]
    [InlineData("https://other.example/realms/custom-realm", 300)]
    [InlineData("", -60)]
    [InlineData(null, 300)]
    public async Task GetAuthenticatedConfigAsync_WithLoginFromOtherServer_DoesNotUseTokens(
        string? sessionServer, int expiresInSeconds)
    {
        using var server = new StubServer(HttpStatusCode.OK, """{"access_token":"new-access","expires_in":300}""");
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(server.Url, expiresInSeconds);
        config.SetValue("session_server", sessionServer);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager()));

        Assert.Contains("keydral login", exception.Message);
        Assert.Empty(server.Requests);
        Assert.Equal(TemporaryConfig.RefreshToken, (string?)config.ReadJson()["refresh_token"]);
    }

    [Fact]
    public async Task LoadAsync_WithoutKeycloakUrl_UsesHttps()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("""{"api_url":"https://api.example"}""");

        Assert.Equal("https://localhost:8080", (await config.CreateManager().LoadAsync()).KeycloakUrl);
        Assert.Equal("https://localhost:8080", new CliConfig().KeycloakUrl);
    }

    [Fact]
    public async Task UpdateTokenAsync_KeepsStoredKeycloakUrl()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("""{"keycloak_url":"http://localhost:8080"}""");

        await config.CreateManager().UpdateTokenAsync(
            "access", "refresh", 300, "alice", "alice-id", "http://localhost:8080/realms/keydral");

        Assert.Equal("http://localhost:8080", (string?)config.ReadJson()["keycloak_url"]);
    }

    [Fact]
    public async Task GetAuthenticatedConfigAsync_WithoutKeycloakUrlAndLoginOverHttp_NamesServerAndSetting()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(sessionServer: "http://localhost:8080/realms/custom-realm");
        var json = config.ReadJson();
        json.Remove("keycloak_url");
        config.WriteRaw(json.ToJsonString());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager()));

        Assert.Contains("https://localhost:8080/realms/custom-realm", exception.Message);
        Assert.Contains($"keycloak_url and realm in {config.ConfigPath}", exception.Message);
        Assert.Contains("keydral login", exception.Message);
    }

    [Fact]
    public async Task GetAuthenticatedConfigAsync_WhenServerHasNoHttps_FailsWithoutUsingHttp()
    {
        using var server = new StubServer(HttpStatusCode.OK, """{"access_token":"new-access","expires_in":300}""");
        using var config = new TemporaryConfig();
        var address = server.Url.Replace("http://", "https://");
        config.WriteLoggedIn(address, expiresInSeconds: -60);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager()));

        Assert.Contains($"could not be reached at {address}: the secure connection failed", exception.Message);
        Assert.Contains($"set keycloak_url in {config.ConfigPath}", exception.Message);
        Assert.DoesNotContain(TemporaryConfig.RefreshToken, exception.Message);
        Assert.Empty(server.Requests);
        Assert.Equal(TemporaryConfig.RefreshToken, (string?)config.ReadJson()["refresh_token"]);
    }

    [Fact]
    public async Task GetAuthenticatedConfigAsync_WithoutRecordedServer_RefreshesAndRecordsIt()
    {
        using var server = new StubServer(HttpStatusCode.OK, """{"access_token":"new-access","expires_in":300}""");
        using var config = new TemporaryConfig();
        var address = $"{server.Url}/realms/custom-realm";
        config.WriteLoggedIn(
            server.Url, expiresInSeconds: -60, accessToken: TemporaryConfig.CreateAccessToken("session", address));
        config.SetValue("session_server", null);

        var refreshed = await CommandAuthentication.GetAuthenticatedConfigAsync(config.CreateManager());

        Assert.Equal("new-access", refreshed.AccessToken);
        Assert.Equal(address, (string?)config.ReadJson()["session_server"]);
    }

    [UnixFact]
    public void IsReplacingBlocked_OnlyForDirectoryAndMountProblems()
    {
        const int noSpace = 28;
        const int quotaExceeded = 122;

        Assert.True(PrivateFile.IsReplacingBlocked(new UnauthorizedAccessException()));
        Assert.All(new[] { 16, 18, 30 }, code => Assert.True(PrivateFile.IsReplacingBlocked(new IOException("", code))));
        Assert.All(new[] { noSpace, quotaExceeded }, code =>
            Assert.False(PrivateFile.IsReplacingBlocked(new IOException("", code))));
    }

    [UnixFact]
    public async Task SaveAsync_FollowsRelativeLinkInLinkedDirectory()
    {
        using var config = new TemporaryConfig();
        var store = Path.Combine(config.Root, "store", "deep");
        var target = Path.Combine(store, "shared", "config.json");
        Directory.CreateDirectory(Path.Combine(store, "cli"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "{}");
        File.CreateSymbolicLink(Path.Combine(store, "cli", "config.json"), "../shared/config.json");
        Directory.CreateSymbolicLink(config.ConfigDirectory, Path.Combine("store", "deep", "cli"));

        await config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id", Server);
        var stored = File.ReadAllText(target);
        var removed = await config.CreateManager().ClearCredentialsAsync();

        Assert.Contains("new-refresh", stored);
        Assert.Equal("new-refresh", removed?.RefreshToken);
        Assert.DoesNotContain("new-refresh", File.ReadAllText(target));
        Assert.False(Directory.Exists(Path.Combine(config.Root, "shared")));
    }

    [UnixFact]
    public void ResolvePath_FollowsLinksBeforeParentDirectories()
    {
        using var config = new TemporaryConfig();
        var root = PrivateFile.ResolvePath(config.Root);
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "a", "b"));
        File.CreateSymbolicLink(Path.Combine(root, "file"), "link/../target");
        File.CreateSymbolicLink(Path.Combine(root, "loop"), "loop");

        Assert.Equal(Path.Combine(root, "a", "target"), PrivateFile.ResolvePath(Path.Combine(root, "file")));
        Assert.Throws<IOException>(() => PrivateFile.ResolvePath(Path.Combine(root, "loop")));
    }

    [WindowsFact]
    public async Task SaveAsync_WithOldTemporaryFileInUse_StillSaves()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var usedFile = $"{config.ConfigPath}.keydral-1.tmp";
        File.WriteAllText(usedFile, "leftover");
        File.SetLastWriteTimeUtc(usedFile, DateTime.UtcNow.AddHours(-1));

        using (new FileStream(usedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await config.CreateManager().SaveAsync(new CliConfig());
        }

        Assert.Null(config.ReadJson()["refresh_token"]);
    }

    [Fact]
    public async Task IsFilePrivate_ReportsAccessForOtherUsers()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        SetMode(config.ConfigPath, SharedFileMode);
        var manager = config.CreateManager();

        // On Windows, the test only covers the restricted file: the inherited access differs between computers.
        if (!OperatingSystem.IsWindows())
            Assert.False(manager.IsFilePrivate());

        await manager.SaveAsync(new CliConfig());

        Assert.True(manager.IsFilePrivate());
    }

    [UnixFact]
    public async Task SaveAsync_CreatesPrivateFileAndDirectory()
    {
        using var config = new TemporaryConfig();

        await config.CreateManager().SaveAsync(new CliConfig());

        Assert.Equal(PrivateFileMode, GetMode(config.ConfigPath));
        Assert.Equal(PrivateFileMode | UnixFileMode.UserExecute, GetMode(config.ConfigDirectory));
    }

    [UnixFact]
    public async Task SaveAsync_RestrictsExistingFile()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        SetMode(config.ConfigPath, SharedFileMode);

        await config.CreateManager().SaveAsync(new CliConfig());

        Assert.Equal(PrivateFileMode, GetMode(config.ConfigPath));
    }

    [UnixFact]
    public async Task SaveAsync_FollowsSymbolicLink()
    {
        using var config = new TemporaryConfig();
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(config.Root, "dotfiles")).FullName, "cli.json");
        File.WriteAllText(target, "{}");
        SetMode(target, SharedFileMode);
        Directory.CreateDirectory(config.ConfigDirectory);
        File.CreateSymbolicLink(config.ConfigPath, target);

        await config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id", Server);

        Assert.Equal(target, new FileInfo(config.ConfigPath).LinkTarget);
        Assert.Contains("new-access", File.ReadAllText(target));
        Assert.Equal(PrivateFileMode, GetMode(target));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [WindowsFact]
    public async Task SaveAsync_OnWindows_GivesAccessToCurrentUserAndSystemOnly()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        Assert.Contains(GetWindowsAccess(config.ConfigPath), entry => entry.IsInherited);

        await config.CreateManager().SaveAsync(new CliConfig());

        AssertPrivateOnWindows(config.ConfigPath);
    }

    [WindowsFact]
    public void TryRestrictAccess_OnWindows_RestrictsExistingFile()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();

        config.CreateManager().TryRestrictAccess();

        AssertPrivateOnWindows(config.ConfigPath);
        Assert.Contains(TemporaryConfig.RefreshToken, File.ReadAllText(config.ConfigPath));
    }

    private static void AssertPrivateOnWindows(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var identity = WindowsIdentity.GetCurrent();
        string[] expected = [identity.User!.Value, "S-1-5-18", "S-1-5-32-544"];
        var access = GetWindowsAccess(path);

        Assert.DoesNotContain(access, entry => entry.IsInherited);
        Assert.Equal(expected.Order(), access.Select(entry => entry.Sid).Order());
    }

    private static List<(string Sid, bool IsInherited)> GetWindowsAccess(string path)
    {
        var access = new List<(string, bool)>();
        if (!OperatingSystem.IsWindows())
            return access;

        var rules = new FileInfo(path).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            access.Add((rule.IdentityReference.Value, rule.IsInherited));
        }

        return access;
    }

    private static UnixFileMode GetMode(string path) =>
        OperatingSystem.IsWindows() ? UnixFileMode.None : File.GetUnixFileMode(path);

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode);
    }
}
