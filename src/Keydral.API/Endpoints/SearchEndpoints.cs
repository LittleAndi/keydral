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
    private const string ReadAction = "secrets:read";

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
                response.Secrets = await SearchReadableSecretsAsync(search.Secrets, userContext, secretRepository, policyEngine);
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

    /// <summary>
    /// Search the secrets that the user may read. The paging of the request must already be normalized.
    /// </summary>
    internal static Task<PaginatedResponse<SecretListItemResponse>> SearchReadableSecretsAsync(
        SecretSearchRequest request,
        UserContext userContext,
        ISecretRepository secretRepository,
        IRbacPolicyEngine policyEngine)
    {
        return GetReadablePageAsync(
            userContext,
            policyEngine,
            request.PageNumber,
            request.PageSize,
            readable => secretRepository.SearchReadableSecretsAsync(
                readable,
                request.Query,
                request.NamePattern,
                request.Description,
                request.Tags,
                request.CreatedAfter,
                request.CreatedBefore,
                request.UpdatedAfter,
                request.UpdatedBefore,
                request.CreatedBy,
                request.PageNumber,
                request.PageSize));
    }

    /// <summary>
    /// Get a page of the secrets that the user may read. The query receives the filter for them and does the
    /// counting and paging in the database.
    /// </summary>
    internal static async Task<PaginatedResponse<SecretListItemResponse>> GetReadablePageAsync(
        UserContext userContext,
        IRbacPolicyEngine policyEngine,
        int pageNumber,
        int pageSize,
        Func<ResourceFilter, Task<(IEnumerable<Secret> Items, int TotalCount)>> query)
    {
        var readable = await policyEngine.GetFilterAsync(userContext, ReadAction);
        var (secrets, totalCount) = await query(readable);
        var items = secrets.Select(SearchFilterService.ToSecretListItem).ToList();

        // The policy engine has the final say. If the database selected something else, the count is wrong too,
        // so nothing may be returned.
        foreach (var item in items)
        {
            if (!await policyEngine.CanPerformAsync(userContext, $"/secrets/{item.Name}", ReadAction))
                throw new InvalidOperationException($"The database and the policy engine disagree about access to secret {item.Id}");
        }

        return new PaginatedResponse<SecretListItemResponse>
        {
            Items = items,
            PageNumber = pageNumber,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }
}
