using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Keydral.CLI.Config;

namespace Keydral.CLI.Tests;

/// <summary>
/// Runs the real program. Linux only: there the environment decides where the configuration is stored.
/// macOS ignores XDG_CONFIG_HOME, and Windows ignores APPDATA.
/// </summary>
public class LogoutProcessTests
{
    private const UnixFileMode SharedFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    [LinuxFact]
    public async Task Logout_RemovesSessionAndRevokesRefreshToken()
    {
        using var server = new StubServer(HttpStatusCode.OK);
        using var config = new TemporaryConfig();
        config.WriteLoggedIn(server.Url);
        SetMode(config.ConfigPath, SharedFileMode);

        var result = await RunAsync(config.Root, configHome: config.Root);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Logged out", result.Output);
        Assert.DoesNotContain(TemporaryConfig.RefreshToken, result.Output);
        config.AssertSessionRemoved();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, GetMode(config.ConfigPath));
        var request = Assert.Single(server.Requests);
        Assert.Equal("/realms/custom-realm/protocol/openid-connect/revoke", request.Path);
        Assert.Contains($"token={TemporaryConfig.RefreshToken}", request.Body);
    }

    [LinuxFact]
    public async Task Logout_WhenNotLoggedIn_RestrictsExistingFile()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("{}");
        SetMode(config.ConfigPath, SharedFileMode);

        var result = await RunAsync(config.Root, configHome: config.Root);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("not logged in", result.Output);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, GetMode(config.ConfigPath));
    }

    [LinuxFact]
    public async Task Logout_WithCorruptFile_ReturnsFailure()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("{ not json");

        var result = await RunAsync(config.Root, configHome: config.Root);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Logout failed", result.Output);
    }

    [LinuxFact]
    public async Task Logout_WithoutConfigDirectoryInHome_IgnoresCurrentDirectory()
    {
        // The home directory has no .config, and the current directory has a file at the same relative path.
        using var config = new TemporaryConfig();
        config.WriteLoggedIn();
        var before = File.ReadAllText(config.ConfigPath);

        var result = await RunAsync(config.Root, configHome: null);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("not logged in", result.Output);
        Assert.Equal(before, File.ReadAllText(config.ConfigPath));
    }

    [LinuxFact]
    public async Task Login_WhenServerHasNoHttps_NamesAddressAndSetting()
    {
        using var server = new StubServer(HttpStatusCode.OK);
        using var config = new TemporaryConfig();
        var address = server.Url.Replace("http://", "https://");
        var content = $$"""{"keycloak_url":"{{address}}"}""";
        config.WriteRaw(content);

        var result = await RunAsync(config.Root, configHome: config.Root, "login");

        // The console wraps long lines.
        var output = string.Concat(result.Output.Where(character => !char.IsWhiteSpace(character)));
        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"Keycloakcouldnotbereachedat{address}:", output);
        Assert.Contains($"setkeycloak_urlin{config.ConfigPath}", output);
        Assert.DoesNotContain("Exception", output);
        Assert.Empty(server.Requests);
        Assert.Equal(content, File.ReadAllText(config.ConfigPath));
    }

    [LinuxFact]
    public async Task Refresh_WithMarkupAndControlCharactersInError_ShowsPlainText()
    {
        using var server = new StubServer(HttpStatusCode.BadRequest, JsonSerializer.Serialize(
            new { error = "x", error_description = "a\x1b[2J[red]b" }));

        foreach (var command in new[] { "secret", "audit" })
        {
            using var config = new TemporaryConfig();
            config.WriteLoggedIn(server.Url, expiresInSeconds: -60);

            var result = await RunAsync(config.Root, configHome: config.Root, command, "search");

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("(a[2J[red]b)", result.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunAsync_WithConfigOutsideTemporaryDirectory_IsRefused()
    {
        using var config = new TemporaryConfig();

        // Another directory than the test's own. Nothing is started, so nothing is read or changed there.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAsync(config.Root, configHome: Path.Combine(Path.GetTempPath(), "keydral-other")));
    }

    /// <summary>
    /// The path that the program will use, from its own code and with the same environment.
    /// </summary>
    private static string ResolveConfigPath(string home, string? configHome)
    {
        var oldHome = Environment.GetEnvironmentVariable("HOME");
        var oldConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", configHome);
            return PrivateFile.ResolvePath(CliConfig.GetConfigPath());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", oldHome);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldConfigHome);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string home, string? configHome, params string[] arguments)
    {
        var configPath = ResolveConfigPath(home, configHome);
        if (!configPath.StartsWith(PrivateFile.ResolvePath(home) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The program would use a configuration outside the temporary directory.");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = home,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Keydral.CLI.dll"));
        foreach (var argument in arguments.DefaultIfEmpty("logout"))
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["HOME"] = home;
        startInfo.Environment.Remove("XDG_CONFIG_HOME");
        if (configHome is not null)
            startInfo.Environment["XDG_CONFIG_HOME"] = configHome;

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output + await error);
    }

    private static UnixFileMode GetMode(string path) =>
        OperatingSystem.IsWindows() ? UnixFileMode.None : File.GetUnixFileMode(path);

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode);
    }
}
