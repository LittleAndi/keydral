using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Keydral.API.Tests;

/// <summary>
/// A test that needs a PostgreSQL server. The environment variable KEYDRAL_TEST_POSTGRES holds the connection
/// string of a user that may create databases. Without it, the test is reported as skipped.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (PostgreSqlApiFactory.ServerConnection == null)
            Skip = $"Requires a PostgreSQL server, see {PostgreSqlApiFactory.ServerVariable} in docs/SETUP.md.";
    }
}

/// <summary>
/// The API on a new PostgreSQL database, which is deleted when the factory is disposed.
/// </summary>
public sealed class PostgreSqlApiFactory : DatabaseApiFactory
{
    public const string ServerVariable = "KEYDRAL_TEST_POSTGRES";

    private readonly string _connectionString;
    private readonly IInterceptor[] _interceptors;

    public PostgreSqlApiFactory(params IInterceptor[] interceptors)
    {
        _interceptors = interceptors;
        _connectionString = new NpgsqlConnectionStringBuilder(ServerConnection)
        {
            Database = $"keydral_test_{Guid.NewGuid():N}"
        }.ConnectionString;
    }

    public static string? ServerConnection =>
        Environment.GetEnvironmentVariable(ServerVariable) is { Length: > 0 } server ? server : null;

    protected override IEnumerable<IInterceptor> Interceptors => _interceptors;

    protected override void UseDatabase(DbContextOptionsBuilder options) => options.UseNpgsql(_connectionString);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await using var context = CreateContext();
        await context.Database.EnsureDeletedAsync();
    }
}

/// <summary>
/// Holds back commands that contain a text until a number of them are waiting, so that they really overlap.
/// </summary>
public sealed class CommandBarrier(string text, int participants) : DbCommandInterceptor
{
    private readonly TaskCompletionSource _complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _waiting;

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await WaitAsync(command);
        return result;
    }

    private Task WaitAsync(DbCommand command)
    {
        if (!command.CommandText.Contains(text, StringComparison.Ordinal))
            return Task.CompletedTask;
        if (Interlocked.Increment(ref _waiting) == participants)
            _complete.SetResult();
        return _complete.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

/// <summary>
/// Records the text of the queries.
/// </summary>
public sealed class CommandRecorder : DbCommandInterceptor
{
    public ConcurrentQueue<string> Texts { get; } = new();

    public async Task WaitForAsync(string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!Texts.Any(command => command.Contains(text)))
            await Task.Delay(10, timeout.Token);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Texts.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }
}
