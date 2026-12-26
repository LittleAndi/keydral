using System.Diagnostics;
using Microsoft.Extensions.Options;
using Serilog.Context;

namespace Keydral.API.Auditing;

/// <summary>
/// Configuration options for audit logging middleware.
/// </summary>
public class AuditLoggingOptions
{
    /// <summary>
    /// Record requests that are not operations on a single secret or a policy, such as lists and searches.
    /// Operations on secrets and policies are always recorded.
    /// </summary>
    public bool Enabled { get; set; } = true;
    public bool LogRequestBody { get; set; } = false;
    public bool LogResponseBody { get; set; } = false;

    /// <summary>
    /// Path prefixes that are not recorded. Configured paths are added to the health endpoints.
    /// Operations on secrets and policies are always recorded.
    /// </summary>
    public List<string> IgnorePaths { get; set; } = ["/health", "/alive"];
    public List<string> SensitiveDataPatterns { get; set; } = new();
}

/// <summary>
/// Records how each request ended, in Serilog and in the AuditLog database table,
/// and answers requests that could not be carried out because the audit log is unavailable.
/// See <see cref="AuditTrail"/> for how this works together with the endpoints.
/// </summary>
public class AuditLoggingMiddleware
{
    private const string ClientDisconnected = "Client disconnected before the response was completed";

    private readonly RequestDelegate _next;
    private readonly AuditLoggingOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<AuditLoggingMiddleware> _logger;

    public AuditLoggingMiddleware(
        RequestDelegate next,
        IOptions<AuditLoggingOptions> options,
        IHostEnvironment environment,
        ILogger<AuditLoggingMiddleware> logger)
    {
        _next = next;
        _options = options.Value;
        _environment = environment;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, AuditTrail auditTrail)
    {
        var auditEvent = new AuditEvent
        {
            TraceId = context.TraceIdentifier,
            HttpMethod = context.Request.Method,
            Path = context.Request.Path.Value ?? string.Empty,
            QueryString = SanitizeQueryString(context.Request.QueryString.Value),
            SourceIp = AuditTrail.GetSourceAddress(context),
            UserAgent = context.Request.Headers.UserAgent.ToString(),
            Timestamp = DateTime.UtcNow
        };

        if (_options.LogRequestBody && context.Request.ContentLength.GetValueOrDefault(0) > 0)
        {
            auditEvent.RequestBodySize = context.Request.ContentLength ?? 0;
        }

        var stopwatch = Stopwatch.StartNew();
        string? error = null;

        try
        {
            await _next(context);
        }
        catch (AuditUnavailableException) when (!context.Response.HasStarted)
        {
            error = "Audit log unavailable";
            await TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: error,
                detail: "The request was not carried out, because it could not be recorded in the audit log. Try again later.")
                .ExecuteAsync(context);
        }
        catch (Exception ex)
        {
            auditEvent.StatusCode = GetStatusCode(context, ex);
            auditEvent.ErrorMessage = ex.Message;
            auditEvent.Exception = ex.ToString();

            error = auditEvent.StatusCode == StatusCodes.Status499ClientClosedRequest
                ? ClientDisconnected
                : $"Unhandled exception ({ex.GetType().Name})";
            await CompleteAsync(context, auditTrail, auditEvent, stopwatch, error);
            throw;
        }

        auditEvent.StatusCode = context.Response.StatusCode;
        auditEvent.ResponseBodySize = context.Response.ContentLength;

        // A request that was refused stays refused, whether or not the client waited for the answer.
        if (auditEvent.IsSuccess && context.RequestAborted.IsCancellationRequested)
        {
            error = ClientDisconnected;
            auditEvent.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }

