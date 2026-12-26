using Microsoft.EntityFrameworkCore;
using Keydral.Storage.Entities;

namespace Keydral.Storage.Repositories;

/// <summary>
/// Repository implementation for Policy entity with specialized queries for RBAC evaluation.
/// </summary>
public class PolicyRepository : AuditedRepository<Policy>, IPolicyRepository
{
    /// <summary>
    /// Constructor.
    /// </summary>
    public PolicyRepository(ApplicationDbContext context) : base(context)
    {
    }

    /// <summary>
    /// Get a policy by name.
    /// </summary>
    public async Task<Policy?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        return await Context.Policies
            .Where(p => p.Name == name && !p.IsDeleted)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Get all active (enabled and not deleted) policies.
    /// </summary>
    public async Task<IEnumerable<Policy>> GetActivePoliciesAsync(CancellationToken cancellationToken = default)
    {
        return await Context.Policies
            .Where(p => p.IsEnabled && !p.IsDeleted)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get policies that apply to a specific principal (user/group/role).
    /// </summary>
    public async Task<IEnumerable<Policy>> GetPoliciesByPrincipalAsync(string principal, CancellationToken cancellationToken = default)
    {
        return await Context.Policies
            .Where(p => p.Principal == principal && p.IsEnabled && !p.IsDeleted)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get policies that apply to a specific resource pattern.
    /// </summary>
    public async Task<IEnumerable<Policy>> GetPoliciesByResourcePatternAsync(string resourcePattern, CancellationToken cancellationToken = default)
    {
        return await Context.Policies
            .Where(p => p.ResourcePattern == resourcePattern && p.IsEnabled && !p.IsDeleted)
            .OrderBy(p => p.Principal)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get policies by effect (Allow or Deny).
    /// </summary>
    public async Task<IEnumerable<Policy>> GetPoliciesByEffectAsync(string effect, CancellationToken cancellationToken = default)
    {
        return await Context.Policies
            .Where(p => p.Effect == effect && p.IsEnabled && !p.IsDeleted)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);
    }
}
