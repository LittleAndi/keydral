using Keydral.API.Models;
using Keydral.API.Auditing;
using Keydral.API.Authorization;
using Keydral.API.Middleware;
using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage.Repositories;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Keydral.API.Endpoints;

/// <summary>
/// Extension methods for mapping policy endpoints.
/// </summary>
public static class PolicyEndpoints
{
    private const string TagName = "policies";
    private const string ResourceType = "Policy";
    private const string AccessDenied = "The secret-admin role is required";
    private const string PolicyNotFound = "Policy not found";

    public static void MapPolicyEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/policies")
            .WithTags(TagName);

        group.MapGet("/", ListPolicies)
            .WithName("ListPolicies")
            .WithDescription("List all RBAC policies");

        group.MapGet("/{id}", GetPolicy)
            .WithName("GetPolicy")
            .WithDescription("Get a specific policy by ID");

        group.MapPost("/", CreatePolicy)
            .WithName("CreatePolicy")
            .WithDescription("Create a new RBAC policy");

        group.MapPut("/{id}", UpdatePolicy)
            .WithName("UpdatePolicy")
            .WithDescription("Update an existing policy");

        group.MapDelete("/{id}", DeletePolicy)
            .WithName("DeletePolicy")
            .WithDescription("Delete a policy (soft delete)");
    }

    /// <summary>
    /// List all policies (requires admin role).
    /// </summary>
    private static async Task<Results<Ok<List<PolicyResponse>>, ForbidHttpResult, UnauthorizedHttpResult>> ListPolicies(
        HttpContext context,
        IPolicyRepository policyRepository,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("READ", ResourceType, resourceId: null);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();
        if (!userContext.HasRole("secret-admin"))
        {
            auditTrail.FailureReason = AccessDenied;
            return TypedResults.Forbid();
        }

        try
        {
            var policies = await policyRepository.GetActivePoliciesAsync();
            var response = policies.Select(p => MapToDto(p)).ToList();
            return TypedResults.Ok(response);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error listing policies");
            throw;
        }
    }

    /// <summary>
    /// Get a specific policy by ID.
    /// </summary>
    private static async Task<Results<Ok<PolicyResponse>, NotFound, ForbidHttpResult, UnauthorizedHttpResult>> GetPolicy(
        Guid id,
        HttpContext context,
        IPolicyRepository policyRepository,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("READ", ResourceType, id.ToString());

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();
        if (!userContext.HasRole("secret-admin"))
        {
            auditTrail.FailureReason = AccessDenied;
            return TypedResults.Forbid();
        }

        try
        {
            var policy = await policyRepository.GetByIdAsync(id);
            if (policy == null || policy.IsDeleted)
            {
                auditTrail.FailureReason = PolicyNotFound;
                return TypedResults.NotFound();
            }

            auditTrail.SetResource(id.ToString(), policy.Name);
            return TypedResults.Ok(MapToDto(policy));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting policy {Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Create a new policy (requires admin role).
    /// </summary>
    private static async Task<Results<Created<PolicyResponse>, BadRequest<string>, ForbidHttpResult, UnauthorizedHttpResult>> CreatePolicy(
        CreatePolicyRequest request,
        HttpContext context,
        IPolicyRepository policyRepository,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("CREATE", ResourceType, resourceId: null, request.Name);

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();
        if (!userContext.HasRole("secret-admin"))
        {
            auditTrail.FailureReason = AccessDenied;
            return TypedResults.Forbid();
        }

        try
        {
            var policy = new Storage.Entities.Policy
            {
                Name = request.Name,
                Description = request.Description,
                Principal = request.Principal,
                ResourcePattern = request.ResourcePattern,
                Effect = request.Effect,
                Actions = request.Actions,
                IsEnabled = request.IsEnabled,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CreatedBy = userContext.Username,
                IsDeleted = false
            };

            var errors = PolicyValidator.Validate(policy);
            if (errors.Count > 0)
            {
                auditTrail.FailureReason = string.Join("; ", errors);
                return TypedResults.BadRequest(auditTrail.FailureReason);
            }

            auditTrail.SetResource(policy.Id.ToString(), policy.Name);
            await auditTrail.SaveChangeAsync(
                StatusCodes.Status201Created,
                entry => policyRepository.AddWithAuditAsync(policy, entry),
                change: PolicySnapshot.DescribeCreate(PolicySnapshot.From(policy)));

            return TypedResults.Created($"/api/policies/{policy.Id}", MapToDto(policy));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating policy");
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status400BadRequest, "Failed to create policy");
            return TypedResults.BadRequest("Failed to create policy");
        }
    }

    /// <summary>
    /// Update an existing policy (requires admin role).
    /// </summary>
    private static async Task<Results<Ok<PolicyResponse>, NotFound, BadRequest<string>, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult>> UpdatePolicy(
        Guid id,
        UpdatePolicyRequest request,
        HttpContext context,
        IPolicyRepository policyRepository,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("UPDATE", ResourceType, id.ToString());

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();
        if (!userContext.HasRole("secret-admin"))
        {
            auditTrail.FailureReason = AccessDenied;
            return TypedResults.Forbid();
        }

        try
        {
            var policy = await policyRepository.GetByIdAsync(id);
            if (policy == null || policy.IsDeleted)
            {
                auditTrail.FailureReason = PolicyNotFound;
                return TypedResults.NotFound();
            }

            auditTrail.SetResource(id.ToString(), policy.Name);

            // Validate a copy: the stored entity is tracked, so it must not change if the update is rejected.
            var updated = new Storage.Entities.Policy
            {
                Name = request.Name ?? policy.Name,
                Description = request.Description ?? policy.Description,
                Principal = request.Principal ?? policy.Principal,
                ResourcePattern = request.ResourcePattern ?? policy.ResourcePattern,
                Effect = request.Effect ?? policy.Effect,
                Actions = request.Actions ?? policy.Actions,
                IsEnabled = request.IsEnabled ?? policy.IsEnabled
            };

            // Disabling a policy without changing it is always possible, so that an invalid
            // stored policy can be turned off before it is corrected.
            var onlyDisables = !updated.IsEnabled
                && updated.Name == policy.Name
                && updated.Description == policy.Description
                && updated.Principal == policy.Principal
                && updated.ResourcePattern == policy.ResourcePattern
                && updated.Effect == policy.Effect
                && updated.Actions == policy.Actions;

            var errors = onlyDisables ? [] : PolicyValidator.Validate(updated);
            if (errors.Count > 0)
            {
                auditTrail.FailureReason = string.Join("; ", errors);
                return TypedResults.BadRequest(auditTrail.FailureReason);
            }

            var change = PolicySnapshot.DescribeUpdate(PolicySnapshot.From(policy), PolicySnapshot.From(updated));

            policy.Name = updated.Name;
            policy.Description = updated.Description;
            policy.Principal = updated.Principal;
            policy.ResourcePattern = updated.ResourcePattern;
            policy.Effect = updated.Effect;
            policy.Actions = updated.Actions;
            policy.IsEnabled = updated.IsEnabled;
            policy.UpdatedAt = DateTime.UtcNow;

            await auditTrail.SaveChangeAsync(
                StatusCodes.Status200OK,
                entry => policyRepository.UpdateWithAuditAsync(policy, entry),
                change: change);

            return TypedResults.Ok(MapToDto(policy));
        }
        catch (DbUpdateConcurrencyException)
        {
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
            return TypedResults.Conflict(AuditTrail.ConcurrentChange);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating policy {Id}", id);
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status400BadRequest, "Failed to update policy");
            return TypedResults.BadRequest("Failed to update policy");
        }
    }

    /// <summary>
    /// Delete a policy (soft delete, requires admin role).
    /// </summary>
    private static async Task<Results<NoContent, NotFound, Conflict<string>, ForbidHttpResult, UnauthorizedHttpResult>> DeletePolicy(
        Guid id,
        HttpContext context,
        IPolicyRepository policyRepository,
        AuditTrail auditTrail,
        ILogger<Program> logger)
    {
        auditTrail.Begin("DELETE", ResourceType, id.ToString());

        var userContext = context.GetUserContext();
        if (userContext == null)
            return TypedResults.Unauthorized();
        if (!userContext.HasRole("secret-admin"))
        {
            auditTrail.FailureReason = AccessDenied;
            return TypedResults.Forbid();
        }

        try
        {
            var policy = await policyRepository.GetByIdAsync(id);
            if (policy == null || policy.IsDeleted)
            {
                auditTrail.FailureReason = PolicyNotFound;
                return TypedResults.NotFound();
            }

            auditTrail.SetResource(id.ToString(), policy.Name);

            // Soft delete
            policy.IsDeleted = true;
            policy.UpdatedAt = DateTime.UtcNow;

            await auditTrail.SaveChangeAsync(
                StatusCodes.Status204NoContent,
                entry => policyRepository.UpdateWithAuditAsync(policy, entry),
                change: PolicySnapshot.DescribeDelete(PolicySnapshot.From(policy)));

            return TypedResults.NoContent();
        }
        catch (DbUpdateConcurrencyException)
        {
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
            return TypedResults.Conflict(AuditTrail.ConcurrentChange);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting policy {Id}", id);
            await auditTrail.RecordFailedChangeAsync(StatusCodes.Status500InternalServerError, "Failed to delete policy");
            throw;
        }
    }

    private static PolicyResponse MapToDto(Storage.Entities.Policy policy)
    {
        return new PolicyResponse
        {
            Id = policy.Id,
            Name = policy.Name,
            Description = policy.Description,
            Principal = policy.Principal,
            ResourcePattern = policy.ResourcePattern,
            Effect = policy.Effect,
            Actions = policy.Actions,
            IsEnabled = policy.IsEnabled,
            CreatedAt = policy.CreatedAt,
            UpdatedAt = policy.UpdatedAt,
            CreatedBy = policy.CreatedBy,
            IsDeleted = policy.IsDeleted
        };
    }
}
