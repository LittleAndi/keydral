using Keydral.Storage.Entities;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Repository interface for Secret entity with specialized queries.
/// </summary>
public interface ISecretRepository : IAuditedRepository<Secret>
{
    /// <summary>
    /// Get the secret with this name. Deleted secrets are ignored: there can be several with the same name.
    /// </summary>
    Task<Secret?> GetByNameAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a page of the non-deleted secrets that the filter includes, by name, and how many there are in total.
    /// The secrets have no encrypted values.
    /// </summary>
    Task<(IEnumerable<Secret> Items, int TotalCount)> GetReadableSecretsAsync(
        ResourceFilter readable,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a page of the non-deleted secrets that the filter includes and that match advanced search filters,
    /// last updated first, and how many there are in total. The secrets have no encrypted values.
    /// </summary>
    Task<(IEnumerable<Secret> Items, int TotalCount)> SearchReadableSecretsAsync(
        ResourceFilter readable,
        string? query,
        string? namePattern,
        string? description,
        IReadOnlyCollection<string>? tags,
        DateTime? createdAfter,
        DateTime? createdBefore,
        DateTime? updatedAfter,
        DateTime? updatedBefore,
        string? createdBy,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if a secret name exists (ignoring soft-deletes).
    /// </summary>
    Task<bool> SecretNameExistsAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a page of the versions of a secret, oldest first and without their encrypted values, and how many
    /// there are in total.
    /// </summary>
    Task<(IEnumerable<SecretVersion> Items, int TotalCount)> GetSecretVersionsAsync(
        Guid secretId, int pageNumber, int pageSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a specific version of a secret.
    /// </summary>
    Task<SecretVersion?> GetSecretVersionAsync(Guid secretId, int versionNumber, CancellationToken cancellationToken = default);
}
