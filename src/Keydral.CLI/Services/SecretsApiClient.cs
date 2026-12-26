using System.Text.Json.Serialization;

namespace Keydral.CLI.Services;

/// <summary>
/// DTO for secret response from API.
/// </summary>
public class SecretDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public long Version { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("tags")]
    public string? Tags { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    [JsonPropertyName("createdBy")]
    public string? CreatedBy { get; set; }
}

/// <summary>
/// DTO for audit log list/search responses.
/// </summary>
public class AuditLogListItemDto
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("actor")]
    public string Actor { get; set; } = string.Empty;

    [JsonPropertyName("resourceType")]
    public string ResourceType { get; set; } = string.Empty;

    [JsonPropertyName("resourceId")]
    public string ResourceId { get; set; } = string.Empty;

    [JsonPropertyName("result")]
    public string Result { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// DTO for secret list item.
/// </summary>
public class SecretListItemDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public long Version { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; }

    [JsonPropertyName("createdBy")]
    public string? CreatedBy { get; set; }

    [JsonPropertyName("tags")]
    public string? Tags { get; set; }
}

/// <summary>
/// DTO for paginated response.
/// </summary>
public class PaginatedResponse<T>
{
    [JsonPropertyName("items")]
    public List<T> Items { get; set; } = new();

    [JsonPropertyName("pageNumber")]
    public int PageNumber { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("hasNextPage")]
    public bool HasNextPage { get; set; }
}

public sealed class SecretSearchOptions
{
    public string? Query { get; set; }

    public List<string> Tags { get; set; } = [];

    public DateTime? CreatedAfter { get; set; }

    public DateTime? CreatedBefore { get; set; }

    public DateTime? UpdatedAfter { get; set; }

    public DateTime? UpdatedBefore { get; set; }

    public string? CreatedBy { get; set; }

    public int PageNumber { get; set; } = 1;

    public int PageSize { get; set; } = 50;
}

public sealed class AuditSearchOptions
{
    public string? Query { get; set; }

    public string? Actor { get; set; }

    public string? Action { get; set; }

    public string? Result { get; set; }

    public string? ResourceType { get; set; }

    public string? ResourceId { get; set; }

    public DateTime? FromDate { get; set; }

    public DateTime? ToDate { get; set; }

    public int PageNumber { get; set; } = 1;

    public int PageSize { get; set; } = 50;
}

/// <summary>
/// API client for secrets operations.
/// </summary>
public class SecretsApiClient
{
    private readonly string _apiUrl;
    private readonly HttpClient _httpClient;

    public SecretsApiClient(string apiUrl, string accessToken)
        : this(apiUrl, accessToken, new HttpClientHandler { AllowAutoRedirect = false })
    {
    }

    internal SecretsApiClient(string apiUrl, string accessToken, HttpMessageHandler handler)
    {
        _apiUrl = apiUrl.TrimEnd('/');
        _httpClient = new HttpClient(handler);
        _httpClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
    }

