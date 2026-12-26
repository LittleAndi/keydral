using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Keydral.CLI.Config;

namespace Keydral.CLI.Tests;

/// <summary>
/// A configuration file in its own temporary directory. It never touches the real user's configuration.
/// </summary>
internal sealed class TemporaryConfig : IDisposable
{
    public const string AccessToken = "stored-access-token";
    public const string RefreshToken = "stored-refresh-token";

    public string Root { get; } = Directory.CreateTempSubdirectory("keydral-cli-tests-").FullName;

    public string ConfigDirectory => Path.Combine(Root, "keydral");

    public string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    /// <summary>
    /// A manager that has not loaded anything yet, as in a new CLI process.
    /// </summary>
    public ConfigManager CreateManager() => new(ConfigPath);

    public void WriteRaw(string content)
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(ConfigPath, content);
    }

    public void WriteLoggedIn(
        string keycloakUrl = "https://keycloak.example",
        int expiresInSeconds = 300,
        string accessToken = AccessToken,
        string? refreshToken = RefreshToken,
        string? sessionServer = null) =>
        WriteRaw(new JsonObject
        {
            ["api_url"] = "https://api.example",
            ["keycloak_url"] = keycloakUrl,
            ["realm"] = "custom-realm",
            ["client_id"] = "custom-client",
            ["access_token"] = accessToken,
            ["refresh_token"] = refreshToken,
            ["token_expires_at"] = DateTime.UtcNow.AddSeconds(expiresInSeconds),
            ["session_server"] = sessionServer ?? $"{keycloakUrl}/realms/custom-realm",
            ["username"] = "alice",
            ["user_id"] = "alice-id"
        }.ToJsonString());

    /// <summary>
    /// Change one value in the file. Null is stored as null, which the CLI treats as a missing value.
    /// </summary>
    public void SetValue(string key, string? value)
    {
        var json = ReadJson();
        json[key] = value;
        WriteRaw(json.ToJsonString());
    }

    public JsonObject ReadJson() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    /// <summary>
    /// The files in the configuration directory, without the empty lock file.
    /// </summary>
    public string[] FileNames() =>
        Directory.GetFiles(ConfigDirectory)
            .Select(path => Path.GetFileName(path))
            .Where(name => name != "config.json.lock")
            .ToArray();

    public void AssertSessionRemoved()
    {
        var json = ReadJson();
        foreach (var key in new[] { "access_token", "refresh_token", "token_expires_at", "session_server", "username", "user_id" })
        {
            Assert.Null(json[key]);
        }

        foreach (var file in Directory.GetFiles(ConfigDirectory))
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain(AccessToken, content);
            Assert.DoesNotContain(RefreshToken, content);
        }
    }

    /// <summary>
    /// Make updates of the configuration file fail until the result is disposed. Reading still works.
    /// </summary>
    public IDisposable BlockWrites()
    {
        var reader = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return OperatingSystem.IsWindows() ? reader : new Blocker(BlockReplacing(), reader);
    }

    /// <summary>
    /// Make the directory read-only until the result is disposed. The file itself can still be changed. Unix only.
    /// </summary>
    public IDisposable BlockReplacing()
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        return new RestoreDirectoryMode(ConfigDirectory);
    }

    /// <summary>
    /// An access token with a session id, as Keycloak issues it. It is not signed.
    /// By default the issuer is not the address in the configuration, as can happen behind a proxy.
    /// </summary>
    public static string CreateAccessToken(
        string sessionId, string issuer = "https://proxy.example/realms/custom-realm") =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: issuer, claims: [new Claim("sid", sessionId)]));

    public void Dispose() => Directory.Delete(Root, recursive: true);

    private sealed class Blocker(params IDisposable[] parts) : IDisposable
    {
        public void Dispose()
        {
            foreach (var part in parts)
            {
                part.Dispose();
            }
        }
    }

    private sealed class RestoreDirectoryMode(string directory) : IDisposable
    {
        public void Dispose()
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }
}
