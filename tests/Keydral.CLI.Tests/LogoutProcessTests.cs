using System.Diagnostics;
using System.Net;

namespace Keydral.CLI.Tests;

/// <summary>
/// Runs the real program. Unix only: there the environment decides where the configuration is stored,
/// while Windows always uses the profile of the real user.
/// </summary>
public class LogoutProcessTests
{
    private const UnixFileMode SharedFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    [UnixFact]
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

    [UnixFact]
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

    [UnixFact]
    public async Task Logout_WithCorruptFile_ReturnsFailure()
    {
        using var config = new TemporaryConfig();
        config.WriteRaw("{ not json");

        var result = await RunAsync(config.Root, configHome: config.Root);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Logout failed", result.Output);
    }

    [UnixFact]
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

    private static async Task<(int ExitCode, string Output)> RunAsync(string home, string? configHome)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = home,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Keydral.CLI.dll"));
        startInfo.ArgumentList.Add("logout");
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