    /// <summary>
    /// Get a secret by name.
    /// </summary>
    public async Task<SecretDto?> GetSecretAsync(string name)
    {
        try
        {
            var response = await _httpClient.GetAsync($"{_apiUrl}/api/secrets/{Uri.EscapeDataString(name)}");
            ThrowOnRedirect(response);
            if (!response.IsSuccessStatusCode)
                return null;

            return await System.Text.Json.JsonSerializer.DeserializeAsync<SecretDto>(
                await response.Content.ReadAsStreamAsync());
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// List all accessible secrets, following every page.
    /// </summary>
    /// <exception cref="InvalidOperationException">A page could not be fetched.</exception>
    public async Task<List<SecretListItemDto>> ListSecretsAsync()
    {
        const int pageSize = 200;
        var secrets = new List<SecretListItemDto>();

        for (var pageNumber = 1; ; pageNumber++)
        {
            var page = await GetPageAsync<SecretListItemDto>($"/api/secrets?pageNumber={pageNumber}&pageSize={pageSize}");
            secrets.AddRange(page.Items);

            if (page.Items.Count == 0 || secrets.Count >= page.TotalCount)
            {
                return secrets;
            }
        }
    }

    /// <summary>
    /// Search secrets using the dedicated search endpoint.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request failed.</exception>
    public Task<PaginatedResponse<SecretListItemDto>> SearchSecretsAsync(SecretSearchOptions options)
    {
        return GetPageAsync<SecretListItemDto>(BuildSecretSearchPath(options));
    }

    /// <summary>
    /// Search audit logs using the dedicated search endpoint.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request failed.</exception>
    public Task<PaginatedResponse<AuditLogListItemDto>> SearchAuditLogsAsync(AuditSearchOptions options)
    {
        return GetPageAsync<AuditLogListItemDto>(BuildAuditSearchPath(options));
    }

    private async Task<PaginatedResponse<T>> GetPageAsync<T>(string path)
    {
        try
        {
            using var response = await _httpClient.GetAsync($"{_apiUrl}{path}");
            ThrowOnRedirect(response);
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync();
                var hint = response.StatusCode == System.Net.HttpStatusCode.Unauthorized ? " Please run: keydral login" : string.Empty;
                throw new InvalidOperationException(
                    $"Request failed: {(int)response.StatusCode} {response.ReasonPhrase}. {detail}{hint}".TrimEnd());
            }

            return await System.Text.Json.JsonSerializer.DeserializeAsync<PaginatedResponse<T>>(
                    await response.Content.ReadAsStreamAsync())
                ?? throw new InvalidOperationException("The API returned an empty response.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"Request failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Create or update a secret.
    /// </summary>
    public async Task<SecretDto?> SetSecretAsync(string name, string value, string? description = null, Dictionary<string, string>? tags = null)
    {
        try
        {
            var request = new { value, description, tags };
            var content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(request),
                System.Text.Encoding.UTF8,
                "application/json");

            var response = await _httpClient.PutAsync(
                $"{_apiUrl}/api/secrets/{Uri.EscapeDataString(name)}", content);

            ThrowOnRedirect(response);
            if (!response.IsSuccessStatusCode)
                return null;

            return await System.Text.Json.JsonSerializer.DeserializeAsync<SecretDto>(
                await response.Content.ReadAsStreamAsync());
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Delete a secret.
    /// </summary>
    public async Task<bool> DeleteSecretAsync(string name)
    {
        try
        {
            var response = await _httpClient.DeleteAsync(
                $"{_apiUrl}/api/secrets/{Uri.EscapeDataString(name)}");

            ThrowOnRedirect(response);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Get secret version history.
    /// </summary>
    public async Task<List<dynamic>?> GetSecretVersionsAsync(string name)
    {
        try
        {
            var response = await _httpClient.GetAsync(
                $"{_apiUrl}/api/secrets/{Uri.EscapeDataString(name)}/versions");

            ThrowOnRedirect(response);
            if (!response.IsSuccessStatusCode)
                return null;

            return await System.Text.Json.JsonSerializer.DeserializeAsync<List<dynamic>>(
                await response.Content.ReadAsStreamAsync());
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Redirects are not followed, because a secret in the request could be sent on to another address.
    /// </summary>
    private static void ThrowOnRedirect(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
        {
            throw new InvalidOperationException(
                $"The API answered with a redirect (status {status}). Check api_url in the configuration.");
        }
    }

    internal static string BuildSecretSearchPath(SecretSearchOptions options)
    {
        var queryString = BuildQueryString(new Dictionary<string, string?>
        {
            ["q"] = options.Query,
            ["tags"] = options.Tags.Count == 0 ? null : string.Join(',', options.Tags),
            ["created-after"] = options.CreatedAfter?.ToString("yyyy-MM-dd"),
            ["created-before"] = options.CreatedBefore?.ToString("yyyy-MM-dd"),
            ["updated-after"] = options.UpdatedAfter?.ToString("yyyy-MM-dd"),
            ["updated-before"] = options.UpdatedBefore?.ToString("yyyy-MM-dd"),
            ["created-by"] = options.CreatedBy,
            ["pageNumber"] = options.PageNumber.ToString(),
            ["pageSize"] = options.PageSize.ToString()
        });

        return string.IsNullOrWhiteSpace(queryString) ? "/api/secrets/search" : $"/api/secrets/search?{queryString}";
    }

    internal static string BuildAuditSearchPath(AuditSearchOptions options)
    {
        var queryString = BuildQueryString(new Dictionary<string, string?>
        {
            ["q"] = options.Query,
            ["actor"] = options.Actor,
            ["action"] = options.Action,
            ["result"] = options.Result,
            ["resource-type"] = options.ResourceType,
            ["resource-id"] = options.ResourceId,
            ["from-date"] = options.FromDate?.ToString("yyyy-MM-dd"),
            ["to-date"] = options.ToDate?.ToString("yyyy-MM-dd"),
            ["pageNumber"] = options.PageNumber.ToString(),
            ["pageSize"] = options.PageSize.ToString()
        });

        return string.IsNullOrWhiteSpace(queryString) ? "/api/audit-logs/search" : $"/api/audit-logs/search?{queryString}";
    }

    private static string BuildQueryString(IReadOnlyDictionary<string, string?> parameters)
    {
        return string.Join("&",
            parameters
                .Where(parameter => !string.IsNullOrWhiteSpace(parameter.Value))
                .Select(parameter => $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value!)}"));
    }
}
