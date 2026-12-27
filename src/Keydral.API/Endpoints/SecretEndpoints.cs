using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Keydral.API.Models;
using Keydral.API.Auditing;
using Keydral.API.Authorization;
using Keydral.API.Middleware;
using Keydral.API.RateLimiting;
using Keydral.API.Search;
using Keydral.Core;
using Keydral.Core.Authorization;
using Keydral.Core.Authentication;
using Keydral.Encryption;
using Keydral.Encryption.Models;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;
using System.Diagnostics;
using System.Globalization;

namespace Keydral.API.Endpoints;

/// <summary>
/// Extension methods for mapping secret endpoints.
/// </summary>
public static class SecretEndpoints
{
    private const string TagName = "secrets";
    private const string ResourceType = "Secret";
    private const string AccessDenied = "Access denied by RBAC policy";
    private const string SecretNotFound = "Secret not found";
    private const string EmptyValue = "Secret value cannot be empty";
    private const string NameExists = "A secret with this name already exists. Nothing was saved.";
    private const string NameOfDeletedSecret = "The name belongs to a deleted secret and cannot be used again. Nothing was saved.";
    private const string UnreadableValue = "The stored value cannot be decrypted";
    private const string VersionNotFound = "The secret has no such version. Nothing was changed.";

    public static void MapSecretEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/secrets")
            .WithTags(TagName);

