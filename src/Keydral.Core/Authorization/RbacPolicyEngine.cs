using System.Text.RegularExpressions;
using Keydral.Core.Authentication;
using Keydral.Storage.Repositories;

namespace Keydral.Core.Authorization;

/// <summary>
/// RBAC policy decision result.
/// </summary>
public class PolicyDecision
{
    /// <summary>
    /// Whether the action is allowed.
    /// </summary>
    public bool IsAllowed { get; set; }

    /// <summary>
    /// Reason for the decision (for debugging/logging).
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Create an allow decision.
    /// </summary>
    public static PolicyDecision Allow(string reason = "Allowed by policy") =>
        new() { IsAllowed = true, Reason = reason };

    /// <summary>
    /// Create a deny decision.
    /// </summary>
    public static PolicyDecision Deny(string reason = "No policy allows this action") =>
        new() { IsAllowed = false, Reason = reason };
}

/// <summary>
/// Service for evaluating RBAC policies.
/// </summary>
public interface IRbacPolicyEngine
{
    /// <summary>
    /// Evaluate if a user can perform an action on a resource.
    /// </summary>
    /// <param name="user">Authenticated user, with the roles and groups that policies can refer to</param>
    /// <param name="resourcePath">Resource path (e.g., /secrets/db-password)</param>
    /// <param name="action">Action to perform (e.g., secrets:read)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Policy decision with allow/deny and reason</returns>
    Task<PolicyDecision> EvaluateAsync(
        UserContext user,
        string resourcePath,
        string action,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if a user can perform an action on a resource.
    /// </summary>
    Task<bool> CanPerformAsync(
        UserContext user,
        string resourcePath,
        string action,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the resources that a user can perform an action on, for use in a query. It selects exactly the
    /// resources for which <see cref="CanPerformAsync"/> returns true.
    /// </summary>
    Task<ResourceFilter> GetFilterAsync(
        UserContext user,
        string action,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The only implementation of RBAC policy evaluation.
/// Any matching Deny wins over every Allow, and access is denied when nothing allows it.
/// Policies are loaded once per instance (one request), so checking many secrets takes one query
/// and uses the same policies for all of them.
/// </summary>
public class RbacPolicyEngine : IRbacPolicyEngine
{
    private readonly IPolicyRepository _policyRepository;
    private readonly ResourceMatcher _resources;
    private List<PolicyRule>? _rules;

    public RbacPolicyEngine(IPolicyRepository policyRepository)
        : this(policyRepository, ResourcePattern.Compile)
    {
    }

    internal RbacPolicyEngine(IPolicyRepository policyRepository, Func<string, Regex> compilePattern)
    {
        _policyRepository = policyRepository ?? throw new ArgumentNullException(nameof(policyRepository));
        _resources = new ResourceMatcher(compilePattern);
    }

    /// <summary>
    /// Evaluate if a user can perform an action on a resource.
    /// </summary>
    public async Task<PolicyDecision> EvaluateAsync(
        UserContext user,
        string resourcePath,
        string action,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user?.Id))
            return PolicyDecision.Deny("Missing user ID");

        if (string.IsNullOrWhiteSpace(resourcePath))
            return PolicyDecision.Deny("Missing resource path");

        if (string.IsNullOrWhiteSpace(action))
            return PolicyDecision.Deny("Missing action");

        PolicyRule? allow = null;
        foreach (var rule in (await GetRulesAsync(cancellationToken)).Where(rule => rule.AppliesTo(user, resourcePath, action, _resources)))
        {
            if (!rule.IsAllow)
                return PolicyDecision.Deny($"Denied by policy: {rule.Id}");

            allow ??= rule;
        }

        return allow == null
            ? PolicyDecision.Deny("No policy allows this action")
            : PolicyDecision.Allow($"Allowed by policy: {allow.Id}");
    }

    /// <summary>
    /// Check if a user can perform an action on a resource.
    /// </summary>
    public async Task<bool> CanPerformAsync(
        UserContext user,
        string resourcePath,
        string action,
        CancellationToken cancellationToken = default)
    {
        var decision = await EvaluateAsync(user, resourcePath, action, cancellationToken);
        return decision.IsAllowed;
    }

    /// <summary>
    /// Get the resources that a user can perform an action on, for use in a query.
    /// </summary>
    public async Task<ResourceFilter> GetFilterAsync(
        UserContext user,
        string action,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user?.Id) || string.IsNullOrWhiteSpace(action))
            return ResourceFilter.Nothing;

        var rules = (await GetRulesAsync(cancellationToken)).Where(rule => rule.AppliesTo(user, action)).ToList();
        return new ResourceFilter(
            GetPatterns(rules.Where(rule => rule.IsAllow)),
            GetPatterns(rules.Where(rule => !rule.IsAllow)));
    }

    private List<SqlResourcePattern> GetPatterns(IEnumerable<PolicyRule> rules) =>
        rules.Select(rule => rule.GetSqlPattern(_resources)).OfType<SqlResourcePattern>().Distinct().ToList();

    private async Task<List<PolicyRule>> GetRulesAsync(CancellationToken cancellationToken) =>
        _rules ??= (await _policyRepository.GetActivePoliciesAsync(cancellationToken))
            .Select(policy => new PolicyRule(policy))
            .ToList();
}
