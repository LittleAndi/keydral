using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Keydral.API.Middleware;
using Keydral.API.Networking;
using Keydral.Storage.Entities;
using Keydral.Storage.Repositories;

namespace Keydral.API.Auditing;

/// <summary>
/// Writes the audit entries of one request.
///
/// An endpoint that works with a secret or a policy calls <see cref="Begin"/> to describe the operation.
/// It records a success itself, before it answers: with <see cref="RecordReadAsync"/> before a secret value
/// is returned, or with <see cref="SaveChangeAsync"/>, which stores a change and its entry in one transaction.
/// Every other outcome is recorded by <see cref="AuditLoggingMiddleware"/>, which knows the final status code.
/// A request therefore has one entry. It has a second one only if it ends in another way than was recorded,
/// or if an entry was stored although saving it seemed to fail.
///
/// Apart from the entries stored with a change, entries are saved through a DbContext of their own. They are
/// not affected by a failed operation, and never save pending changes of the request.
/// </summary>
public sealed class AuditTrail
{
    private const int MaxTypeLength = 50;
    private const int MaxIdLength = 256;
    private const int MaxTextLength = 1024;

    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        // Keeps names searchable. The API encodes the text again when it returns it.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AuditTrail> _logger;
    private readonly long _started = Stopwatch.GetTimestamp();

    private string _action = string.Empty;
    private string _resourceType = string.Empty;
    private string _resourceId = string.Empty;
    private string _resourceName = string.Empty;
    private Dictionary<string, object?>? _metadata;
    private int? _recordedStatus;

