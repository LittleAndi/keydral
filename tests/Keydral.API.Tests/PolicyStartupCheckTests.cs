using System.Net;
using Moq;
using Keydral.API.Authorization;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Keydral.API.Tests;

/// <summary>
/// Tests for the startup log entries about stored policies that are not valid.
/// </summary>
public class PolicyStartupCheckTests
{
    private sealed class RecordingLogger : ILogger<PolicyStartupCheck>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static Policy NewPolicy(string name, string effect = "Deny", string principal = "*") => new()
    {
        Name = name,
        Principal = principal,
        ResourcePattern = "/secrets/**",
        Effect = effect,
        Actions = "secrets:read"
    };

    private static async Task<List<(LogLevel Level, string Message)>> RunAsync(Func<Task<IEnumerable<Policy>>> getPolicies)
    {
        var repository = new Mock<IPolicyRepository>();
        repository.Setup(policies => policies.GetActivePoliciesAsync(It.IsAny<CancellationToken>())).Returns(getPolicies);
        await using var services = new ServiceCollection().AddScoped(_ => repository.Object).BuildServiceProvider();
        var logger = new RecordingLogger();
        using var check = new PolicyStartupCheck(services.GetRequiredService<IServiceScopeFactory>(), logger);

        await check.StartAsync(CancellationToken.None);
        await check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        return logger.Entries;
    }

    [Fact]
    public async Task InvalidPolicies_AreListedWithIdNameAndReason()
    {
        var valid = NewPolicy("valid");
        var effect = NewPolicy("lower\r\ncase", effect: "deny");
        var principal = NewPolicy("other-prefix", principal: "team:a");

        var entries = await RunAsync(() => Task.FromResult<IEnumerable<Policy>>([valid, effect, principal]));

        Assert.Equal(3, entries.Count);
        Assert.All(entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
        Assert.StartsWith("Invalid enabled policies: 2.", entries[0].Message);
        Assert.StartsWith($"Invalid policy {effect.Id} (lower  case): Policy name must not contain control characters; Effect must be", entries[1].Message);
        Assert.StartsWith($"Invalid policy {principal.Id} (other-prefix): Principal has an unknown prefix", entries[2].Message);
    }

    [Fact]
    public async Task ValidPolicies_AreNotLogged()
    {
        var entries = await RunAsync(() => Task.FromResult<IEnumerable<Policy>>([NewPolicy("valid")]));

        Assert.Empty(entries);
    }

    [Fact]
    public async Task List_IsBounded()
    {
        var policies = Enumerable.Range(0, PolicyStartupCheck.MaxListedPolicies + 7)
            .Select(number => NewPolicy($"policy-{number}", effect: "deny"));

        var entries = await RunAsync(() => Task.FromResult(policies));

        Assert.Equal(PolicyStartupCheck.MaxListedPolicies + 2, entries.Count);
        Assert.Equal("Invalid policies not listed: 7", entries[^1].Message);
    }

    [Fact]
    public async Task UnavailableDatabase_IsLoggedAndDoesNotFail()
    {
        var entries = await RunAsync(() => throw new InvalidOperationException("no database"));

        Assert.StartsWith("Could not check the stored policies", Assert.Single(entries).Message);
    }

    [Fact]
    public async Task Startup_DoesNotWaitForTheCheck()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new KeydralApiFactory();
        factory.MockPolicyRepository
            .Setup(repository => repository.GetActivePoliciesAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            });

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/alive");

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
