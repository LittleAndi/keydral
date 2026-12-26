using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Keydral.API.Middleware;
using Keydral.API.Models;
using Keydral.API.RateLimiting;
using Keydral.API.Search;
using Keydral.Core.Authentication;
using Keydral.Core.Authorization;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Endpoints;

/// <summary>
/// Extension methods for mapping cross-resource search endpoints.
/// </summary>
public static class SearchEndpoints
{
    public static void MapSearchEndpoints(this WebApplication app)
    {
        app.MapGet("/api/search", Search)
            .WithName("Search")
            .WithDescription("Search secrets and audit logs using the query DSL")
            .WithTags("search")
            .WithMetadata(new EndpointRateLimitPolicy(RateLimitingExtensions.GetAuditLogsPolicy));
    }

    private static async Task<Results<Ok<SearchResultsResponse>, BadRequest<string>, ForbidHttpResult, UnauthorizedHttpResult>> Search(
        HttpContext context,
        ISecretRepository secretRepository,
        IAuditLogRepository auditLogRepository,
        IRbacPolicyEngine policyEngine,
        [FromQuery(Name = "q")] string query = "",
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
            var (safePageNumber, safePageSize) = SearchFilterService.NormalizePaging(pageNumber, pageSize);
            var search = SearchQueryParser.Parse(query, safePageNumber, safePageSize);
            var isAdmin = userContext.HasRole("secret-admin");

            // Filtering on audit fields is a request for audit data, so deny it outright.
            if (search.HasAuditFilters && !isAdmin)
            {
                return TypedResults.Forbid();
            }

            var response = new SearchResultsResponse
            {
                Secrets = SearchFilterService.Paginate(Enumerable.Empty<SecretListItemResponse>(), safePageNumber, safePageSize),
                AuditLogs = SearchFilterService.Paginate(Enumerable.Empty<AuditLogResponse>(), safePageNumber, safePageSize)
            };

            if (search.IncludeSecrets)
            {
                var secretRequest = search.Secrets;
                var candidates = await secretRepository.GetSecretsFilteredAsync(
                    secretRequest.Query,
                    secretRequest.NamePattern,
                    secretRequest.Description,
                    secretRequest.Tags,
                    secretRequest.CreatedAfter,
                    secretRequest.CreatedBefore,
                    secretRequest.UpdatedAfter,
                    secretRequest.UpdatedBefore,
                    secretRequest.CreatedBy);
                var allowedSecrets = await FilterReadableSecretsAsync(candidates, userContext, policyEngine);
                response.Secrets = SearchFilterService.Paginate(
                    allowedSecrets.Select(SearchFilterService.ToSecretListItem), safePageNumber, safePageSize);
            }

            if (search.IncludeAuditLogs && isAdmin)
            {
                var auditRequest = search.AuditLogs;
                var (auditLogs, totalCount) = await auditLogRepository.GetAuditLogsFilteredAsync(
                    auditRequest.Query,
                    auditRequest.Actor,
                    auditRequest.Action,
                    auditRequest.ResourceType,
                    auditRequest.ResourceId,
                    auditRequest.Result,
                    auditRequest.FromDate,
                    auditRequest.ToDate,
                    safePageNumber,
                    safePageSize);
                response.AuditLogs = new PaginatedResponse<AuditLogResponse>
                {
                    Items = auditLogs.Select(SearchFilterService.ToAuditLogResponse).ToList(),
                    PageNumber = safePageNumber,
                    PageSize = safePageSize,
                    TotalCount = totalCount
                };
            }

            return TypedResults.Ok(response);
        }
        catch (BadHttpRequestException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error executing DSL search");
            throw;
        }
    }

    internal static async Task<List<Secret>> FilterReadableSecretsAsync(
        IEnumerable<Secret> secrets,
        UserContext userContext,
        IRbacPolicyEngine policyEngine)
    {
        // Policy checks must run sequentially: the policy engine queries the scoped
        // DbContext, which does not support concurrent operations.
        var allowedSecrets = new List<Secret>();
        foreach (var secret in secrets)
        {
            if (await policyEngine.CanPerformAsync(userContext, $"/secrets/{secret.Name}", "secrets:read"))
            {
                allowedSecrets.Add(secret);
            }
        }

        return allowedSecrets;
    }
}
