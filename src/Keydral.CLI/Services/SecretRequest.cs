using System.Net;
using System.Text.Json;

namespace Keydral.CLI.Services;

/// <summary>
/// Explains why a request about one secret failed, and what the user can do. The messages never contain the
/// secret value or a token.
/// </summary>
/// <param name="Action">What the request does with the secret, for example "read"</param>
/// <param name="Name">Name of the secret</param>
/// <param name="IsChange">Whether the request changes the secret</param>
/// <param name="Version">Number of the version that the request is about, if it is about one</param>
internal sealed record SecretRequest(string Action, string Name, bool IsChange, int? Version = null)
{
    private const int MaxReasonLength = 300;

    /// <summary>
    /// A message for an answer with an error status.
    /// </summary>
    /// <param name="response">The answer from the API</param>
    /// <param name="confidential">The token, and the secret value if the request has one</param>
    public async Task<string> DescribeStatusAsync(HttpResponseMessage response, params string?[] confidential)
    {
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound when Version is not null:
                // Only the API knows which of the two is missing.
                var missing = await ReadReasonAsync(response, confidential)
                    ?? "Secret not found, or it has no such version.";
                return $"Could not {Action} version {Version} of the secret {Name}: {missing}";
            case HttpStatusCode.NotFound:
                return $"Secret not found: {Name}";
            case HttpStatusCode.Unauthorized:
                return "Your login is missing or no longer valid. Please run: keydral login";
            case HttpStatusCode.Forbidden:
                return $"Access denied: you may not {Action} the secret {Name}. Ask an administrator for access.";
            case HttpStatusCode.Conflict:
                var conflict = await ReadReasonAsync(response, confidential)
                    ?? "Changed by another request at the same time. Nothing was saved.";
                return $"Conflict for the secret {Name}: {conflict} " +
                    "Check the secret, then run the command again or use another name.";
            case HttpStatusCode.TooManyRequests:
                var wait = response.Headers.RetryAfter?.Delta is { TotalSeconds: >= 1 } delay
                    ? $"Wait {(long)delay.TotalSeconds} seconds"
                    : "Wait a minute";
                return $"Too many requests. {wait}, then run the command again.";
            case HttpStatusCode.ServiceUnavailable:
                return "The API is unavailable, for example because it cannot write to its audit log. " +
                    "The request was not carried out. Try again later, or ask an administrator to check the API.";
            case HttpStatusCode.BadRequest:
                var reason = await ReadReasonAsync(response, confidential);
                return reason is null
                    ? "The API did not accept the request (status 400). Check the name and the other input."
                    : $"The API did not accept the request: {reason}";
            default:
                return $"The API could not {Action} the secret {Name} (status {status}). " +
                    (IsChange ? "Check the secret before you try again, " : "Try again later, ") +
                    "or ask an administrator to check the API.";
        }
    }

    /// <summary>
    /// A message for a request without a complete answer, or null when the exception has another cause.
    /// </summary>
    public string? DescribeException(Exception exception, string apiUrl)
    {
        var reason = exception is IOException
            ? "the connection was closed"
            : KeycloakConnection.GetReason(exception, apiUrl);
        if (reason is null)
            return null;

        // Without a connection, the request was never sent.
        var mayBeSaved = IsChange && exception is not HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError
        };
        return $"The API could not be reached at {DescribeAddress(apiUrl)}: {reason}. " +
            "Check your network connection and api_url in the configuration." +
            (mayBeSaved ? " The change may have been saved, so check the secret before you try again." : string.Empty);
    }

    /// <summary>
    /// A message for a successful answer with content that cannot be used.
    /// </summary>
    public string DescribeUnreadableAnswer() =>
        "The API gave an answer that could not be read. Check api_url in the configuration." +
        (IsChange ? " The change may have been saved, so check the secret before you try again." : string.Empty);

    /// <summary>
    /// The reason that the API gives as a short text, for example which names are allowed.
    /// </summary>
    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response, string?[] confidential)
    {
        try
        {
            var reason = JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync());
            return string.IsNullOrWhiteSpace(reason)
                || reason.Length > MaxReasonLength
                || confidential.Any(text => !string.IsNullOrEmpty(text) && reason.Contains(text, StringComparison.Ordinal))
                    ? null
                    : reason;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The address without a path, or credentials that somebody may have written in it.
    /// </summary>
    private static string DescribeAddress(string apiUrl) =>
        Uri.TryCreate(apiUrl, UriKind.Absolute, out var address)
            ? address.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : "(no valid address)";
}
