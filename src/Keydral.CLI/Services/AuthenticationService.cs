using System.IdentityModel.Tokens.Jwt;
using System.Runtime.ExceptionServices;
using System.Text.Json.Serialization;

namespace Keydral.CLI.Services;

/// <summary>
/// Typed exception for OAuth 2.0 Device Flow errors (RFC 8628).
/// </summary>
public class OAuth2Exception : Exception
{
    public string? ErrorCode { get; set; }
    public string? ErrorDescription { get; set; }
    public bool IsRecoverable { get; set; } = false;

    public OAuth2Exception(string message) : base(message) { }

    public OAuth2Exception(string errorCode, string message, bool isRecoverable = false)
        : base(message)
    {
        ErrorCode = errorCode;
        ErrorDescription = message;
        IsRecoverable = isRecoverable;
    }
}

/// <summary>
/// Response from Keycloak token endpoint.
/// </summary>
public class TokenResponse
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = "Bearer";
}

public enum DeviceFlowPollStage
{
    WaitingForAuthorization,
    Retrying
}

public sealed record DeviceFlowPollUpdate(DeviceFlowPollStage Stage, int PollIntervalSeconds)
{
    public string StatusMessage =>
        Stage switch
        {
            DeviceFlowPollStage.Retrying => "Retrying authorization check...",
            _ => "Waiting for authorization..."
        };
}

/// <summary>
/// OAuth 2.0 error response (RFC 8628).
/// </summary>
internal class OAuth2ErrorResponse
{
    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }

    [JsonPropertyName("error_uri")]
    public string? ErrorUri { get; set; }
}

/// <summary>
/// Handles authentication with device flow for CLI login.
/// </summary>
public class AuthenticationService
{
    // A redirect is reported as an error, so tokens and codes are never sent on to another address.
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly string _keycloakUrl;
    private readonly string _realm;
    private readonly string _clientId;
    private readonly HttpClient _httpClient;
    private readonly Func<TimeSpan, Task> _delayAsync;

    public AuthenticationService(
        string keycloakUrl,
        string realm,
        string clientId,
        HttpClient? httpClient = null,
        Func<TimeSpan, Task>? delayAsync = null)
    {
        _keycloakUrl = keycloakUrl?.TrimEnd('/') ?? string.Empty; // The configuration file can contain null.
        _realm = realm;
        _clientId = clientId;
        _httpClient = httpClient ?? SharedHttpClient;
        _delayAsync = delayAsync ?? (delay => Task.Delay(delay));
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
        CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.SendAsync(request, completionOption, cancellationToken);
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
        {
            response.Dispose();
            throw new OAuth2Exception("unexpected_redirect",
                $"the server answered with a redirect (status {status}), so check keycloak_url in the configuration");
        }

        return response;
    }