        group.MapGet("/search", SearchSecrets)
            .WithName("SearchSecrets")
            .WithDescription("Search secrets with full-text and advanced filters")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.GetSecretsPolicy));

        group.MapGet("/", ListSecrets)
            .WithName("ListSecrets")
            .WithDescription("List all secrets (without values)")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.GetSecretsPolicy));

        group.MapGet("/{name}", GetSecret)
            .WithName("GetSecret")
            .WithDescription("Get a specific secret by name")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.GetSecretsPolicy));

        group.MapPost("/", CreateSecret)
            .WithName("CreateSecret")
            .WithDescription("Create a new secret. An existing secret is never changed")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.PostSecretsPolicy));

        group.MapPut("/{name}", UpdateSecret)
            .WithName("UpdateSecret")
            .WithDescription("Create a secret, or update it if it exists")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.PostSecretsPolicy));

        group.MapDelete("/{name}", DeleteSecret)
            .WithName("DeleteSecret")
            .WithDescription("Delete a secret (soft delete)")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.PostSecretsPolicy));

        group.MapGet("/{name}/versions", GetSecretVersions)
            .WithName("GetSecretVersions")
            .WithDescription("Get version history for a secret")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.GetSecretsPolicy));

        group.MapPost("/{name}/restore/{version}", RestoreSecretVersion)
            .WithName("RestoreSecretVersion")
            .WithDescription("Store the value of an earlier version as a new version")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.PostSecretsPolicy));
    }

    /// <summary>
    /// List all secrets (without values).
    /// </summary>
    private static async Task<Results<Ok<PaginatedResponse<SecretListItemResponse>>, UnauthorizedHttpResult>> ListSecrets(
        HttpContext context,
        ISecretRepository secretRepository,
        IRbacPolicyEngine policyEngine,
        ILogger<Program> logger,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 50)
    {
        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            // Get all secrets (we'll filter by permission)
            var secrets = await secretRepository.GetActiveSecretsAsync();
            var allowedSecrets = await SearchEndpoints.FilterReadableSecretsAsync(secrets, userContext, policyEngine);
            var response = SearchFilterService.Paginate(
                allowedSecrets.Select(SearchFilterService.ToSecretListItem),
                pageNumber,
                pageSize);

            return TypedResults.Ok(response);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error listing secrets");
            throw;
        }
    }

    /// <summary>
    /// Search secrets with full-text and advanced filters.
    /// </summary>
    private static async Task<Results<Ok<PaginatedResponse<SecretListItemResponse>>, BadRequest<string>, UnauthorizedHttpResult>> SearchSecrets(
        HttpContext context,
        ISecretRepository secretRepository,
        IRbacPolicyEngine policyEngine,
        [FromQuery(Name = "q")] string? query = null,
        [FromQuery] string? tags = null,
        [FromQuery(Name = "created-after")] string? createdAfter = null,
        [FromQuery(Name = "created-before")] string? createdBefore = null,
        [FromQuery(Name = "updated-after")] string? updatedAfter = null,
        [FromQuery(Name = "updated-before")] string? updatedBefore = null,
        [FromQuery(Name = "created-by")] string? createdBy = null,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 50,
        ILogger<Program>? logger = null)
    {
        var userContext = context.GetUserContext();
        if (userContext == null)
        {
            return TypedResults.Unauthorized();
        }

        try
        {
            var createdAfterFilter = ParseUtcDateFilter(createdAfter, endOfDay: false);
            var createdBeforeFilter = ParseUtcDateFilter(createdBefore, endOfDay: true);
            var updatedAfterFilter = ParseUtcDateFilter(updatedAfter, endOfDay: false);
            var updatedBeforeFilter = ParseUtcDateFilter(updatedBefore, endOfDay: true);
            var searchRequest = new SecretSearchRequest
            {
                Query = query,
                Tags = ParseCsv(tags),
                CreatedAfter = createdAfterFilter,
                CreatedBefore = createdBeforeFilter,
                UpdatedAfter = updatedAfterFilter,
                UpdatedBefore = updatedBeforeFilter,
                CreatedBy = createdBy,
                PageNumber = pageNumber,
                PageSize = pageSize
            };

            var filteredSecretCandidates = await secretRepository.GetSecretsFilteredAsync(
                searchRequest.Query,
                searchRequest.NamePattern,
                searchRequest.Description,
                searchRequest.Tags,
                searchRequest.CreatedAfter,
                searchRequest.CreatedBefore,
                searchRequest.UpdatedAfter,
                searchRequest.UpdatedBefore,
                searchRequest.CreatedBy);
            var allowedSecrets = await SearchEndpoints.FilterReadableSecretsAsync(filteredSecretCandidates, userContext, policyEngine);
            var filteredSecrets = allowedSecrets.Select(SearchFilterService.ToSecretListItem);

            return TypedResults.Ok(SearchFilterService.Paginate(filteredSecrets, pageNumber, pageSize));
        }
        catch (BadHttpRequestException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error searching secrets");
            throw;
        }
    }

    /// <summary>
    /// Get a specific secret by name.
    /// </summary>
    private static async Task<Results<Ok<SecretResponse>, NotFound, ForbidHttpResult, UnauthorizedHttpResult, ProblemHttpResult>> GetSecret(
        string name,
        HttpContext context,
        ISecretRepository secretRepository,
        IEncryptionService encryptionService,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("READ", ResourceType, name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            // Check RBAC policy
            var canRead = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:read");

            if (!canRead)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var secret = await FindSecretAsync(secretRepository, name);
            if (secret == null || secret.IsDeleted)
            {
                auditTrail.FailureReason = SecretNotFound;
                return TypedResults.NotFound();
            }

            // Decrypt the secret value
            var decryptedValue = await encryptionService.DecryptAsync(
                new EncryptedSecret(
                    secret.EncryptedValue,
                    secret.EncryptedDataKey ?? string.Empty,
                    secret.InitializationVector ?? string.Empty,
                    secret.AuthenticationTag ?? string.Empty,
                    secret.KeyInitializationVector ?? string.Empty,
                    secret.KeyAuthenticationTag ?? string.Empty,
                    secret.EncryptionKeyId
                ),
                new EncryptionContext(secret.Id, secret.Name, secret.CurrentVersion));

            // Must succeed before the value leaves the API.
            await auditTrail.RecordReadAsync(secret.Id);

            var response = new SecretResponse
            {
                Id = secret.Id,
                Name = secret.Name,
                Description = secret.Description,
                Value = decryptedValue,
                Version = secret.CurrentVersion,
                CreatedAt = secret.CreatedAt,
                UpdatedAt = secret.UpdatedAt,
                CreatedBy = secret.CreatedBy,
                IsDeleted = secret.IsDeleted,
                Tags = secret.Tags
            };

            return TypedResults.Ok(response);
        }
        catch (SecretDecryptionException ex)
        {
            // The reason is for administrators only.
            logger.LogError(ex, "Cannot decrypt secret {Name}: {Reason}", name, ex.Message);
            auditTrail.FailureReason = UnreadableValue;
            return TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError, title: UnreadableValue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting secret {Name}", name);
            throw;
        }
    }

    /// <summary>
    /// Create a new secret with the name in the request body.
    /// </summary>
    private static async Task<Results<Created<SecretResponse>, BadRequest<string>, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult>> CreateSecret(
        CreateSecretRequest request,
        HttpContext context,
        ISecretRepository secretRepository,
        IEncryptionService encryptionService,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("CREATE", ResourceType, request.Name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            var canCreate = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{request.Name}",
                "secrets:write");

            if (!canCreate)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var answer = await StoreNewSecretAsync(
                request.Name, request, userContext, secretRepository, encryptionService, auditTrail);
            return answer.Result switch
            {
                Created<SecretResponse> created => created,
                BadRequest<string> invalid => invalid,
                Conflict<string> conflict => conflict,
                _ => throw new UnreachableException()
            };
        }
        catch (Exception ex) when (ex is not AuditUnavailableException)
        {
            logger.LogError(ex, "Error creating secret");
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status400BadRequest, "Failed to create secret");
            return TypedResults.BadRequest("Failed to create secret");
        }
    }

    /// <summary>
    /// Check and store a new secret. The caller has already checked that the user may write a secret with this
    /// name, so the answers may tell whether the name is in use.
    /// </summary>
    private static async Task<Results<Created<SecretResponse>, BadRequest<string>, Conflict<string>>> StoreNewSecretAsync(
        string name,
        CreateUpdateSecretRequest request,
        UserContext userContext,
        ISecretRepository secretRepository,
        IEncryptionService encryptionService,
        AuditTrail auditTrail)
    {
        var problem = SecretName.GetError(name)
            ?? (string.IsNullOrWhiteSpace(request.Value) ? EmptyValue : null);
        if (problem != null)
        {
            auditTrail.FailureReason = problem;
            return TypedResults.BadRequest(problem);
        }

        var conflict = await secretRepository.SecretNameExistsAsync(name) ? NameExists
            : await secretRepository.IsNameOfDeletedSecretAsync(name) ? NameOfDeletedSecret
            : null;
        if (conflict != null)
        {
            auditTrail.FailureReason = conflict;
            return TypedResults.Conflict(conflict);
        }

        // Encrypt the secret
        var secretId = Guid.NewGuid();
        const int firstVersion = 1;
        var encryptedSecret = await encryptionService.EncryptAsync(
            request.Value, new EncryptionContext(secretId, name, firstVersion));

        // Create database record
        var secret = new Secret
        {
            Id = secretId,
            Name = name,
            Description = request.Description,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = userContext.Username,
            Tags = request.Tags,
            IsDeleted = false
        };
        SetValue(secret, encryptedSecret, firstVersion, userContext);

        try
        {
            await auditTrail.SaveChangeAsync(
                StatusCodes.Status201Created,
                entry => secretRepository.AddWithAuditAsync(secret, entry),
                secret.Id);
        }
        catch (SecretNameTakenException)
        {
            // Another request created the secret after the check above. Its value must not be overwritten.
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, NameExists);
            return TypedResults.Conflict(NameExists);
        }

        var response = new SecretResponse
        {
            Id = secret.Id,
            Name = secret.Name,
            Description = secret.Description,
            Value = request.Value,
            Version = secret.CurrentVersion,
            CreatedAt = secret.CreatedAt,
            UpdatedAt = secret.UpdatedAt,
            CreatedBy = secret.CreatedBy,
            IsDeleted = secret.IsDeleted,
            Tags = secret.Tags
        };

        return TypedResults.Created($"/api/secrets/{secret.Name}", response);
    }

    /// <summary>
    /// Update a secret, or create it if it does not exist. The answer to an update describes the stored secret
    /// only if the user may read it.
    /// </summary>
    private static async Task<Results<Results<Ok<UpdatedSecretResponse>, Ok<SecretResponse>>, Created<SecretResponse>, BadRequest<string>, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult>> UpdateSecret(
        string name,
        CreateUpdateSecretRequest request,
        HttpContext context,
        ISecretRepository secretRepository,
        IEncryptionService encryptionService,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("UPDATE", ResourceType, name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            var canUpdate = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:write");

            if (!canUpdate)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var secret = await FindSecretAsync(secretRepository, name);
            if (secret == null || secret.IsDeleted)
            {
                auditTrail.Begin("CREATE", ResourceType, name);
                var answer = await StoreNewSecretAsync(
                    name, request, userContext, secretRepository, encryptionService, auditTrail);
                return answer.Result switch
                {
                    Created<SecretResponse> created => created,
                    BadRequest<string> invalid => invalid,
                    Conflict<string> conflict => conflict,
                    _ => throw new UnreachableException()
                };
            }

            if (string.IsNullOrWhiteSpace(request.Value))
            {
                auditTrail.FailureReason = EmptyValue;
                return TypedResults.BadRequest(EmptyValue);
            }

            // Checked before saving, so that an error here cannot make a saved update look failed.
            var canRead = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:read");

            // Encrypt the new value
            var newVersion = secret.CurrentVersion + 1;
            var encryptedSecret = await encryptionService.EncryptAsync(
                request.Value, new EncryptionContext(secret.Id, secret.Name, newVersion));

            // Update secret
            SetValue(secret, encryptedSecret, newVersion, userContext);
            secret.Description = request.Description ?? secret.Description;
            secret.Tags = request.Tags ?? secret.Tags;

            await auditTrail.SaveChangeAsync(
                StatusCodes.Status200OK,
                entry => secretRepository.UpdateWithAuditAsync(secret, entry),
                secret.Id);

            // The API description shows only the last type for a status, which should be the complete one.
            Results<Ok<UpdatedSecretResponse>, Ok<SecretResponse>> answerToUpdate = canRead
                ? TypedResults.Ok(new SecretResponse
                {
                    Id = secret.Id,
                    Name = secret.Name,
                    Description = secret.Description,
                    Value = request.Value,
                    Version = secret.CurrentVersion,
                    CreatedAt = secret.CreatedAt,
                    UpdatedAt = secret.UpdatedAt,
                    CreatedBy = secret.CreatedBy,
                    IsDeleted = secret.IsDeleted,
                    Tags = secret.Tags
                })
                : TypedResults.Ok(new UpdatedSecretResponse
                {
                    Name = secret.Name,
                    Description = request.Description,
                    Value = request.Value,
                    Version = secret.CurrentVersion,
                    UpdatedAt = secret.UpdatedAt,
                    Tags = request.Tags
                });
            return answerToUpdate;
        }
        catch (DbUpdateConcurrencyException)
        {
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
            return TypedResults.Conflict(AuditTrail.ConcurrentChange);
        }
        catch (Exception ex) when (ex is not AuditUnavailableException)
        {
            logger.LogError(ex, "Error updating secret {Name}", name);
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status400BadRequest, "Failed to update secret");
            return TypedResults.BadRequest("Failed to update secret");
        }
    }

    /// <summary>
    /// Delete a secret (soft delete).
    /// </summary>
    private static async Task<Results<NoContent, NotFound, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult>> DeleteSecret(
        string name,
        HttpContext context,
        ISecretRepository secretRepository,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("DELETE", ResourceType, name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            var canDelete = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:delete");

            if (!canDelete)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var secret = await FindSecretAsync(secretRepository, name);
            if (secret == null || secret.IsDeleted)
            {
                auditTrail.FailureReason = SecretNotFound;
                return TypedResults.NotFound();
            }

            // Soft delete
            secret.IsDeleted = true;
            secret.UpdatedAt = DateTime.UtcNow;

            await auditTrail.SaveChangeAsync(
                StatusCodes.Status204NoContent,
                entry => secretRepository.UpdateWithAuditAsync(secret, entry),
                secret.Id);

            return TypedResults.NoContent();
        }
        catch (DbUpdateConcurrencyException)
        {
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
            return TypedResults.Conflict(AuditTrail.ConcurrentChange);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting secret {Name}", name);
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status500InternalServerError, "Failed to delete secret");
            throw;
        }
    }

    /// <summary>
    /// Get version history for a secret.
    /// </summary>
    private static async Task<Results<Ok<List<SecretVersionResponse>>, ForbidHttpResult, UnauthorizedHttpResult>> GetSecretVersions(
        string name,
        HttpContext context,
        ISecretRepository secretRepository,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("LIST_VERSIONS", ResourceType, name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            var canRead = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:read");

            if (!canRead)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var secret = await FindSecretAsync(secretRepository, name);
            if (secret == null)
                return TypedResults.Ok(new List<SecretVersionResponse>());

            var versions = await secretRepository.GetSecretVersionsAsync(secret.Id);
            var response = versions
                .Select(v => new SecretVersionResponse
                {
                    VersionNumber = v.VersionNumber,
                    ChangeDescription = v.ChangeDescription,
                    CreatedAt = v.CreatedAt,
                    CreatedBy = v.CreatedBy
                })
                .ToList();

            return TypedResults.Ok(response);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting secret versions for {Name}", name);
            throw;
        }
    }

    /// <summary>
    /// Store the value of an earlier version as a new version. The earlier version is not changed. The answer
    /// does not describe the secret, because the user may be allowed to write it but not to read it.
    /// </summary>
    private static async Task<Results<Ok<RestoredSecretResponse>, NotFound<string>, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult, ProblemHttpResult>> RestoreSecretVersion(
        string name,
        int version,
        HttpContext context,
        ISecretRepository secretRepository,
        IEncryptionService encryptionService,
        IRbacPolicyEngine policyEngine,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("UPDATE", ResourceType, name, metadata: new() { ["operation"] = "restore", ["version"] = version });

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();

        try
        {
            var canUpdate = await policyEngine.CanPerformAsync(
                userContext,
                $"/secrets/{name}",
                "secrets:write");

            if (!canUpdate)
            {
                auditTrail.FailureReason = AccessDenied;
                return TypedResults.Forbid();
            }

            var secret = await FindSecretAsync(secretRepository, name);
            if (secret == null || secret.IsDeleted)
            {
                auditTrail.FailureReason = SecretNotFound;
                return TypedResults.NotFound(SecretNotFound);
            }

            var earlier = await secretRepository.GetSecretVersionAsync(secret.Id, version);
            if (earlier == null)
            {
                auditTrail.FailureReason = VersionNotFound;
                return TypedResults.NotFound(VersionNotFound);
            }

            // The stored value belongs to the earlier version number, so it must be encrypted again.
            var value = await encryptionService.DecryptAsync(
                new EncryptedSecret(
                    earlier.EncryptedValue,
                    earlier.EncryptedDataKey,
                    earlier.InitializationVector,
                    earlier.AuthenticationTag,
                    earlier.KeyInitializationVector,
                    earlier.KeyAuthenticationTag,
                    earlier.EncryptionKeyId),
                new EncryptionContext(secret.Id, secret.Name, earlier.VersionNumber));
            var newVersion = secret.CurrentVersion + 1;
            var encryptedSecret = await encryptionService.EncryptAsync(
                value, new EncryptionContext(secret.Id, secret.Name, newVersion));
            SetValue(secret, encryptedSecret, newVersion, userContext, $"Restored from version {version}");

            await auditTrail.SaveChangeAsync(
                StatusCodes.Status200OK,
                entry => secretRepository.UpdateWithAuditAsync(secret, entry),
                secret.Id,
                change: new() { ["newVersion"] = newVersion });

            return TypedResults.Ok(new RestoredSecretResponse
            {
                Name = secret.Name,
                Version = secret.CurrentVersion,
                UpdatedAt = secret.UpdatedAt
            });
        }
        catch (SecretDecryptionException ex)
        {
            // The reason is for administrators only.
            logger.LogError(ex, "Cannot decrypt version {Version} of secret {Name}: {Reason}", version, name, ex.Message);
            auditTrail.FailureReason = UnreadableValue;
            return TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError, title: UnreadableValue);
        }
        catch (DbUpdateConcurrencyException)
        {
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
            return TypedResults.Conflict(AuditTrail.ConcurrentChange);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error restoring secret {Name} to version {Version}", name, version);
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status500InternalServerError, "Failed to restore secret");
            throw;
        }
    }

    /// <summary>
    /// Give a secret a new current value, and add the value to its version history. Both are saved with the
    /// secret. The value must be encrypted for this version number.
    /// </summary>
    private static void SetValue(
        Secret secret, EncryptedSecret encrypted, int version, UserContext userContext, string? changeDescription = null)
    {
        secret.EncryptedValue = encrypted.EncryptedData;
        secret.EncryptedDataKey = encrypted.EncryptedDataKey;
        secret.InitializationVector = encrypted.InitializationVector;
        secret.AuthenticationTag = encrypted.AuthenticationTag;
        secret.KeyInitializationVector = encrypted.KeyInitializationVector;
        secret.KeyAuthenticationTag = encrypted.KeyAuthenticationTag;
        secret.EncryptionKeyId = encrypted.EncryptionKeyId;
        secret.CurrentVersion = version;
        secret.UpdatedAt = DateTime.UtcNow;
        secret.Versions.Add(new SecretVersion
        {
            SecretId = secret.Id,
            VersionNumber = version,
            EncryptedValue = encrypted.EncryptedData,
            EncryptedDataKey = encrypted.EncryptedDataKey,
            InitializationVector = encrypted.InitializationVector,
            AuthenticationTag = encrypted.AuthenticationTag,
            KeyInitializationVector = encrypted.KeyInitializationVector,
            KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
            EncryptionKeyId = encrypted.EncryptionKeyId,
            CreatedAt = secret.UpdatedAt,
            CreatedBy = userContext.Username,
            ChangeDescription = changeDescription
        });
    }

    /// <summary>
    /// Load the secret with exactly this name, which is the name that access was checked for. The database
    /// may compare names in another way, for example without regard to case.
    /// </summary>
    private static async Task<Secret?> FindSecretAsync(ISecretRepository secretRepository, string name)
    {
        var secret = await secretRepository.GetByNameAsync(name);
        return string.Equals(secret?.Name, name, StringComparison.Ordinal) ? secret : null;
    }

    private static List<string> ParseCsv(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static DateTime? ParseUtcDateFilter(string? value, bool endOfDay)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
        {
            var dateTime = parsedDate.ToDateTime(endOfDay ? TimeOnly.MaxValue : TimeOnly.MinValue, DateTimeKind.Utc);
            return endOfDay ? dateTime.AddTicks(-(dateTime.Ticks % TimeSpan.TicksPerMicrosecond == 0 ? 0 : 0)) : dateTime;
        }

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDateTime))
        {
            return DateTime.SpecifyKind(parsedDateTime, DateTimeKind.Utc);
        }

        throw new BadHttpRequestException($"Invalid date filter '{value}'. Use yyyy-MM-dd.");
    }
}
