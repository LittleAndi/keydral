using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Moq;
using Keydral.Encryption;
using Keydral.Storage.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Keydral.API.Tests;

/// <summary>
/// Checks over HTTP that every secret operation follows the stored policies.
/// </summary>
public class PolicyEnforcementTests
{
    private const string UserId = "f:5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11:alice";

    private static readonly Policy AllowAll = NewPolicy("*", "Allow", "secrets:*");

    private static Policy NewPolicy(string principal, string effect, string actions, string pattern = "/secrets/**") => new()
    {
        Name = "test",
        Principal = principal,
        ResourcePattern = pattern,
        Effect = effect,
        Actions = actions
    };

    /// <summary>
    /// The API names a new secret after the first 8 characters of the hash of its value, which
    /// differs per process and is sometimes shorter. Use a value for which creating a secret works.
    /// </summary>
    private static readonly string NewValue = Enumerable.Range(0, 100)
        .Select(number => $"value-{number}")
        .First(value => value.GetHashCode().ToString().Length >= 8);

    private static async Task<KeydralApiFactory> CreateFactoryAsync(params Policy[] policies)
    {
        var factory = new KeydralApiFactory { UseRealPolicyEngine = true };
        var encryption = factory.Services.GetRequiredService<IEncryptionService>();
        var secretId = Guid.NewGuid();
        var encrypted = await encryption.EncryptAsync("value", new EncryptionContext(secretId, "db-password", 1));
        var secrets = new[] { "db-password", "api-key" }
            .Select(name => new Secret
            {
                Id = name == "db-password" ? secretId : Guid.NewGuid(),
                Name = name,
                EncryptedValue = encrypted.EncryptedData,
                EncryptedDataKey = encrypted.EncryptedDataKey,
                InitializationVector = encrypted.InitializationVector,
                AuthenticationTag = encrypted.AuthenticationTag,
                KeyInitializationVector = encrypted.KeyInitializationVector,
                KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
                EncryptionKeyId = encrypted.EncryptionKeyId,
                CurrentVersion = 1
            })
            .ToList();

        factory.MockPolicyRepository
            .Setup(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(policies);
        factory.MockSecretRepository
            .Setup(repository => repository.GetActiveSecretsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(secrets);
        factory.MockSecretRepository
            .Setup(repository => repository.GetSecretsFilteredAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(secrets);
        factory.MockSecretRepository
            .Setup(repository => repository.GetByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) => secrets.SingleOrDefault(secret => secret.Name == name));
        factory.MockSecretRepository
            .Setup(repository => repository.GetSecretVersionsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SecretVersion { VersionNumber = 1 }]);
        factory.MockSecretRepository
            .Setup(repository => repository.GetSecretVersionAsync(secretId, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SecretVersion
            {
                VersionNumber = 1,
                EncryptedValue = encrypted.EncryptedData,
                EncryptedDataKey = encrypted.EncryptedDataKey,
                InitializationVector = encrypted.InitializationVector,
                AuthenticationTag = encrypted.AuthenticationTag,
                KeyInitializationVector = encrypted.KeyInitializationVector,
                KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
                EncryptionKeyId = encrypted.EncryptionKeyId
            });

        return factory;
    }

    private static HttpClient CreateClient(KeydralApiFactory factory)
    {
        var client = factory.CreateAuthenticatedClient(UserId, "secret-reader");
        client.DefaultRequestHeaders.Add("X-Test-Groups", "/team-a");
        return client;
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT")
            request.Content = JsonContent.Create(new { name = "new-secret", value = NewValue });

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    public static TheoryData<string> PrincipalsOfUser => new()
    {
        "*", UserId, $"user:{UserId}", "group:team-a", "role:secret-reader"
    };

    [Theory]
    [MemberData(nameof(PrincipalsOfUser))]
    public async Task Deny_AppliesToEveryOperation(string principal)
    {
        using var allowed = await CreateFactoryAsync(AllowAll);
        using var denied = await CreateFactoryAsync(
            AllowAll,
            NewPolicy(principal, "Deny", "secrets:delete", "/secrets/none"),
            NewPolicy(principal, "Deny", "secrets:*"));
        using var allowedClient = CreateClient(allowed);
        using var deniedClient = CreateClient(denied);

        foreach (var (method, path, allowedStatus) in new[]
        {
            ("GET", "/api/secrets/db-password", HttpStatusCode.OK),
            ("PUT", "/api/secrets/db-password", HttpStatusCode.OK),
            ("POST", "/api/secrets/db-password/restore/1", HttpStatusCode.OK),
            ("POST", "/api/secrets", HttpStatusCode.Created),
            ("DELETE", "/api/secrets/db-password", HttpStatusCode.NoContent)
        })
        {
            Assert.Equal((path, allowedStatus), (path, await SendAsync(allowedClient, method, path)));
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await SendAsync(deniedClient, method, path)));
        }

        denied.MockSecretRepository.Verify(
            repository => repository.AddWithAuditAsync(It.IsAny<Secret>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), Times.Never);
        denied.MockSecretRepository.Verify(
            repository => repository.UpdateWithAuditAsync(It.IsAny<Secret>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A database can be set up to ignore case when it compares names. Access was checked for the other name.
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/secrets/DB-password", HttpStatusCode.NotFound)]
    [InlineData("PUT", "/api/secrets/DB-password", HttpStatusCode.Conflict)]
    [InlineData("DELETE", "/api/secrets/DB-password", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/secrets/DB-password/restore/1", HttpStatusCode.NotFound)]
    public async Task SecretWithAnotherNameThanRequested_IsNotUsed(string method, string path, HttpStatusCode expected)
    {
        using var factory = await CreateFactoryAsync(AllowAll);
        using var client = CreateClient(factory);
        var stored = await factory.MockSecretRepository.Object.GetByNameAsync("db-password");
        factory.MockSecretRepository
            .Setup(repository => repository.GetByNameAsync("DB-password", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        factory.MockSecretRepository
            .Setup(repository => repository.SecretNameExistsAsync("DB-password", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        Assert.NotNull(stored);
        Assert.Equal(expected, await SendAsync(client, method, path));
        factory.MockSecretRepository.Verify(
            repository => repository.AddWithAuditAsync(It.IsAny<Secret>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), Times.Never);
        factory.MockSecretRepository.Verify(
            repository => repository.UpdateWithAuditAsync(It.IsAny<Secret>(), It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(PrincipalsOfUser))]
    public async Task Deny_AppliesToVersionsListAndSearch(string principal)
    {
        using var allowed = await CreateFactoryAsync(AllowAll);
        using var denied = await CreateFactoryAsync(
            AllowAll,
            NewPolicy(principal, "Deny", "secrets:write"),
            NewPolicy(principal, "Deny", "secrets:read", "/secrets/db-*"));
        using var allowedClient = CreateClient(allowed);
        using var deniedClient = CreateClient(denied);

        Assert.Equal(1, (await allowedClient.GetFromJsonAsync<JsonElement>("/api/secrets/db-password/versions")).GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(deniedClient, "GET", "/api/secrets/db-password/versions"));

        foreach (var (path, section) in new[]
        {
            ("/api/secrets", null),
            ("/api/secrets/search?q=e", null),
            ("/api/search?q=e", "secrets")
        })
        {
            Assert.Equal((2, "db-password,api-key"), await GetPageAsync(allowedClient, path, section));
            Assert.Equal((1, "api-key"), await GetPageAsync(deniedClient, path, section));
        }
    }

    [Theory]
    [MemberData(nameof(PrincipalsOfUser))]
    public async Task Allow_AppliesToSingleSecretAndList(string principal)
    {
        using var factory = await CreateFactoryAsync(NewPolicy(principal, "Allow", "secrets:read", "/secrets/db-*"));
        using var client = CreateClient(factory);
        using var otherClient = factory.CreateAuthenticatedClient("someone-else", "Secret-Reader");

        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, "GET", "/api/secrets/db-password"));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, "GET", "/api/secrets/api-key"));
        Assert.Equal((1, "db-password"), await GetPageAsync(client, "/api/secrets", null));
        Assert.Equal(principal == "*" ? (1, "db-password") : (0, ""), await GetPageAsync(otherClient, "/api/secrets", null));
    }

    private static async Task<(int TotalCount, string Names)> GetPageAsync(HttpClient client, string path, string? section)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(path);
        if (section != null)
            page = page.GetProperty(section);

        var names = page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("name").GetString());
        return (page.GetProperty("totalCount").GetInt32(), string.Join(',', names));
    }
}
