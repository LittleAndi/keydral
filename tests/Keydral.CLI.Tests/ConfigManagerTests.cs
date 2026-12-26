using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Keydral.CLI.Commands;
using Keydral.CLI.Config;

namespace Keydral.CLI.Tests;

public class ConfigManagerTests
{
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode SharedFileMode =
        PrivateFileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    [Fact]
    public async Task UpdateTokenAsync_WithoutEarlierLoad_KeepsSettings()
    {
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();

        await config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id");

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
            config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id"));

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
                config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id"));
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

        await config.CreateManager().UpdateTokenAsync("new-access", "new-refresh", 300, "bob", "bob-id");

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
