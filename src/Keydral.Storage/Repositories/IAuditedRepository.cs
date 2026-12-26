using Keydral.Storage.Entities;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Repository for entities whose changes must be recorded in the audit log.
/// The change and its audit entry are saved together: either both are stored or neither is.
/// </summary>
/// <typeparam name="T">Entity type</typeparam>
public interface IAuditedRepository<T> : IRepository<T> where T : class
{
    /// <summary>
    /// Add a new entity together with the audit entry that describes it.
    /// </summary>
    Task<T> AddWithAuditAsync(T entity, AuditLog auditLog, CancellationToken cancellationToken = default);

    /// <summary>
    /// Update an entity together with the audit entry that describes the change.
    /// </summary>
    /// <exception cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException">
    /// The entity has been changed since it was loaded. Nothing was saved.
    /// </exception>
    Task<T> UpdateWithAuditAsync(T entity, AuditLog auditLog, CancellationToken cancellationToken = default);
}
