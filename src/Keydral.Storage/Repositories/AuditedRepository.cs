using Keydral.Storage.Entities;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Base class for repositories that save a change and its audit entry in one transaction.
/// </summary>
/// <typeparam name="T">Entity type</typeparam>
public abstract class AuditedRepository<T> : Repository<T>, IAuditedRepository<T> where T : class
{
    /// <summary>
    /// Constructor.
    /// </summary>
    protected AuditedRepository(ApplicationDbContext context) : base(context)
    {
    }

    /// <summary>
    /// Add a new entity together with the audit entry that describes it.
    /// </summary>
    public virtual async Task<T> AddWithAuditAsync(T entity, AuditLog auditLog, CancellationToken cancellationToken = default)
    {
        // One SaveChangesAsync call is one transaction.
        Context.Set<T>().Add(entity);
        Context.AuditLogs.Add(auditLog);
        await Context.SaveChangesAsync(cancellationToken);
        return entity;
    }

    /// <summary>
    /// Update an entity together with the audit entry that describes the change.
    /// </summary>
    public virtual async Task<T> UpdateWithAuditAsync(T entity, AuditLog auditLog, CancellationToken cancellationToken = default)
    {
        // One SaveChangesAsync call is one transaction.
        MarkUpdated(entity);
        Context.AuditLogs.Add(auditLog);
        await Context.SaveChangesAsync(cancellationToken);
        return entity;
    }
}