    /// <summary>
    /// Initiate device flow login and return device code information.
    /// </summary>
    public async Task<DeviceAuthorizationResponse> RequestDeviceCodeAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_keycloakUrl}/realms/{_realm}/protocol/openid-connect/auth/device");

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("client_id", _clientId)
        });

        request.Content = content;

        var response = await SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            throw new OAuth2Exception("device_request_failed",
                $"Failed to initiate device flow: {response.StatusCode}");
        }

        var json = await System.Text.Json.JsonSerializer.DeserializeAsync<DeviceCodeResponse>(
            await response.Content.ReadAsStreamAsync()) ?? throw new OAuth2Exception("invalid_response", "Invalid device code response from server");
        return new DeviceAuthorizationResponse
        {
            DeviceCode = json.DeviceCode,
            UserCode = json.UserCode,
            VerificationUri = ReadAddress(json.VerificationUri)
                ?? throw new OAuth2Exception("invalid_response", "The server sent no address to approve the login at."),
            VerificationUriComplete = ReadAddress(json.VerificationUriComplete),
            ExpiresIn = json.ExpiresIn,
            Interval = json.Interval
        };
    }

    /// <summary>
    /// An address that the user is asked to open, or null when the server sent none.
    /// </summary>
    private static string? ReadAddress(string? value)
    {
        // Checked after the cleaning, so that the address that is shown is the one that was checked.
        var address = ConsoleText.RemoveControlCharacters(value).Trim();
        if (address.Length == 0)
            return null;

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new OAuth2Exception("invalid_response",
                "The server sent an address to approve the login at that is not a valid http or https address.");
        }

        return address;
    }

    /// <summary>
    /// Poll for token completion after user approves device code.
    /// Implements RFC 8628 Device Authorization Grant error handling, including slow_down backoff.
    /// </summary>
    /// <param name="deviceCode">The device code to poll with</param>
    /// <param name="expiresIn">Token expiration time in seconds</param>
    /// <param name="initialInterval">Initial poll interval in seconds (from device auth response)</param>
    public async Task<TokenResponse> PollForTokenAsync(
        string deviceCode,
        int expiresIn,
        int initialInterval = 5,
        Action<DeviceFlowPollUpdate>? onProgress = null)
    {
        var tokenUrl = $"{_keycloakUrl}/realms/{_realm}/protocol/openid-connect/token";
        var startTime = DateTime.UtcNow;
        const int DefaultInterval = 5; // RFC 8628 default when interval is omitted
        var interval = initialInterval > 0 ? initialInterval : DefaultInterval; // Poll interval in seconds
        const int MaxInterval = 30; // RFC 8628 recommended max interval
        const int BackoffIncrement = 5; // RFC 8628 slow_down increment

        HttpRequestException? connectionFailure = null;

        ReportPollingUpdate(onProgress, DeviceFlowPollStage.WaitingForAuthorization, interval);

        while ((DateTime.UtcNow - startTime).TotalSeconds < expiresIn)
        {
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
                var content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                    new KeyValuePair<string, string>("device_code", deviceCode),
                    new KeyValuePair<string, string>("client_id", _clientId)
                });

                request.Content = content;
                var response = await SendAsync(request);
                connectionFailure = null;

                if (response.IsSuccessStatusCode)
                {
                    var json = await System.Text.Json.JsonSerializer.DeserializeAsync<TokenResponse>(
                        await response.Content.ReadAsStreamAsync());
                    if (json != null) return json;
                }

                // Parse error response per RFC 8628
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    var errorJson = await System.Text.Json.JsonSerializer.DeserializeAsync<OAuth2ErrorResponse>(
                        await response.Content.ReadAsStreamAsync());

                    if (errorJson?.Error != null)
                    {
                        switch (errorJson.Error)
                        {
                            // Fast-fail errors: user action required or unrecoverable
                            case "access_denied":
                                throw new OAuth2Exception(
                                    "access_denied",
                                    "Login was denied. Please try again and approve the request in the browser.",
                                    isRecoverable: true);

                            case "expired_token":
                                throw new OAuth2Exception(
                                    "expired_token",
                                    "Device code has expired. Please start the login process again.",
                                    isRecoverable: true);

                            case "invalid_grant":
                                throw new OAuth2Exception(
                                    "invalid_grant",
                                    "Invalid device code. Please try logging in again.",
                                    isRecoverable: true);

                            // RFC 8628 slow_down: server is busy, increase polling interval
                            case "slow_down":
                                interval = Math.Min(interval + BackoffIncrement, MaxInterval);
                                ReportPollingUpdate(onProgress, DeviceFlowPollStage.Retrying, interval);
                                break;

                            // RFC 8628 authorization_pending: user hasn't authorized yet, keep polling
                            case "authorization_pending":
                                ReportPollingUpdate(onProgress, DeviceFlowPollStage.WaitingForAuthorization, interval);
                                break;

                            // Unknown error
                            default:
                                throw new OAuth2Exception(
                                    errorJson.Error,
                                    errorJson.ErrorDescription ?? $"OAuth error: {errorJson.Error}",
                                    isRecoverable: false);
                        }
                    }
                }

                // If not ready yet, wait and retry
                await _delayAsync(TimeSpan.FromSeconds(interval));
            }
            catch (OAuth2Exception)
            {
                throw; // Re-throw OAuth2 errors immediately
            }
            catch (HttpRequestException ex)
            {
                connectionFailure = ex;
                // Network error, retry after interval
                ReportPollingUpdate(onProgress, DeviceFlowPollStage.Retrying, interval);
                await _delayAsync(TimeSpan.FromSeconds(interval));
            }
        }

        if (connectionFailure is not null)
            ExceptionDispatchInfo.Throw(connectionFailure);

        throw new OAuth2Exception("timeout", "Device code authorization timed out. Please check your internet connection and try again.", isRecoverable: true);
    }

    private static void ReportPollingUpdate(
        Action<DeviceFlowPollUpdate>? onProgress,
        DeviceFlowPollStage stage,
        int interval)
    {
        onProgress?.Invoke(new DeviceFlowPollUpdate(stage, interval));
    }

    /// <summary>
    /// Exchange refresh token for new access token.
    /// </summary>
    public async Task<TokenResponse> RefreshTokenAsync(string refreshToken)
    {
        var tokenUrl = $"{_keycloakUrl}/realms/{_realm}/protocol/openid-connect/token";

        var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new KeyValuePair<string, string>("refresh_token", refreshToken),
            new KeyValuePair<string, string>("client_id", _clientId)
        });

        request.Content = content;
        var response = await SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            // Parse error response
            var errorJson = await System.Text.Json.JsonSerializer.DeserializeAsync<OAuth2ErrorResponse>(
                await response.Content.ReadAsStreamAsync());

            if (errorJson?.Error != null)
            {
                throw new OAuth2Exception(
                    errorJson.Error,
                    errorJson.ErrorDescription ?? $"Token refresh failed: {errorJson.Error}",
                    isRecoverable: true);
            }

            response.EnsureSuccessStatusCode();
        }

        var json = await System.Text.Json.JsonSerializer.DeserializeAsync<TokenResponse>(
            await response.Content.ReadAsStreamAsync()) ?? throw new OAuth2Exception("invalid_response", "Invalid token response from server");
        return json;
    }

    /// <summary>
    /// Revoke a refresh token (RFC 7009), which also ends its session in Keycloak.
    /// </summary>
    public async Task RevokeRefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_keycloakUrl}/realms/{_realm}/protocol/openid-connect/revoke");
        request.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("token", refreshToken),
            new KeyValuePair<string, string>("token_type_hint", "refresh_token"),
            new KeyValuePair<string, string>("client_id", _clientId)
        });

        using var response = await SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        // RFC 7009 defines 200 as the only success status.
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
        {
            throw new OAuth2Exception("revocation_failed",
                $"the server answered with status {(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// Extract claims from JWT token without validation (CLI use case).
    /// </summary>
    public Dictionary<string, object> ExtractClaims(string accessToken)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var jwtToken = handler.ReadJwtToken(accessToken);

            var claims = new Dictionary<string, object>();
            foreach (var claim in jwtToken.Claims)
            {
                claims[claim.Type] = claim.Value;
            }

            return claims;
        }
        catch
        {
            return new Dictionary<string, object>();
        }
    }
}

/// <summary>
/// Keycloak device authorization response.
/// </summary>
internal class DeviceCodeResponse
{
    [JsonPropertyName("device_code")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("user_code")]
    public string UserCode { get; set; } = string.Empty;

    [JsonPropertyName("verification_uri")]
    public string? VerificationUri { get; set; }

    [JsonPropertyName("verification_uri_complete")]
    public string? VerificationUriComplete { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }
}

/// <summary>
/// Device authorization response returned to CLI.
/// </summary>
public class DeviceAuthorizationResponse
{
    public string DeviceCode { get; set; } = string.Empty;
    public string UserCode { get; set; } = string.Empty;
    public string VerificationUri { get; set; } = string.Empty;

    /// <summary>
    /// The address with the code in it, if the server sent one.
    /// </summary>
    public string? VerificationUriComplete { get; set; }

    public int ExpiresIn { get; set; }
    public int Interval { get; set; }
}
