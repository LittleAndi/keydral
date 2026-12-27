using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Keydral.Storage.Entities;
using Npgsql;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Repository implementation for Secret entity with specialized query logic.
/// </summary>
public class SecretRepository : AuditedRepository<Secret>, ISecretRepository
{
    // Without an explicit escape character Npgsql emits ESCAPE '', which disables backslash escaping.
    private const string LikeEscape = @"\";

    private const string NameIndex = "IX_Secrets_Name";

    /// <summary>
    /// Constructor.
    /// </summary>
    public SecretRepository(ApplicationDbContext context) : base(context)
    {
    }

    /// <summary>
    /// Add a new secret together with its versions and its audit entry, and register its master key if necessary.
    /// </summary>
    /// <exception cref="SecretNameTakenException">Another secret has the name. Nothing was saved.</exception>
    public override async Task<Secret> AddWithAuditAsync(Secret entity, AuditLog auditLog, CancellationToken cancellationToken = default)
    {
        try
        {
            return await SaveValueAsync(
                entity.EncryptionKeyId,
                replacedVersion: null,
                () => base.AddWithAuditAsync(entity, auditLog, cancellationToken),
                cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: NameIndex
        })
        {
            throw new SecretNameTakenException(ex);
        }
    }

    /// <summary>
    /// Update a secret together with its audit entry. If the value changes, its new version is saved with it,
    /// and its master key is registered if necessary.
    /// </summary>
    /// <exception cref="DbUpdateConcurrencyException">
    /// Another request changed the secret after it was loaded. Nothing was saved.
    /// </exception>
    public override async Task<Secret> UpdateWithAuditAsync(Secret entity, AuditLog auditLog, CancellationToken cancellationToken = default)
    {
        var entry = Context.Entry(entity);
        if (!entry.Property(secret => secret.EncryptedValue).IsModified)
            return await base.UpdateWithAuditAsync(entity, auditLog, cancellationToken);

        var replacedVersion = entry.Property(secret => secret.CurrentVersion).OriginalValue;
        try
        {
            return await SaveValueAsync(
                entity.EncryptionKeyId,
                (entity.Id, replacedVersion),
                () => base.UpdateWithAuditAsync(entity, auditLog, cancellationToken),
                cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // The version can be inserted before the secret is updated. If another request has already saved a
            // version with this number, that insert fails before the concurrency token is checked.
            if (await VersionExistsAsync(entity.Id, entity.CurrentVersion, cancellationToken))
                throw new DbUpdateConcurrencyException("The version was saved by another request", ex);
            throw;
        }
    }

    /// <summary>
    /// Save a secret with a new value. Its master key may not be registered yet, and the version that it
    /// replaces may not be stored. What is missing is added in the same transaction.
    /// </summary>
    private async Task<Secret> SaveValueAsync(
        Guid masterKeyId, (Guid SecretId, int Number)? replacedVersion, Func<Task<Secret>> save, CancellationToken cancellationToken)
    {
        var isKeyRegistered = await Context.EncryptionKeys.AnyAsync(key => key.Id == masterKeyId, cancellationToken);
        var isReplacedVersionStored = replacedVersion is not { } replaced
            || await VersionExistsAsync(replaced.SecretId, replaced.Number, cancellationToken);
        if (isKeyRegistered && isReplacedVersionStored)
            return await save();

        await using var transaction = await Context.Database.BeginTransactionAsync(cancellationToken);
        if (!isReplacedVersionStored)
            await StoreCurrentVersionAsync(replacedVersion!.Value.SecretId, replacedVersion.Value.Number, cancellationToken);
        if (!isKeyRegistered)
            await RegisterMasterKeyAsync(masterKeyId, cancellationToken);
        var saved = await save();
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    /// <summary>
    /// Register a master key. Another request, possibly to another API instance, can register the same key at
    /// the same time. This waits until that request has saved or failed, and then does nothing or adds the row.
    /// </summary>
    private async Task RegisterMasterKeyAsync(Guid masterKeyId, CancellationToken cancellationToken)
    {
        var masterKey = new EncryptionKey { Id = masterKeyId, KeyId = masterKeyId.ToString() };
        await Context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "EncryptionKeys" ("Id", "KeyId", "Algorithm", "IsActive", "CreatedAt")
            VALUES ({masterKey.Id}, {masterKey.KeyId}, {masterKey.Algorithm}, {masterKey.IsActive}, {masterKey.CreatedAt})
            ON CONFLICT DO NOTHING
            """,
            cancellationToken);
    }

    /// <summary>
    /// Copy the stored value of a secret to its version history before it is replaced. This is only needed for
    /// values saved by an API instance without version history, after the migration SecretVersionEncryption
    /// copied the others. A value that cannot be decrypted, because a field or its master key is missing, is
    /// not copied.
    /// </summary>
    private async Task StoreCurrentVersionAsync(Guid secretId, int versionNumber, CancellationToken cancellationToken)
    {
        await Context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "SecretVersions" (
                "Id", "SecretId", "VersionNumber", "EncryptedValue", "EncryptedDataKey", "InitializationVector",
                "AuthenticationTag", "KeyInitializationVector", "KeyAuthenticationTag", "EncryptionKeyId",
                "CreatedAt", "CreatedBy")
            SELECT
                {Guid.NewGuid()}, s."Id", s."CurrentVersion", s."EncryptedValue", s."EncryptedDataKey", s."InitializationVector",
                s."AuthenticationTag", s."KeyInitializationVector", s."KeyAuthenticationTag", s."EncryptionKeyId",
                s."UpdatedAt", CASE WHEN s."CurrentVersion" = 1 THEN s."CreatedBy" END
            FROM "Secrets" s
            JOIN "EncryptionKeys" k ON k."Id" = s."EncryptionKeyId"
            WHERE s."Id" = {secretId}
              AND s."CurrentVersion" = {versionNumber}
              AND s."EncryptedDataKey" IS NOT NULL
              AND s."InitializationVector" IS NOT NULL
              AND s."AuthenticationTag" IS NOT NULL
              AND s."KeyInitializationVector" IS NOT NULL
              AND s."KeyAuthenticationTag" IS NOT NULL
            ON CONFLICT DO NOTHING
            """,
            cancellationToken);
    }

    private Task<bool> VersionExistsAsync(Guid secretId, int versionNumber, CancellationToken cancellationToken) =>
        Context.SecretVersions.AnyAsync(
            version => version.SecretId == secretId && version.VersionNumber == versionNumber, cancellationToken);

    /// <summary>
    /// Get a secret by name.
    /// </summary>
    public async Task<Secret?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        return await Context.Secrets
            .Where(s => s.Name == name && !s.IsDeleted)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Get all non-deleted secrets.
    /// </summary>
    public async Task<IEnumerable<Secret>> GetActiveSecretsAsync(CancellationToken cancellationToken = default)
    {
        return await Context.Secrets
            .Where(s => !s.IsDeleted)
            .OrderBy(s => s.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get non-deleted secrets matching advanced search filters.
    /// </summary>
    public async Task<IEnumerable<Secret>> GetSecretsFilteredAsync(
        string? query,
        string? namePattern,
        string? description,
        IReadOnlyCollection<string>? tags,
        DateTime? createdAfter,
        DateTime? createdBefore,
        DateTime? updatedAfter,
        DateTime? updatedBefore,
        string? createdBy,
        CancellationToken cancellationToken = default)
    {
        return await BuildFilteredQuery(query, namePattern, description, tags, createdAfter, createdBefore, updatedAfter, updatedBefore, createdBy)
            .ToListAsync(cancellationToken);
    }

    internal IQueryable<Secret> BuildFilteredQuery(
        string? query,
        string? namePattern,
        string? description,
        IReadOnlyCollection<string>? tags,
        DateTime? createdAfter,
        DateTime? createdBefore,
        DateTime? updatedAfter,
        DateTime? updatedBefore,
        string? createdBy)
    {
        var secretQuery = Context.Secrets
            .AsNoTracking()
            .Where(secret => !secret.IsDeleted);

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var term in terms)
            {
                var searchPattern = BuildContainsPattern(term);
                secretQuery = secretQuery.Where(secret =>
                    EF.Functions.ILike(secret.Name, searchPattern, LikeEscape)
                    || (secret.Description != null && EF.Functions.ILike(secret.Description, searchPattern, LikeEscape))
                    || (secret.Tags != null && EF.Functions.ILike(secret.Tags, searchPattern, LikeEscape)));
            }
        }

        if (!string.IsNullOrWhiteSpace(namePattern))
        {
            secretQuery = secretQuery.Where(secret => EF.Functions.ILike(secret.Name, BuildWildcardLikePattern(namePattern), LikeEscape));
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            secretQuery = secretQuery.Where(secret =>
                secret.Description != null && EF.Functions.ILike(secret.Description, BuildContainsPattern(description), LikeEscape));
        }

        if (tags is { Count: > 0 })
        {
            foreach (var tag in tags.Where(tag => !string.IsNullOrWhiteSpace(tag)))
            {
                // Whole tag between commas, ignoring whitespace around the separators but not inside the tag.
                var exactTagPattern = $@"(^|,)\s*{Regex.Escape(tag.Trim())}\s*(,|$)";
                secretQuery = secretQuery.Where(secret =>
                    secret.Tags != null
                    && Regex.IsMatch(secret.Tags, exactTagPattern, RegexOptions.IgnoreCase));
            }
        }

        if (createdAfter.HasValue)
        {
            secretQuery = secretQuery.Where(secret => secret.CreatedAt >= createdAfter.Value);
        }

        if (createdBefore.HasValue)
        {
            secretQuery = secretQuery.Where(secret => secret.CreatedAt <= createdBefore.Value);
        }

        if (updatedAfter.HasValue)
        {
            secretQuery = secretQuery.Where(secret => secret.UpdatedAt >= updatedAfter.Value);
        }

        if (updatedBefore.HasValue)
        {
            secretQuery = secretQuery.Where(secret => secret.UpdatedAt <= updatedBefore.Value);
        }

        if (!string.IsNullOrWhiteSpace(createdBy))
        {
            secretQuery = secretQuery.Where(secret =>
                secret.CreatedBy != null && EF.Functions.ILike(secret.CreatedBy, BuildContainsPattern(createdBy), LikeEscape));
        }

        return secretQuery.OrderByDescending(secret => secret.UpdatedAt);
    }

    /// <summary>
    /// Get secrets matching a path pattern (with wildcard support).
    /// Supports patterns like "/team-a/*", "/team-a/db-*", "/admin/**".
    /// </summary>
    public async Task<IEnumerable<Secret>> GetSecretsByPathPatternAsync(string pattern, CancellationToken cancellationToken = default)
    {
        if (pattern == "*")
        {
            return await GetActiveSecretsAsync(cancellationToken);
        }

        // Simple glob pattern matching
        var regexPattern = System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*");

        var regex = new System.Text.RegularExpressions.Regex($"^{regexPattern}$");

        var all = await Context.Secrets
            .Where(s => !s.IsDeleted)
            .ToListAsync(cancellationToken);

        return all.Where(s => regex.IsMatch(s.Name));
    }

    /// <summary>
    /// Check if a secret name exists (ignoring soft-deletes).
    /// </summary>
    public async Task<bool> SecretNameExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        return await Context.Secrets
            .AnyAsync(s => s.Name == name && !s.IsDeleted, cancellationToken);
    }

