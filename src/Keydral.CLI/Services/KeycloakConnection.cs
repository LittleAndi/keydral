using System.Net.Http;

namespace Keydral.CLI.Services;

/// <summary>
/// Explains why Keycloak could not be reached, and which setting to check.
/// </summary>
internal static class KeycloakConnection
{
    /// <summary>
    /// A message for a failed connection, without a period at the end, or null when the exception has another cause.
    /// The text of the exception is left out, because it can quote the request.
    /// </summary>
    public static string? DescribeFailure(Exception exception, string? keycloakUrl, string configPath)
    {
        var reason = GetReason(exception, keycloakUrl);
        var address = string.IsNullOrWhiteSpace(keycloakUrl) ? "(no address)" : keycloakUrl;
        return reason is null
            ? null
            : $"Keycloak could not be reached at {address}: {reason}. " +
              $"To use another address, set keycloak_url in {configPath}. " +
              "Use http only for local development, when HTTPS is turned off in the local stack";
    }

    /// <summary>
    /// Why a request to a server failed, without the text of the exception, or null when the cause is not the connection.
    /// </summary>
    internal static string? GetReason(Exception exception, string? serverUrl)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return "the address is not a valid http or https address";
        }

        return exception switch
        {
            OperationCanceledException => "the server did not answer in time",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                "the secure connection failed. Either this computer does not trust the server's certificate, " +
                "or the server does not use HTTPS",
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } =>
                "the host name was not found",
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } =>
                "no connection could be made",
            HttpRequestException when address.Scheme == Uri.UriSchemeHttp =>
                "the server gave no valid answer. It may require https",
            HttpRequestException => "the server gave no valid answer",
            _ => null
        };
    }
}
