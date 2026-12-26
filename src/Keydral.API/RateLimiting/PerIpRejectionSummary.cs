namespace Keydral.API.RateLimiting;

/// <summary>
/// Counts requests rejected by the per-IP limit and writes at most one log entry per
/// <see cref="Interval"/>, plus a final one at shutdown. These requests have no audit entry.
/// Memory and log size are bounded: only the first <see cref="MaxTrackedAddresses"/> addresses
/// in an interval are counted individually, and only the <see cref="MaxLoggedAddresses"/>
/// busiest of those are logged. The total always includes every rejected request.
/// </summary>
public sealed class PerIpRejectionSummary : BackgroundService
{
    internal const int MaxTrackedAddresses = 100;
    internal const int MaxLoggedAddresses = 10;

    private readonly ILogger<PerIpRejectionSummary> _logger;
    private readonly Lock _lock = new();
    private readonly Lock _flushLock = new();
    private Dictionary<string, long> _countByAddress = new();
    private long _total;

    public PerIpRejectionSummary(ILogger<PerIpRejectionSummary> logger)
    {
        _logger = logger;
    }

    internal TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);

    internal int TrackedAddressCount
    {
        get
        {
            lock (_lock)
            {
                return _countByAddress.Count;
            }
        }
    }

    public void Record(string address)
    {
        lock (_lock)
        {
            _total++;

            if (_countByAddress.TryGetValue(address, out var count))
                _countByAddress[address] = count + 1;
            else if (_countByAddress.Count < MaxTrackedAddresses)
                _countByAddress.Add(address, 1);
        }
    }

    /// <summary>
    /// Logs and resets the current counts. Logs nothing when no request was rejected.
    /// Calls run one at a time: a call that finds nothing to log returns only after the entry
    /// of an earlier call is written. <see cref="Record"/> never waits for the log.
    /// </summary>
    internal void Flush()
    {
        lock (_flushLock)
        {
            WriteSummary();
        }
    }

    private void WriteSummary()
    {
        long total;
        Dictionary<string, long> countByAddress;

        lock (_lock)
        {
            if (_total == 0)
                return;

            total = _total;
            countByAddress = _countByAddress;
            _total = 0;
            _countByAddress = new();
        }

        var busiest = countByAddress
            .OrderByDescending(entry => entry.Value)
            .Take(MaxLoggedAddresses)
            .ToList();

        _logger.LogWarning(
            "Per-IP rate limit rejected {RejectedCount} requests since the last summary. By address: {Addresses}. Other addresses: {OtherCount}",
            total,
            string.Join(", ", busiest.Select(entry => $"{entry.Key} ({entry.Value})")),
            total - busiest.Sum(entry => entry.Value));
    }

    /// <summary>
    /// Writes the last summary. The web server is stopped before other hosted services,
    /// so requests handled during shutdown are included. The host can call this more than once
    /// at the same time; every call returns after the summary is written.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Flush();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
            Flush();
    }
}
