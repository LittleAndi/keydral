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
/// DTO for a version of a secret. It has no value.
/// </summary>
public class SecretVersionDto
{
    [JsonPropertyName("versionNumber")]
    public long VersionNumber { get; set; }

    [JsonPropertyName("changeDescription")]
    public string? ChangeDescription { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    [JsonPropertyName("createdBy")]
    public string? CreatedBy { get; set; }
}

/// <summary>
/// DTO for the answer to a restore. It has no value.
/// </summary>
public class RestoredSecretDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Number of the new version, which is now the current one.
    /// </summary>
    [JsonPropertyName("version")]
    public long Version { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; }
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
    /// <summary>
    /// The largest page that the API returns. It silently lowers a larger page size.
    /// </summary>
    internal const int MaxPageSize = 200;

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
    /// <exception cref="InvalidOperationException">The request failed. The message tells the user why.</exception>
    public Task<SecretDto> GetSecretAsync(string name) =>
        SendAsync<SecretDto>(HttpMethod.Get, new SecretRequest("read", name, IsChange: false));

    /// <summary>
    /// List all accessible secrets, following every page.
    /// </summary>
    /// <exception cref="InvalidOperationException">A page could not be fetched.</exception>
    public Task<List<SecretListItemDto>> ListSecretsAsync() =>
        GetAllPagesAsync((pageNumber, pageSize) =>
            GetPageAsync<SecretListItemDto>($"/api/secrets?pageNumber={pageNumber}&pageSize={pageSize}"));

    /// <summary>
    /// Get the items of every page. The function gets the page number and the page size.
    /// </summary>
    private static async Task<List<T>> GetAllPagesAsync<T>(Func<int, int, Task<PaginatedResponse<T>>> getPage)
    {
        var items = new List<T>();

        for (var pageNumber = 1; ; pageNumber++)
        {
            var page = await getPage(pageNumber, MaxPageSize);
            items.AddRange(page.Items);

            if (page.Items.Count == 0 || items.Count >= page.TotalCount)
            {
                return items;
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
    /// <exception cref="InvalidOperationException">The request failed. The message tells the user why.</exception>
    public Task<SecretDto> SetSecretAsync(string name, string value, string? description = null, Dictionary<string, string>? tags = null)
    {
        var content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { value, description, tags }),
            System.Text.Encoding.UTF8,
            "application/json");

        return SendAsync<SecretDto>(
            HttpMethod.Put, new SecretRequest("store", name, IsChange: true), content: content, value: value);
    }

    /// <summary>
    /// Delete a secret.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request failed. The message tells the user why.</exception>
    public async Task DeleteSecretAsync(string name)
    {
        using var response = await SendAsync(
            HttpMethod.Delete, new SecretRequest("delete", name, IsChange: true));
    }

    /// <summary>
    /// Get the version history of a secret, oldest version first, following every page. It is empty if the
    /// secret does not exist.
    /// </summary>
    /// <exception cref="InvalidOperationException">A page could not be fetched. The message tells the user why.</exception>
    public Task<List<SecretVersionDto>> GetSecretVersionsAsync(string name) =>
        GetAllPagesAsync((pageNumber, pageSize) => GetSecretVersionsPageAsync(name, pageNumber, pageSize));

    /// <summary>
    /// Get one page of the version history of a secret, oldest version first.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request failed. The message tells the user why.</exception>
    public Task<PaginatedResponse<SecretVersionDto>> GetSecretVersionsPageAsync(string name, int pageNumber, int pageSize) =>
        SendAsync<PaginatedResponse<SecretVersionDto>>(
            HttpMethod.Get,
            new SecretRequest("read", name, IsChange: false),
            $"/versions?pageNumber={pageNumber}&pageSize={pageSize}");

    /// <summary>
    /// Store the value of an earlier version as a new version.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request failed. The message tells the user why.</exception>
    public Task<RestoredSecretDto> RestoreSecretAsync(string name, int version) =>
        SendAsync<RestoredSecretDto>(
            HttpMethod.Post, new SecretRequest("restore", name, IsChange: true, version), $"/restore/{version}");

    private async Task<T> SendAsync<T>(
        HttpMethod method, SecretRequest secret, string subPath = "", HttpContent? content = null, string? value = null)
    {
        using var response = await SendAsync(method, secret, subPath, content, value);
        try
        {
            return await System.Text.Json.JsonSerializer.DeserializeAsync<T>(await response.Content.ReadAsStreamAsync())
                ?? throw new InvalidOperationException(secret.DescribeUnreadableAnswer());
        }
        catch (System.Text.Json.JsonException)
        {
            // Not kept as the inner exception, because its text can quote the answer.
            throw new InvalidOperationException(secret.DescribeUnreadableAnswer());
        }
    }

    /// <summary>
    /// Send a request about one secret. Only a successful answer is returned.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, SecretRequest secret, string subPath = "", HttpContent? content = null, string? value = null)
    {
        // The first three would become another path, and the last one is the search.
        if (secret.Name is "" or "." or ".." || secret.Name.Equals("search", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"'{secret.Name}' cannot be the name of a secret. Use another name.");

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(
                method, $"{_apiUrl}/api/secrets/{Uri.EscapeDataString(secret.Name)}{subPath}");
            request.Content = content;
            response = await _httpClient.SendAsync(request);
        }
        catch (Exception ex) when (secret.DescribeException(ex, _apiUrl) is { } message)
        {
            throw new InvalidOperationException(message);
        }

        try
        {
            ThrowOnRedirect(response);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(await secret.DescribeStatusAsync(
                    response, _httpClient.DefaultRequestHeaders.Authorization?.Parameter, value));
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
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