        auditEvent.ErrorMessage = error;
        await CompleteAsync(context, auditTrail, auditEvent, stopwatch, error);
    }

    /// <summary>
    /// The status code that the client gets when this exception leaves the pipeline.
    /// </summary>
    private int GetStatusCode(HttpContext context, Exception exception)
    {
        if (context.RequestAborted.IsCancellationRequested && exception is (OperationCanceledException or IOException))
            return StatusCodes.Status499ClientClosedRequest;

        // The developer exception page answers invalid requests with their own status code.
        return _environment.IsDevelopment() && exception is BadHttpRequestException badRequest
            ? badRequest.StatusCode
            : StatusCodes.Status500InternalServerError;
    }

    private async Task CompleteAsync(
        HttpContext context,
        AuditTrail auditTrail,
        AuditEvent auditEvent,
        Stopwatch stopwatch,
        string? error)
    {
        var isAuditedRequest = _options.Enabled && !ShouldIgnorePath(context.Request.Path);
        if (isAuditedRequest)
        {
            auditEvent.DurationMs = stopwatch.ElapsedMilliseconds;
            (auditEvent.UserId, auditEvent.Username) = AuditTrail.GetUser(context);
            LogRequest(auditEvent);
        }

        if (!auditTrail.HasOperation)
        {
            if (!isAuditedRequest)
                return;

            var (resourceType, resourceId, resourceName) = ExtractResourceInfo(auditEvent.Path);
            auditTrail.Begin(
                DetermineAction(auditEvent.HttpMethod, auditEvent.StatusCode), resourceType, resourceId, resourceName);
        }

        await auditTrail.CompleteAsync(auditEvent.StatusCode, error);
    }

    private void LogRequest(AuditEvent auditEvent)
    {
        using (LogContext.PushProperty("AuditEvent", auditEvent, destructureObjects: true))
        {
            if (auditEvent.IsSuccess)
            {
                _logger.LogInformation(
                    "{HttpMethod} {Path} {StatusCode} {Duration}ms",
                    auditEvent.HttpMethod, auditEvent.Path, auditEvent.StatusCode, auditEvent.DurationMs);
            }
            else if (auditEvent.IsClientError)
            {
                _logger.LogWarning(
                    "{HttpMethod} {Path} {StatusCode} {Duration}ms - Client Error",
                    auditEvent.HttpMethod, auditEvent.Path, auditEvent.StatusCode, auditEvent.DurationMs);
            }
            else if (auditEvent.IsServerError)
            {
                _logger.LogError(
                    "{HttpMethod} {Path} {StatusCode} {Duration}ms - Server Error: {Error}",
                    auditEvent.HttpMethod, auditEvent.Path, auditEvent.StatusCode, auditEvent.DurationMs, auditEvent.ErrorMessage);
            }
        }
    }

    private bool ShouldIgnorePath(PathString path)
    {
        var pathValue = path.Value ?? string.Empty;
        return _options.IgnorePaths.Any(ignorePath =>
            pathValue.StartsWith(ignorePath, StringComparison.OrdinalIgnoreCase));
    }

    private string? SanitizeQueryString(string? queryString)
    {
        if (string.IsNullOrEmpty(queryString))
            return null;

        // Remove sensitive query parameters
        var sensitiveParams = new[] { "password", "token", "key", "secret", "credential", "apikey" };
        var sanitized = queryString;

        foreach (var param in sensitiveParams)
        {
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                $@"({param}=)[^&]*",
                "$1***",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        return sanitized;
    }

    private (string ResourceType, string ResourceId, string ResourceName) ExtractResourceInfo(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length >= 2)
        {
            var resourceType = segments[1].ToUpperInvariant();
            var resourceId = segments.Length > 2 ? System.Net.WebUtility.UrlDecode(segments[2]) : string.Empty;
            var resourceName = segments.Length > 2 ? System.Net.WebUtility.UrlDecode(segments[2]) : string.Empty;

            return (resourceType, resourceId, resourceName);
        }

        return ("API", path, path);
    }

    private string DetermineAction(string httpMethod, int statusCode)
    {
        if (statusCode >= 400)
            return "FAILED_ACCESS";

        return httpMethod.ToUpper() switch
        {
            "GET" => "READ",
            "POST" => "CREATE",
            "PUT" => "UPDATE",
            "DELETE" => "DELETE",
            "PATCH" => "UPDATE",
            _ => "UNKNOWN"
        };
    }
}

/// <summary>
/// Extension methods for configuring audit logging.
/// </summary>
public static class AuditLoggingExtensions
{
    public static IServiceCollection AddAuditLogging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AuditLoggingOptions>(configuration.GetSection("AuditLogging"));
        services.AddHttpContextAccessor();
        services.AddScoped<AuditTrail>();

        return services;
    }

    public static IApplicationBuilder UseAuditLogging(this IApplicationBuilder app)
    {
        return app.UseMiddleware<AuditLoggingMiddleware>();
    }
}
