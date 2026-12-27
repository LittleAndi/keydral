using Keydral.API.Models;
using Keydral.Storage.Entities;

namespace Keydral.API.Search;

/// <summary>
/// Shared search/filter helpers used by dedicated and DSL search endpoints.
/// </summary>
public static class SearchFilterService
{
    public const int MaxPageSize = 200;

    /// <summary>
    /// Clamp paging input to values that are safe to send to the database.
    /// The page number is capped so the row offset cannot overflow.
    /// </summary>
    public static (int PageNumber, int PageSize) NormalizePaging(int pageNumber, int pageSize)
    {
        return (Math.Clamp(pageNumber, 1, int.MaxValue / MaxPageSize), Math.Clamp(pageSize, 1, MaxPageSize));
    }

    public static PaginatedResponse<T> Paginate<T>(IEnumerable<T> items, int pageNumber, int pageSize)
    {
        var (safePageNumber, safePageSize) = NormalizePaging(pageNumber, pageSize);
        var materialized = items.ToList();

        return new PaginatedResponse<T>
        {
            Items = materialized
                .Skip((safePageNumber - 1) * safePageSize)
                .Take(safePageSize)
                .ToList(),
            PageNumber = safePageNumber,
            PageSize = safePageSize,
            TotalCount = materialized.Count
        };
    }

    public static SecretListItemResponse ToSecretListItem(Secret secret)
    {
        return new SecretListItemResponse
        {
            Id = secret.Id,
            Name = secret.Name,
            Description = secret.Description,
            Version = secret.CurrentVersion,
            UpdatedAt = secret.UpdatedAt,
            CreatedBy = secret.CreatedBy,
            Tags = secret.Tags
        };
    }

    public static AuditLogResponse ToAuditLogResponse(AuditLog auditLog)
    {
        return new AuditLogResponse
        {
            Id = auditLog.Id,
            Action = auditLog.Action,
            Actor = auditLog.Actor,
            UserId = auditLog.UserId,
            ResourceType = auditLog.ResourceType,
            ResourceId = auditLog.ResourceId,
            ResourceName = auditLog.ResourceName,
            SecretId = auditLog.SecretId,
            Result = auditLog.Result,
            StatusCode = auditLog.StatusCode,
            ErrorMessage = auditLog.ErrorMessage,
            SourceIp = auditLog.SourceIp,
            UserAgent = auditLog.UserAgent,
            Timestamp = auditLog.Timestamp,
            RequestId = auditLog.RequestId,
            Metadata = auditLog.Metadata
        };
    }
}
