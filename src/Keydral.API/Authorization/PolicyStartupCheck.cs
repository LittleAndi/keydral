using System.Globalization;
using Keydral.Core.Authorization;
using Keydral.Storage.Repositories;

namespace Keydral.API.Authorization;

/// <summary>
/// Logs the enabled policies that do not meet the current validation rules, once at startup.
/// Runs in the background, so it neither delays startup nor stops the API if the database is unavailable.
/// </summary>
public sealed class PolicyStartupCheck : BackgroundService
{
    internal const int MaxListedPolicies = 50;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PolicyStartupCheck> _logger;

    public PolicyStartupCheck(IServiceScopeFactory scopeFactory, ILogger<PolicyStartupCheck> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var policyRepository = scope.ServiceProvider.GetRequiredService<IPolicyRepository>();
            var policies = await policyRepository.GetActivePoliciesAsync(stoppingToken);

            var invalid = policies
                .Select(policy => (policy.Id, policy.Name, Errors: PolicyValidator.Validate(policy)))
                .Where(policy => policy.Errors.Count > 0)
                .ToList();

            if (invalid.Count == 0)
                return;

            _logger.LogWarning(
                "Invalid enabled policies: {InvalidCount}. An invalid Allow may grant nothing, and any other invalid policy may deny more than intended. Correct, disable or delete them",
                invalid.Count);

            foreach (var (id, name, errors) in invalid.Take(MaxListedPolicies))
            {
                _logger.LogWarning(
                    "Invalid policy {PolicyId} ({PolicyName}): {Reason}",
                    id,
                    ToSingleLine(name),
                    string.Join("; ", errors));
            }

            if (invalid.Count > MaxListedPolicies)
                _logger.LogWarning("Invalid policies not listed: {UnlistedCount}", invalid.Count - MaxListedPolicies);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The API is stopping.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check the stored policies for invalid entries");
        }
    }

    /// <summary>
    /// Stored names can contain line breaks, which must not look like separate log entries.
    /// </summary>
    private static string ToSingleLine(string? name) =>
        string.Concat((name ?? string.Empty).Select(c => char.GetUnicodeCategory(c)
            is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c));
}
