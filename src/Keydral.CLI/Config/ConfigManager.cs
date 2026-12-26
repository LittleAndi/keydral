using System.Text.Json;

namespace Keydral.CLI.Config;

/// <summary>
/// Manages CLI configuration persistence and retrieval.
/// </summary>
public class ConfigManager
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly string _configPath;
    private CliConfig? _config;

    public ConfigManager()
        : this(CliConfig.GetConfigPath())
    {
    }

    internal ConfigManager(string configPath)
    {
        _configPath = configPath;
    }

    /// <summary>
    /// Load configuration from disk, or return the default when there is no file.
    /// Throws when the file exists but can't be read.
    /// </summary>
    public async Task<CliConfig> LoadAsync()
    {
        if (_config != null)
            return _config;

        try
        {
            var json = await File.ReadAllTextAsync(_configPath);
            _config = string.IsNullOrWhiteSpace(json)
                ? new CliConfig()
                : JsonSerializer.Deserialize<CliConfig>(json) ?? new CliConfig();
            return _config;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _config = new CliConfig();
            return _config;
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

    /// <summary>
    /// Save configuration to disk.
    /// </summary>
    public async Task SaveAsync(CliConfig config)
    {
        _config = config;

        try
        {
            await PrivateFile.WriteAsync(
                _configPath,
                JsonSerializer.SerializeToUtf8Bytes(config, SerializerOptions));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to save config: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Clear stored credentials (logout). Returns false when none were stored.
    /// </summary>
    public async Task<bool> ClearCredentialsAsync()
    {
        var config = await LoadAsync();
        var hadSession = config.HasSession();

        if (hadSession)
        {
            config.AccessToken = null;
            config.RefreshToken = null;
            config.TokenExpiresAt = null;
            config.Username = null;
            config.UserId = null;

            await SaveAsync(config);
        }

        try
        {
            PrivateFile.DeleteTemporaryFiles(_configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Failed to delete a temporary config file: {ex.Message}", ex);
        }

        return hadSession;
    }

    /// <summary>
    /// Try to remove access for other users from an existing configuration file.
    /// Every save does this too, so a failure here is not an error.
    /// </summary>
    internal void TryRestrictAccess()
    {
        try
        {
            PrivateFile.RestrictAccess(_configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Update and persist token info.
    /// </summary>
    public async Task UpdateTokenAsync(string accessToken, string? refreshToken, int expiresInSeconds, string username, string userId)
    {
        var config = await LoadAsync();

        config.AccessToken = accessToken;
        config.RefreshToken = refreshToken;
        config.TokenExpiresAt = DateTime.UtcNow.AddSeconds(expiresInSeconds);
        config.Username = username;
        config.UserId = userId;

        await SaveAsync(config);
    }
}