    public AuditTrail(IHttpContextAccessor httpContextAccessor, IServiceScopeFactory scopeFactory, ILogger<AuditTrail> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Why a change is not saved when the secret or policy was changed after the request loaded it.
    /// </summary>
    public const string ConcurrentChange = "Changed by another request at the same time. Nothing was saved.";

    /// <summary>
    /// Whether the request has described what it does.
    /// </summary>
    public bool HasOperation { get; private set; }

    /// <summary>
    /// Why the operation was not carried out. Must not contain secret values or details of internal errors.
    /// </summary>
    public string? FailureReason { get; set; }

    /// <summary>
    /// Describe the operation that all entries of this request are about.
    /// </summary>
    public void Begin(
        string action,
        string resourceType,
        string? resourceId,
        string? resourceName = null,
        Dictionary<string, object?>? metadata = null)
    {
        HasOperation = true;
        _action = action;
        _resourceType = resourceType;
        _metadata = metadata;
        SetResource(resourceId, resourceName);
    }

    /// <summary>
    /// Set the resource when it is known only after <see cref="Begin"/>.
    /// </summary>
    public void SetResource(string? resourceId, string? resourceName = null)
    {
        _resourceId = resourceId ?? string.Empty;
        _resourceName = resourceName ?? _resourceId;
    }

    /// <summary>
    /// Record that a secret value is about to be returned.
    /// </summary>
    /// <exception cref="AuditUnavailableException">The entry could not be saved, so the value must not be returned.</exception>
    public async Task RecordReadAsync(Guid secretId)
    {
        await SaveRequiredAsync(CreateEntry(StatusCodes.Status200OK, secretId: secretId));
    }

    /// <summary>
    /// Store a change together with the entry that says it succeeded.
    /// </summary>
    /// <param name="statusCode">Status code of the response if the change is stored</param>
    /// <param name="save">Saves the change and the entry in one transaction</param>
    /// <param name="secretId">Changed secret, if any</param>
    /// <param name="change">What changed. Must not contain secret values</param>
    public async Task SaveChangeAsync(
        int statusCode,
        Func<AuditLog, Task> save,
        Guid? secretId = null,
        Dictionary<string, object?>? change = null)
    {
        await save(CreateEntry(statusCode, secretId: secretId, change: change));
        _recordedStatus = statusCode;
    }

    /// <summary>
    /// Record that a change failed. The audit log can be the reason why the change was not stored,
    /// so the client must not get another answer if this entry cannot be saved either.
    /// </summary>
    /// <exception cref="AuditUnavailableException">The entry could not be saved.</exception>
    public async Task RecordFailedChangeAsync(int statusCode, string reason)
    {
        FailureReason = reason;
        await SaveRequiredAsync(CreateEntry(statusCode, reason));
    }

    /// <summary>
    /// Record how the request ended, unless that is already recorded. A failure to save the entry is
    /// only logged: nothing that depends on the entry is left to protect at this point.
    /// This is also done after an entry could not be saved. The audit log may work again, and an entry
    /// can have been stored although saving it seemed to fail.
    /// </summary>
    public async Task CompleteAsync(int statusCode, string? error)
    {
        if (_recordedStatus == statusCode)
            return;

        var reason = error ?? FailureReason;
        if (_recordedStatus < StatusCodes.Status400BadRequest)
            reason = $"{reason}. The operation itself was completed, see the entry with the same request ID";

        var entry = CreateEntry(statusCode, reason);
        try
        {
            await SaveInOwnScopeAsync(entry);
        }
        catch (Exception ex)
        {
            LogNotSaved(ex, entry);
        }
    }

    private async Task SaveRequiredAsync(AuditLog entry)
    {
        try
        {
            await SaveInOwnScopeAsync(entry);
            _recordedStatus = entry.StatusCode;
        }
        catch (Exception ex)
        {
            LogNotSaved(ex, entry);
            throw new AuditUnavailableException(ex);
        }
    }

    private async Task SaveInOwnScopeAsync(AuditLog entry)
    {
        // Not cancelled when the client disconnects, so that disconnecting does not prevent an entry.
        await using var scope = _scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAuditLogRepository>().AddAsync(entry, CancellationToken.None);
    }

    private void LogNotSaved(Exception ex, AuditLog entry) =>
        _logger.LogError(
            ex,
            "Failed to save audit entry: {Action} {ResourceType} {Result} {StatusCode}, user {UserId}, request {RequestId}",
            entry.Action,
            entry.ResourceType,
            entry.Result,
            entry.StatusCode,
            entry.UserId,
            entry.RequestId);

    private AuditLog CreateEntry(
        int statusCode,
        string? error = null,
        Guid? secretId = null,
        Dictionary<string, object?>? change = null)
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("Audit entries can only be written during a request");
        var (userId, username) = GetUser(context);
        var isGuid = Guid.TryParse(userId, out var userGuid);

        var metadata = new Dictionary<string, object?>(_metadata ?? []);
        if (userId != null && !isGuid)
            metadata["userId"] = userId;
        foreach (var (key, value) in change ?? [])
            metadata[key] = value;

        return new AuditLog
        {
            Action = _action,
            ResourceType = Clean(_resourceType, MaxTypeLength),
            ResourceId = Clean(_resourceId, MaxIdLength),
            ResourceName = Clean(_resourceName, MaxTextLength),
            Actor = Clean(username ?? userId ?? "anonymous", MaxIdLength),
            UserId = isGuid ? userGuid : null,
            SourceIp = GetSourceAddress(context),
            HttpMethod = Clean(context.Request.Method, MaxTypeLength),
            Result = statusCode < StatusCodes.Status400BadRequest ? "SUCCESS" : "FAILED",
            StatusCode = statusCode,
            ErrorMessage = error == null ? null : Clean(error, MaxTextLength),
            UserAgent = Clean(context.Request.Headers.UserAgent.ToString(), MaxTextLength),
            Timestamp = DateTime.UtcNow,
            DurationMs = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
            RequestId = context.TraceIdentifier,
            SecretId = secretId,
            Metadata = metadata.Count == 0 ? null : JsonSerializer.Serialize(metadata, MetadataOptions)
        };
    }

    /// <summary>
    /// The authenticated user. The token's claims are used when they are not enough for a user context.
    /// </summary>
    internal static (string? Id, string? Name) GetUser(HttpContext context)
    {
        var userContext = context.GetUserContext();
        if (userContext != null)
            return (userContext.Id, userContext.Username);

        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true)
            return (null, null);

        return (
            (principal.FindFirst("sub") ?? principal.FindFirst(ClaimTypes.NameIdentifier))?.Value,
            principal.FindFirst("preferred_username")?.Value ?? principal.Identity.Name);
    }

    internal static string? GetSourceAddress(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address ? ClientAddress.Normalize(address).ToString() : null;

    /// <summary>
    /// Makes text from the client storable, because an entry that the database rejects would be lost:
    /// cuts it to the column length, and replaces null characters and invalid Unicode.
    /// </summary>
    internal static string Clean(string? value, int maxLength)
    {
        var text = value ?? string.Empty;
        if (text.Length > maxLength)
            text = string.Concat(text.AsSpan(0, maxLength - 1), "…");

        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text.Replace('\0', '\uFFFD')));
    }
}
