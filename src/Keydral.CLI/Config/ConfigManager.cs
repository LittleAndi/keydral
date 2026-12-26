using System.Text.Json;
using Keydral.CLI.Services;

namespace Keydral.CLI.Config;

/// <summary>
/// Manages CLI configuration persistence and retrieval.
/// </summary>
public class ConfigManager
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(3);
    private readonly string _configPath;
    private readonly Func<string, ReadOnlyMemory<byte>, bool, Task> _writeFile;
    private CliConfig? _config;

    public ConfigManager()
        : this(CliConfig.GetConfigPath())
    {
    }

    internal ConfigManager(string configPath, Func<string, ReadOnlyMemory<byte>, bool, Task>? writeFile = null)
    {
        _configPath = configPath;
        _writeFile = writeFile ?? PrivateFile.WriteAsync;
    }

    internal string ConfigPath => _configPath;

    /// <summary>
    /// Load configuration from disk, or return the default when there is no file.
    /// Throws when the file exists but can't be read.
    /// </summary>
    public async Task<CliConfig> LoadAsync() => _config ??= await ReadAsync();

    /// <summary>
    /// Save configuration to disk.
    /// </summary>
    public async Task SaveAsync(CliConfig config)
    {
        using var configLock = await PrivateFile.TryLockAsync(_configPath, LockTimeout);
        await WriteAsync(config);
    }

    /// <summary>
    /// Clear stored credentials (logout) and check that they are gone from the file.
    /// Returns the configuration as it was, or null when no credentials were stored.
    /// </summary>
    public async Task<CliConfig?> ClearCredentialsAsync()
    {
        using var configLock = await PrivateFile.TryLockAsync(_configPath, LockTimeout);
        var config = await ReadAsync();
        var hadSession = config.HasSession();

        if (hadSession)
            await WriteAsync(config.WithoutSession());

        var cleanupFailure = PrivateFile.DeleteTemporaryFiles(_configPath);

        if ((await ReadAsync()).HasSession())
            throw new InvalidOperationException($"Your login is still in the configuration file: {_configPath}");

        if (cleanupFailure is not null)
        {
            throw new InvalidOperationException(
                $"Failed to delete a temporary config file: {cleanupFailure.Message}", cleanupFailure);
        }

        return hadSession ? config : null;
    }

    /// <summary>
    /// Try to remove access for other users from an existing configuration file.
    /// Every save does this too, so a failure here is not an error.
    /// </summary>
    internal void TryRestrictAccess() => PrivateFile.TryRestrictAccess(_configPath);

    /// <summary>
    /// Whether the file system protects the configuration file from other users.
    /// </summary>
    internal bool IsFilePrivate() => PrivateFile.IsPrivate(_configPath);

    /// <summary>
    /// Store the tokens of a new login and the server that issued them. Returns the configuration as it was before.
    /// </summary>
    public async Task<CliConfig> UpdateTokenAsync(string accessToken, string? refreshToken, int expiresInSeconds, string username, string userId, string server)
    {
        using var configLock = await PrivateFile.TryLockAsync(_configPath, LockTimeout);
        var previous = await ReadAsync();
        var config = previous.WithoutSession();
        config.AccessToken = accessToken;
        config.RefreshToken = refreshToken;
        config.TokenExpiresAt = DateTime.UtcNow.AddSeconds(expiresInSeconds);
        config.SessionServer = server;
        config.Username = username;
        config.UserId = userId;

        await WriteAsync(config);
        return previous;
    }

    /// <summary>
    /// Store refreshed tokens, but only if the refresh token they were requested with is still the stored one.
    /// Returns whether they were stored, and the configuration that is on disk now.
    /// </summary>
    internal async Task<(bool Stored, CliConfig Config)> TryUpdateRefreshedTokenAsync(
        string usedRefreshToken, string accessToken, string? newRefreshToken, int expiresInSeconds)
    {
        using var configLock = await PrivateFile.TryLockAsync(_configPath, LockTimeout);
        var config = await ReadAsync();
        if (config.RefreshToken != usedRefreshToken)
        {
            _config = config;
            return (false, config);
        }

        config.SessionServer ??= ServerSession.GetIssuer(config.AccessToken);
        config.AccessToken = accessToken;
        // The server may leave out the refresh token, and the current one then stays in use (RFC 6749, section 6).
        config.RefreshToken = newRefreshToken ?? usedRefreshToken;
        config.TokenExpiresAt = DateTime.UtcNow.AddSeconds(expiresInSeconds);

        await WriteAsync(config);
        return (true, config);
    }

    /// <summary>
    /// Read the configuration that is on disk now.
    /// </summary>
    internal async Task<CliConfig> ReadAsync()
    {
        try
        {
            var json = await File.ReadAllTextAsync(_configPath);
            return string.IsNullOrWhiteSpace(json)
                ? new CliConfig()
                : JsonSerializer.Deserialize<CliConfig>(json) ?? new CliConfig();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new CliConfig();
        }
        catch (JsonException)
        {
            // The parser's message can quote the file, so it is left out.
            throw new InvalidOperationException(
                $"The configuration file is not valid: {_configPath}. Correct it, or delete it to start over.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Failed to read config: {ex.Message}", ex);
        }
    }

    private async Task WriteAsync(CliConfig config)
    {
        try
        {
            await _writeFile(
                _configPath, JsonSerializer.SerializeToUtf8Bytes(config, SerializerOptions), config.HasSession());
            _config = config;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to save config: {ex.Message}", ex);
        }
    }
}
