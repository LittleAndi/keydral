using System.Collections.Concurrent;
using Keydral.API.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Keydral.API.Tests;

/// <summary>
/// Tests for the periodic log summary of requests rejected by the per-IP limit.
/// </summary>
public class PerIpRejectionSummaryTests
{
    private const string Address = "192.0.2.1";

    [Fact]
    public async Task RejectedRequests_AreSummarizedAtShutdown_WithoutTokens()
    {
        const string token = "not-a-valid-token";
        var logger = new RecordingLogger();
        var factory = new PerIpTestFactory(
            perIpLimit: 2,
            configureServices: services => services.AddSingleton<ILogger<PerIpRejectionSummary>>(logger));

        using (var client = factory.CreateClientFrom(Address, token))
            await PerIpRateLimitingTests.SendAsync(client, "/api/secrets", 7);

        Assert.Empty(logger.Entries);
        await factory.DisposeAsync();

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(5L, entry.Values["RejectedCount"]);
        Assert.Contains($"{Address} (5)", entry.Message);
        Assert.DoesNotContain(token, entry.Message);
    }

    [Fact]
    public async Task Summary_UsesTheSameKeyAsTheLimiter()
    {
        var logger = new RecordingLogger();
        var factory = new PerIpTestFactory(
            perIpLimit: 1,
            configureServices: services => services.AddSingleton<ILogger<PerIpRejectionSummary>>(logger));

        foreach (var address in new[] { "2001:db8::1", "2001:db8::2", "2001:db8::3" })
        {
            using var client = factory.CreateClientFrom(address, "not-a-valid-token");
            await PerIpRateLimitingTests.SendAsync(client, "/api/secrets", 1);
        }

        await factory.DisposeAsync();

        Assert.Equal("2001:db8::/64 (2)", Assert.Single(logger.Entries).Values["Addresses"]);
    }

    [Fact]
    public async Task Summary_IsLoggedPeriodically()
    {
        var logger = new RecordingLogger();
        using var summary = new PerIpRejectionSummary(logger) { Interval = TimeSpan.FromMilliseconds(20) };
        summary.Record(Address);
        summary.Record(Address);

        await summary.StartAsync(CancellationToken.None);
        var logged = SpinWait.SpinUntil(() => !logger.Entries.IsEmpty, TimeSpan.FromSeconds(10));
        await summary.StopAsync(CancellationToken.None);

        Assert.True(logged, "The summary must be logged while the service is running");
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(2L, entry.Values["RejectedCount"]);
    }

    [Fact]
    public async Task StopAsync_ReturnsAfterTheSummaryIsWritten_WhenCalledTwice()
    {
        using var writing = new ManualResetEventSlim();
        using var finishWriting = new ManualResetEventSlim();
        var logger = new RecordingLogger
        {
            BeforeWrite = () =>
            {
                writing.Set();
                finishWriting.Wait();
            }
        };
        using var summary = new PerIpRejectionSummary(logger);
        summary.Record(Address);

        var first = Task.Run(() => summary.StopAsync(CancellationToken.None));
        writing.Wait();
        var second = Task.Run(() => summary.StopAsync(CancellationToken.None));

        // The first call can't finish writing yet, so the second must not return, however long it gets.
        var returnedEarly = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(200))) == second;
        finishWriting.Set();
        await Task.WhenAll(first, second);

        Assert.False(returnedEarly, "StopAsync returned before the summary was written");
        Assert.Equal(1L, Assert.Single(logger.Entries).Values["RejectedCount"]);
    }

    [Fact]
    public void Summary_IsBounded_ForManyAddresses()
    {
        var logger = new RecordingLogger();
        using var summary = new PerIpRejectionSummary(logger);

        for (var i = 0; i < 10_000; i++)
            summary.Record($"2001:db8::{i:x}");
        for (var i = 0; i < 50; i++)
            summary.Record("2001:db8::1");

        Assert.Equal(PerIpRejectionSummary.MaxTrackedAddresses, summary.TrackedAddressCount);

        summary.Flush();
        summary.Flush(); // nothing new to report

        var entry = Assert.Single(logger.Entries);
        var addresses = ((string)entry.Values["Addresses"]!).Split(", ");
        Assert.Equal(10_050L, entry.Values["RejectedCount"]);
        Assert.Equal(PerIpRejectionSummary.MaxLoggedAddresses, addresses.Length);
        Assert.Equal("2001:db8::1 (51)", addresses[0]);
        Assert.Equal(10_050L - 51 - 9, entry.Values["OtherCount"]);
        Assert.Equal(0, summary.TrackedAddressCount);
    }

    private sealed record LogEntry(string Message, IReadOnlyDictionary<string, object?> Values);

    private sealed class RecordingLogger : ILogger<PerIpRejectionSummary>
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        /// <summary>Runs before an entry is added, to simulate a slow log.</summary>
        public Action? BeforeWrite { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            BeforeWrite?.Invoke();
            var values = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
            Entries.Enqueue(new LogEntry(formatter(state, exception), values));
        }
    }
}
