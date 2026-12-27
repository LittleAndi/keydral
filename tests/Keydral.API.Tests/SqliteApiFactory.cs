using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Keydral.Encryption;
using Keydral.Storage.Entities;

namespace Keydral.API.Tests;

/// <summary>
/// The API with its real repositories and policy engine on an in-memory SQLite database. Unlike the
/// mocked repositories, this shows which changes and audit entries are really stored, also when the
/// database rejects some of them. No infrastructure is needed.
/// </summary>
public sealed class SqliteApiFactory : DatabaseApiFactory
{
    public const string SecretName = "app-key";
    public const string SecretValue = "stored-plaintext-5d1c";
    public const string EarlierValue = "earlier-plaintext-90ab";

    private readonly string _connectionString;
    private readonly SqliteConnection _keepAlive;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly Dictionary<string, string> _settings;
    private readonly SaveObserver _saves = new();

    /// <param name="configureServices">Replaces more services</param>
    /// <param name="settings">Configuration to override</param>
    public SqliteApiFactory(
        Action<IServiceCollection>? configureServices = null,
        Dictionary<string, string>? settings = null)
    {
        _configureServices = configureServices;
        _settings = settings ?? [];
        _connectionString = $"Data Source=audit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Foreign Keys=True";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    public Guid SecretId { get; } = Guid.NewGuid();

    /// <summary>
    /// The command timeout of every save the API has tried, in seconds. Null is the default.
    /// </summary>
    public IReadOnlyCollection<int?> SaveTimeouts => _saves.Timeouts;

    /// <summary>
    /// Run something when the API has loaded and changed its data, but has not saved it yet.
    /// </summary>
    public void BeforeNextSave(Func<Task> action) => _saves.BeforeNext = action;

    /// <summary>
    /// Make the next saves fail before anything is stored.
    /// </summary>
    public void FailNextSaves(int count) => _saves.FailuresLeft = count;

    /// <summary>
    /// Make the next save fail after its data is stored, as if the database's answer was lost.
    /// </summary>
    public void LoseNextSaveResult() => _saves.LoseNextResult = true;

    public Policy StoredPolicy { get; } = new()
    {
        Name = "everyone-reads-shared",
        Description = "original description",
        Principal = "*",
        ResourcePattern = "/secrets/shared-*",
        Effect = "Allow",
        Actions = "secrets:read"
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings)
            builder.UseSetting(key, value);

        base.ConfigureWebHost(builder);
        if (_configureServices != null)
            builder.ConfigureServices(_configureServices);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _keepAlive.Dispose();
    }

    protected override void UseDatabase(DbContextOptionsBuilder options) => options.UseSqlite(_connectionString);

    protected override IEnumerable<IInterceptor> Interceptors => [_saves];

    /// <summary>
    /// Store one secret with its versions 1 and 3, a policy that lets the role secret-writer use every secret,
    /// and <see cref="StoredPolicy"/>.
    /// </summary>
    public async Task SeedAsync()
    {
        const int version = 3;
        var encryption = Services.GetRequiredService<IEncryptionService>();
        var encrypted = await encryption.EncryptAsync(SecretValue, new EncryptionContext(SecretId, SecretName, version));
        var earlier = await encryption.EncryptAsync(EarlierValue, new EncryptionContext(SecretId, SecretName, 1));

        await using var context = CreateContext();
        context.EncryptionKeys.Add(new EncryptionKey
        {
            Id = encrypted.EncryptionKeyId,
            KeyId = "test-key"
        });
        context.Secrets.Add(new Secret
        {
            Id = SecretId,
            Name = SecretName,
            EncryptedValue = encrypted.EncryptedData,
            EncryptedDataKey = encrypted.EncryptedDataKey,
            InitializationVector = encrypted.InitializationVector,
            AuthenticationTag = encrypted.AuthenticationTag,
            KeyInitializationVector = encrypted.KeyInitializationVector,
            KeyAuthenticationTag = encrypted.KeyAuthenticationTag,
            EncryptionKeyId = encrypted.EncryptionKeyId,
            CurrentVersion = version
        });
        foreach (var (number, value) in new[] { (1, earlier), (version, encrypted) })
        {
            context.SecretVersions.Add(new SecretVersion
            {
                SecretId = SecretId,
                VersionNumber = number,
                EncryptedValue = value.EncryptedData,
                EncryptedDataKey = value.EncryptedDataKey,
                InitializationVector = value.InitializationVector,
                AuthenticationTag = value.AuthenticationTag,
                KeyInitializationVector = value.KeyInitializationVector,
                KeyAuthenticationTag = value.KeyAuthenticationTag,
                EncryptionKeyId = value.EncryptionKeyId
            });
        }

        context.Policies.Add(StoredPolicy);
        context.Policies.Add(NewWriterPolicy());
        await context.SaveChangesAsync();
    }

    public async Task ExecuteSqlAsync(string sql)
    {
        await using var command = _keepAlive.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Make the database reject statements, for example "INSERT ON AuditLogs".
    /// </summary>
    public Task RejectAsync(string statement, string condition = "1") =>
        ExecuteSqlAsync($"CREATE TRIGGER reject BEFORE {statement} WHEN {condition} BEGIN SELECT RAISE(ABORT, 'internal-detail'); END");

    public Task StopRejectingAsync() => ExecuteSqlAsync("DROP TRIGGER reject");

    /// <summary>
    /// Everything a request could have changed, for comparing before and after.
    /// </summary>
    public async Task<string> GetStoredStateAsync()
    {
        await using var context = CreateContext();
        return JsonSerializer.Serialize(new
        {
            Secrets = await context.Secrets.AsNoTracking().OrderBy(secret => secret.Id).ToListAsync(),
            Versions = await context.SecretVersions.AsNoTracking().OrderBy(version => version.Id).ToListAsync(),
            Policies = await context.Policies.AsNoTracking().OrderBy(policy => policy.Id).ToListAsync(),
            MasterKeys = await context.EncryptionKeys.AsNoTracking().OrderBy(key => key.Id).ToListAsync()
        });
    }

    private sealed class SaveObserver : SaveChangesInterceptor
    {
        public ConcurrentQueue<int?> Timeouts { get; } = new();

        public Func<Task>? BeforeNext;

        public int FailuresLeft { get; set; }

        public bool LoseNextResult { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Timeouts.Enqueue(eventData.Context!.Database.GetCommandTimeout());
            if (Interlocked.Exchange(ref BeforeNext, null) is { } action)
                await action();

            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new TimeoutException("internal-detail");
            }

            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (LoseNextResult)
            {
                LoseNextResult = false;
                throw new TimeoutException("internal-detail");
            }

            return ValueTask.FromResult(result);
        }
    }
}