    /// <summary>
    /// Check if a soft-deleted secret has this name. Its name stays in use.
    /// </summary>
    public async Task<bool> IsNameOfDeletedSecretAsync(string name, CancellationToken cancellationToken = default)
    {
        return await Context.Secrets
            .AnyAsync(s => s.Name == name && s.IsDeleted, cancellationToken);
    }

    /// <summary>
    /// Get all versions of a secret, without their encrypted values.
    /// </summary>
    public async Task<IEnumerable<SecretVersion>> GetSecretVersionsAsync(Guid secretId, CancellationToken cancellationToken = default)
    {
        return await Context.SecretVersions
            .Where(v => v.SecretId == secretId)
            .OrderBy(v => v.VersionNumber)
            .Select(v => new SecretVersion
            {
                Id = v.Id,
                SecretId = v.SecretId,
                VersionNumber = v.VersionNumber,
                EncryptionKeyId = v.EncryptionKeyId,
                CreatedAt = v.CreatedAt,
                ChangeDescription = v.ChangeDescription,
                CreatedBy = v.CreatedBy
            })
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get a specific version of a secret.
    /// </summary>
    public async Task<SecretVersion?> GetSecretVersionAsync(Guid secretId, int versionNumber, CancellationToken cancellationToken = default)
    {
        return await Context.SecretVersions
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.SecretId == secretId && v.VersionNumber == versionNumber, cancellationToken);
    }

    /// <summary>
    /// Soft-delete a secret (mark as deleted without removing from DB).
    /// </summary>
    public async Task SoftDeleteSecretAsync(Guid secretId, CancellationToken cancellationToken = default)
    {
        var secret = await GetByIdAsync(secretId, cancellationToken);
        if (secret != null)
        {
            secret.IsDeleted = true;
            secret.DeletedAt = DateTime.UtcNow;
            await UpdateAsync(secret, cancellationToken);
        }
    }

    /// <summary>
    /// Get secrets created or updated within a time range.
    /// </summary>
    public async Task<IEnumerable<Secret>> GetSecretsByDateRangeAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        return await Context.Secrets
            .Where(s => !s.IsDeleted &&
                    ((s.CreatedAt >= from && s.CreatedAt <= to) ||
                     (s.UpdatedAt >= from && s.UpdatedAt <= to)))
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private static string BuildContainsPattern(string value) => $"%{EscapeLikeFragment(value.Trim())}%";

    private static string BuildWildcardLikePattern(string value)
    {
        return EscapeLikeFragment(value.Trim()).Replace("*", "%");
    }

    private static string EscapeLikeFragment(string value)
    {
        return value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }
}
