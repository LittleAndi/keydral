using System.Text.Json.Serialization;
using Keydral.CLI.Services;

namespace Keydral.CLI.Config;

/// <summary>
/// CLI configuration and state management.
/// Stores API endpoint, token, and user context.
/// </summary>
public class CliConfig
{
    [JsonPropertyName("api_url")]
    public string ApiUrl { get; set; } = "https://localhost:5001";

    [JsonPropertyName("keycloak_url")]
    public string KeycloakUrl { get; set; } = "https://localhost:8080";

    [JsonPropertyName("realm")]
    public string Realm { get; set; } = "keydral";

    [JsonPropertyName("client_id")]
    public string ClientId { get; set; } = "keydral-cli";

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("token_expires_at")]
    public DateTime? TokenExpiresAt { get; set; }

    /// <summary>
    /// The Keycloak server and realm that issued the tokens. The refresh token is sent to no other server,
    /// and the access token only goes to the configured API, while this is still the configured server.
    /// This is the address the CLI used, because the issuer in a token can differ from it behind a proxy.
    /// </summary>
    [JsonPropertyName("session_server")]
    public string? SessionServer { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    /// <summary>
    /// Get the config file path (platform-specific).
    /// </summary>
    public static string GetConfigPath()
    {
        // DoNotVerify: without it the result is empty when the directory does not exist yet,
        // and the path would then depend on the current directory.
        var appDataDir = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(appDataDir))
            throw new InvalidOperationException("Could not find your user configuration directory.");

        var keydralDir = Path.Combine(appDataDir, "keydral");
        var configPath = Path.Combine(keydralDir, "config.json");
        return configPath;
    }

    /// <summary>
    /// Check if any session data is stored.
    /// </summary>
    internal bool HasSession() =>
        AccessToken is not null
        || RefreshToken is not null
        || TokenExpiresAt is not null
        || SessionServer is not null
        || Username is not null
        || UserId is not null;

    /// <summary>
    /// The address of the configured server and realm.
    /// </summary>
    internal string GetServer() => $"{KeycloakUrl?.TrimEnd('/')}/realms/{Realm}";

    /// <summary>
    /// Whether the configured server issued the stored tokens.
    /// Older CLI versions did not record the server, so the issuer in the access token is used for their logins.
    /// </summary>
    internal bool IsSessionServer() => (SessionServer ?? ServerSession.GetIssuer(AccessToken)) == GetServer();

    /// <summary>
    /// A copy with the same settings and no session data.
    /// </summary>
    internal CliConfig WithoutSession()
    {
        var copy = (CliConfig)MemberwiseClone();
        copy.AccessToken = null;
        copy.RefreshToken = null;
        copy.TokenExpiresAt = null;
        copy.SessionServer = null;
        copy.Username = null;
        copy.UserId = null;
        return copy;
    }

    /// <summary>
    /// Check if access token is still valid.
    /// </summary>
    public bool IsTokenValid()
    {
        if (string.IsNullOrEmpty(AccessToken) || !TokenExpiresAt.HasValue)
            return false;

        // Consider token valid if it expires in more than 1 minute
        return DateTime.UtcNow.AddMinutes(1) < TokenExpiresAt.Value;
    }
}
