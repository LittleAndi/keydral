using System.Globalization;
using System.Text.RegularExpressions;

namespace Keydral.API.Search;

/// <summary>
/// Parses a lightweight AND-only query DSL into secret and audit search requests.
/// </summary>
public static partial class SearchQueryParser
{
    private static readonly HashSet<string> SecretFields =
        ["name", "description", "tags", "created", "updated", "created-by", "createdby"];

    private static readonly Dictionary<string, string> CanonicalFields = new()
    {
        ["createdby"] = "created-by",
        ["resourcetype"] = "resource-type",
        ["resourceid"] = "resource-id",
        ["timestamp"] = "date"
    };

    private static readonly Regex AndSplitter = CreateAndSplitter();
    private static readonly Regex RangeSplitter = CreateRangeSplitter();

    /// <exception cref="BadHttpRequestException">The query contains a clause that cannot be applied.</exception>
    public static ParsedSearchQuery Parse(
        string query,
        int pageNumber,
        int pageSize)
    {
        var secretRequest = new SecretSearchRequest
        {
            PageNumber = pageNumber,
            PageSize = pageSize
        };
        var auditRequest = new AuditLogSearchRequest
        {
            PageNumber = pageNumber,
            PageSize = pageSize
        };

        if (string.IsNullOrWhiteSpace(query))
        {
            return new ParsedSearchQuery(secretRequest, auditRequest, IncludeSecrets: true, IncludeAuditLogs: true, HasAuditFilters: false);
        }

        if (query.Count(character => character == '"') % 2 != 0)
        {
            throw new BadHttpRequestException("Unbalanced quotes in search query.");
        }

        var seenFields = new HashSet<string>();
        var hasFreeText = false;
        var hasSecretFilters = false;
        var hasAuditFilters = false;

        foreach (var rawClause in AndSplitter.Split(query))
        {
            var clause = rawClause.Trim();
            if (string.IsNullOrWhiteSpace(clause))
            {
                continue;
            }

            // A clause that starts with a quote is free text, even if it contains a colon.
            var separatorIndex = clause.StartsWith('"') ? -1 : clause.IndexOf(':');
            if (separatorIndex <= 0)
            {
                hasFreeText = true;
                AppendFreeText(secretRequest, auditRequest, Unquote(clause));
                continue;
            }

            var field = clause[..separatorIndex].Trim().ToLowerInvariant();
            var value = clause[(separatorIndex + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(Unquote(value)))
            {
                throw new BadHttpRequestException($"Search field '{field}' needs a value.");
            }

            // Only tags accumulate; repeating any other field would silently drop the earlier value.
            if (field != "tags" && !seenFields.Add(CanonicalFields.GetValueOrDefault(field, field)))
            {
                throw new BadHttpRequestException($"Search field '{field}' can only be used once.");
            }

            switch (field)
            {
                case "name":
                    secretRequest.NamePattern = Unquote(value);
                    break;
                case "description":
                    secretRequest.Description = Unquote(value);
                    break;
                case "tags":
                    secretRequest.Tags.Add(Unquote(value));
                    break;
                case "created":
                    ApplyRange(field, value, assignStart: date => secretRequest.CreatedAfter = date, assignEnd: date => secretRequest.CreatedBefore = date);
                    break;
                case "updated":
                    ApplyRange(field, value, assignStart: date => secretRequest.UpdatedAfter = date, assignEnd: date => secretRequest.UpdatedBefore = date);
                    break;
                case "created-by":
                case "createdby":
                    secretRequest.CreatedBy = Unquote(value);
                    break;
                case "actor":
                    auditRequest.Actor = Unquote(value);
                    break;
                case "action":
                    auditRequest.Action = Unquote(value);
                    break;
                case "result":
                    auditRequest.Result = Unquote(value);
                    break;
                case "resource-type":
                case "resourcetype":
                    auditRequest.ResourceType = Unquote(value);
                    break;
                case "resource-id":
                case "resourceid":
                    auditRequest.ResourceId = Unquote(value);
                    break;
                case "timestamp":
                case "date":
                    ApplyRange(field, value, assignStart: date => auditRequest.FromDate = date, assignEnd: date => auditRequest.ToDate = date);
                    break;
                default:
                    throw new BadHttpRequestException($"Unknown search field '{field}'. Quote the clause to search for it as text.");
            }

            if (SecretFields.Contains(field))
            {
                hasSecretFilters = true;
            }
            else
            {
                hasAuditFilters = true;
            }
        }

        // A side is skipped when the query only filters the other one; otherwise it would return everything.
        return new ParsedSearchQuery(
            secretRequest,
            auditRequest,
            IncludeSecrets: hasFreeText || hasSecretFilters || !hasAuditFilters,
            IncludeAuditLogs: hasFreeText || hasAuditFilters || !hasSecretFilters,
            HasAuditFilters: hasAuditFilters);
    }

    private static void AppendFreeText(SecretSearchRequest secretRequest, AuditLogSearchRequest auditRequest, string value)
    {
        AppendSecretQuery(secretRequest, value);
        AppendAuditQuery(auditRequest, value);
    }

    private static void AppendSecretQuery(SecretSearchRequest request, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            request.Query = string.IsNullOrWhiteSpace(request.Query) ? value : $"{request.Query} {value}";
        }
    }

    private static void AppendAuditQuery(AuditLogSearchRequest request, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            request.Query = string.IsNullOrWhiteSpace(request.Query) ? value : $"{request.Query} {value}";
        }
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }

    private static void ApplyRange(string field, string value, Action<DateTime?> assignStart, Action<DateTime?> assignEnd)
    {
        var trimmed = value.Trim();
        var match = trimmed.StartsWith('[') && trimmed.EndsWith(']')
            ? RangeSplitter.Match(trimmed[1..^1])
            : Match.Empty;
        if (!match.Success)
        {
            throw new BadHttpRequestException($"Search field '{field}' needs a range such as [2026-01-01 TO 2026-01-31].");
        }

        assignStart(ParseDate(match.Groups["start"].Value, endOfDay: false));
        assignEnd(ParseDate(match.Groups["end"].Value, endOfDay: true));
    }

    private static DateTime? ParseDate(string value, bool endOfDay)
    {
        var trimmed = value.Trim();
        if (trimmed == "*")
        {
            return null;
        }

        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return dateOnly.ToDateTime(endOfDay ? TimeOnly.MaxValue : TimeOnly.MinValue, DateTimeKind.Utc);
        }

        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        throw new BadHttpRequestException($"Invalid date '{trimmed}' in search range. Use yyyy-MM-dd.");
    }

    // Split on AND only outside double quotes (an even number of quotes follows).
    [GeneratedRegex("""\s+AND\s+(?=(?:[^"]*"[^"]*")*[^"]*$)""", RegexOptions.IgnoreCase)]
    private static partial Regex CreateAndSplitter();

    [GeneratedRegex(@"^(?<start>.+?)\s+TO\s+(?<end>.+?)$", RegexOptions.IgnoreCase)]
    private static partial Regex CreateRangeSplitter();
}

/// <summary>
/// A parsed DSL query and which result sections it applies to.
/// </summary>
public sealed record ParsedSearchQuery(
    SecretSearchRequest Secrets,
    AuditLogSearchRequest AuditLogs,
    bool IncludeSecrets,
    bool IncludeAuditLogs,
    bool HasAuditFilters);
