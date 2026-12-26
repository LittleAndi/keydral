using Microsoft.EntityFrameworkCore;
using Keydral.Storage.Entities;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Repository implementation for AuditLog entity with specialized queries for audit trails.
/// </summary>
public class AuditLogRepository : Repository<AuditLog>, IAuditLogRepository
{
    // Without an explicit escape character Npgsql emits ESCAPE '', which disables backslash escaping.
    private const string LikeEscape = @"\";

    private const int InsertTimeoutSeconds = 5;

    /// <summary>
    /// Constructor.
    /// </summary>
    public AuditLogRepository(ApplicationDbContext context) : base(context)
    {
    }

    /// <summary>
    /// Get audit logs for a specific resource within a date range.
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetAuditLogsByResourceAsync(string resourceId, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default)
    {
        var query = Context.AuditLogs
            .Where(a => a.ResourceId == resourceId);

        if (from.HasValue)
            query = query.Where(a => a.Timestamp >= from);

        if (to.HasValue)
            query = query.Where(a => a.Timestamp <= to);

        return await query
            .OrderByDescending(a => a.Timestamp)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get audit logs by actor (user who performed the action).
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetAuditLogsByActorAsync(string actor, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default)
    {
        var query = Context.AuditLogs
            .Where(a => a.Actor == actor);

        if (from.HasValue)
            query = query.Where(a => a.Timestamp >= from);

        if (to.HasValue)
            query = query.Where(a => a.Timestamp <= to);

        return await query
            .OrderByDescending(a => a.Timestamp)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get audit logs by action type (READ, WRITE, DELETE, etc.).
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetAuditLogsByActionAsync(string action, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default)
    {
        var query = Context.AuditLogs
            .Where(a => a.Action == action);

        if (from.HasValue)
            query = query.Where(a => a.Timestamp >= from);

        if (to.HasValue)
            query = query.Where(a => a.Timestamp <= to);

        return await query
            .OrderByDescending(a => a.Timestamp)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get failed access attempts (security audit).
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetFailedAccessAttemptsAsync(DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default)
    {
        var query = Context.AuditLogs
            .Where(a => a.Result == "FAILED");

        if (from.HasValue)
            query = query.Where(a => a.Timestamp >= from);

        if (to.HasValue)
            query = query.Where(a => a.Timestamp <= to);

        return await query
            .OrderByDescending(a => a.Timestamp)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get audit logs for a specific secret.
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetAuditLogsBySecretAsync(Guid secretId, CancellationToken cancellationToken = default)
    {
        return await Context.AuditLogs
            .Where(a => a.SecretId == secretId)
            .OrderByDescending(a => a.Timestamp)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get paginated audit logs.
    /// </summary>
    public async Task<(IEnumerable<AuditLog> logs, int totalCount)> GetAuditLogsPaginatedAsync(int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        var query = Context.AuditLogs.AsQueryable();
        var totalCount = await query.CountAsync(cancellationToken);

        var logs = await query
            .OrderByDescending(a => a.Timestamp)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (logs, totalCount);
    }

    /// <summary>
    /// Get recent audit logs (last N entries).
    /// </summary>
    public async Task<IEnumerable<AuditLog>> GetRecentAuditLogsAsync(int count = 100, CancellationToken cancellationToken = default)
    {
        return await Context.AuditLogs
            .OrderByDescending(a => a.Timestamp)
            .Take(count)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get filtered and paginated audit logs.
    /// </summary>
    public async Task<(IEnumerable<AuditLog> logs, int totalCount)> GetAuditLogsFilteredAsync(
        string? query,
        string? actor,
        string? action,
        string? resourceType,
        string? resourceId,
        string? result,
        DateTime? fromDate,
        DateTime? toDate,
        int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        var auditLogQuery = BuildFilteredQuery(query, actor, action, resourceType, resourceId, result, fromDate, toDate);

        var totalCount = await auditLogQuery.CountAsync(cancellationToken);
        var logs = await auditLogQuery
            .OrderByDescending(a => a.Timestamp)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (logs, totalCount);
    }

    internal IQueryable<AuditLog> BuildFilteredQuery(
        string? query,
        string? actor,
        string? action,
        string? resourceType,
        string? resourceId,
        string? result,
        DateTime? fromDate,
        DateTime? toDate)
    {
        var auditLogQuery = Context.AuditLogs
            .AsNoTracking()
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var term in terms)
            {
                var searchPattern = BuildContainsPattern(term);
                auditLogQuery = auditLogQuery.Where(log =>
                    EF.Functions.ILike(log.Actor, searchPattern, LikeEscape)
                    || EF.Functions.ILike(log.Action, searchPattern, LikeEscape)
                    || EF.Functions.ILike(log.ResourceType, searchPattern, LikeEscape)
                    || EF.Functions.ILike(log.ResourceId, searchPattern, LikeEscape)
                    || EF.Functions.ILike(log.ResourceName, searchPattern, LikeEscape)
                    || (log.ErrorMessage != null && EF.Functions.ILike(log.ErrorMessage, searchPattern, LikeEscape))
                    || (log.Metadata != null && EF.Functions.ILike(log.Metadata, searchPattern, LikeEscape)));
            }
        }

        if (!string.IsNullOrWhiteSpace(actor))
            auditLogQuery = auditLogQuery.Where(log => EF.Functions.ILike(log.Actor, BuildContainsPattern(actor), LikeEscape));
        if (!string.IsNullOrWhiteSpace(action))
            auditLogQuery = auditLogQuery.Where(log => log.Action == action);
        if (!string.IsNullOrWhiteSpace(resourceType))
            auditLogQuery = auditLogQuery.Where(log => log.ResourceType == resourceType);
        if (!string.IsNullOrWhiteSpace(resourceId))
            auditLogQuery = auditLogQuery.Where(log => log.ResourceId == resourceId);
        if (!string.IsNullOrWhiteSpace(result))
            auditLogQuery = auditLogQuery.Where(log => log.Result == result);
        if (fromDate.HasValue)
            auditLogQuery = auditLogQuery.Where(log => log.Timestamp >= fromDate.Value);
        if (toDate.HasValue)
            auditLogQuery = auditLogQuery.Where(log => log.Timestamp <= toDate.Value);

        return auditLogQuery;
    }

    /// <summary>
    /// Add an audit log entry. Requests wait for this, so it gives up sooner than other commands.
    /// </summary>
    public override async Task<AuditLog> AddAsync(AuditLog entity, CancellationToken cancellationToken = default)
    {
        var defaultTimeout = Context.Database.GetCommandTimeout();
        Context.Database.SetCommandTimeout(InsertTimeoutSeconds);
        try
        {
            return await base.AddAsync(entity, cancellationToken);
        }
        finally
        {
            Context.Database.SetCommandTimeout(defaultTimeout);
        }
    }

    /// <summary>
    /// Add an audit log entry.
    /// </summary>
    public async Task<AuditLog> AddAuditLogAsync(AuditLog log, CancellationToken cancellationToken = default)
    {
        return await AddAsync(log, cancellationToken);
    }

    private static string BuildContainsPattern(string value)
    {
        return $"%{EscapeLikeFragment(value.Trim())}%";
    }

    private static string EscapeLikeFragment(string value)
    {
        return value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }
}
