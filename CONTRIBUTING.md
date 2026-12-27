# Contributing to Keydral

## Getting Started

See [docs/SETUP.md](docs/SETUP.md) for local development setup.

---

## Multi-Agent Workflow

When developing features with AI coding agents (GitHub Copilot coding agent, Copilot agent mode, etc.), follow the repo-specific guidance in [docs/multi-agent-workflow.md](docs/multi-agent-workflow.md).

That document covers:
- Agent roles and ownership (which agent owns which `src/` folder)
- Branch naming and integration-branch strategy
- Copy-paste prompt templates for each agent role
- A step-by-step execution playbook (using secret restore as a worked example)
- Security guardrails that every agent must respect

---

## Coding Conventions

### Repository Pattern — Save Semantics

The base `Repository<T>` class calls `SaveChangesAsync` inside both `AddAsync` and `UpdateAsync`. **Do not call `SaveChangesAsync` again at the endpoint or service layer** after these methods — doing so causes a redundant round-trip.

```csharp
// ✅ Correct
await policyRepository.AddAsync(policy);
return TypedResults.Created(...);

// ❌ Wrong — double-save
await policyRepository.AddAsync(policy);
await policyRepository.SaveChangesAsync(); // redundant
```

Changes to **secrets and policies** must be saved together with their audit entry. Use `AddWithAuditAsync` and `UpdateWithAuditAsync` through `AuditTrail.SaveChangeAsync`, not `AddAsync` and `UpdateAsync`. See the next section.

If you need to batch multiple changes before saving, track entities with EF directly and call `SaveChangesAsync` once at the end — or refactor the repository to expose a `TrackAsync` + explicit save pattern.

---

### Audit Entries — Record Before You Answer

Endpoints that work with a single secret or with policies describe the operation with `AuditTrail.Begin` before anything else. The audit middleware records every outcome except success, with the user and the final status code. The endpoint records a success itself:

```csharp
auditTrail.Begin("UPDATE", ResourceType, name);
// ...
if (!canUpdate)
{
    auditTrail.FailureReason = AccessDenied;
    return TypedResults.Forbid();
}

try
{
    // One transaction: the change and its entry are both saved, or neither is.
    await auditTrail.SaveChangeAsync(
        StatusCodes.Status200OK,
        entry => secretRepository.UpdateWithAuditAsync(secret, entry),
        secret.Id);
}
catch (DbUpdateConcurrencyException)
{
    // Another request changed the secret after it was loaded. Do not retry.
    await auditTrail.RecordFailedChangeAsync(StatusCodes.Status409Conflict, AuditTrail.ConcurrentChange);
    return TypedResults.Conflict(AuditTrail.ConcurrentChange);
}
catch (Exception ex)
{
    logger.LogError(ex, "Error updating secret {Name}", name);
    // Answers 503 if the audit log is the reason for the failure.
    await auditTrail.RecordFailedChangeAsync(StatusCodes.Status400BadRequest, "Failed to update secret");
    return TypedResults.BadRequest("Failed to update secret");
}
```

Before you return a secret value, call `RecordReadAsync`. Never put secret values, tokens or exception messages in an entry.

---

### Database Filtering — Never Load Unbounded Tables In-Memory

For any table that can grow without bound (audit logs, secrets, versions), **filtering, sorting, and pagination must happen in the database**, not in application memory.

```csharp
// ✅ Correct — filter in DB
var logs = await context.AuditLogs
    .Where(a => a.Actor == actor)
    .OrderByDescending(a => a.Timestamp)
    .Skip((page - 1) * pageSize)
    .Take(pageSize)
    .ToListAsync();

// ❌ Wrong — loads entire table
var logs = await auditLogRepository.GetAllAsync();
var filtered = logs.Where(a => a.Actor == actor).ToList();
```

This includes permissions. A query that lists or counts secrets takes the `ResourceFilter` from `IRbacPolicyEngine.GetFilterAsync`, so that the database leaves out what the user may not read. Filtering after the query makes pages and counts wrong.

---

### Regex Safety — Always Escape Before Glob Substitution

When building a regex pattern from a user-supplied or config-supplied string, **always call `Regex.Escape()` first**, then apply wildcard substitutions.

`ResourcePattern.Compile` in `src/Keydral.Core/Authorization` is the canonical reference implementation. `ResourcePattern.ToSql` next to it translates the same patterns for queries: change both together, and extend `PostgreSqlSecretPermissionTests`, which checks that they agree.

```csharp
// ✅ Correct
var regexPattern = Regex.Escape(pattern)
    .Replace(@"\*\*", ".*")
    .Replace(@"\*", "[^/]*");
var regex = new Regex($@"\A{regexPattern}\z", RegexOptions.NonBacktracking | RegexOptions.Singleline);

// ❌ Wrong — raw special chars like +, ?, (, [ will be interpreted as regex metacharacters
var regexPattern = pattern
    .Replace(".", @"\.")
    .Replace("**", ".*")
    .Replace("*", "[^/]*");
```

---

### Async Patterns — Avoid `ContinueWith`

Prefer `await` + synchronous LINQ over `ContinueWith`. The latter complicates exception propagation and cancellation behaviour.

```csharp
// ✅ Correct
var all = await context.Secrets.Where(s => !s.IsDeleted).ToListAsync(ct);
return all.Where(s => regex.IsMatch(s.Name));

// ❌ Wrong
return await context.Secrets.ToListAsync(ct)
    .ContinueWith(t => t.Result.Where(s => regex.IsMatch(s.Name)), ct);
```

---

### Cryptographic Buffer Wiping

Use `CryptographicOperations.ZeroMemory` to wipe sensitive byte buffers. The JIT is permitted to elide `Array.Clear` calls in release builds; `ZeroMemory` is guaranteed non-elide-able.

```csharp
// ✅ Correct
CryptographicOperations.ZeroMemory(sensitiveBytes);

// ❌ Wrong — may be optimised away
Array.Clear(sensitiveBytes, 0, sensitiveBytes.Length);
```

---

### Response-Body Middleware — Stream Position

Middleware that replaces `HttpContext.Response.Body` with a `MemoryStream` to capture the response **must reset `Position = 0` before copying the stream back**. At the point of copying, the stream position is at the end and `CopyToAsync` will write 0 bytes.

```csharp
// ✅ Correct
await _next(context);
responseStream.Position = 0;                          // <-- reset
await responseStream.CopyToAsync(originalBodyStream);

// ❌ Wrong — clients receive empty responses
await _next(context);
await responseStream.CopyToAsync(originalBodyStream); // position is at end
```

---

### Authorization — Always Enforce the Result

Computed authorization booleans must be enforced with a guard before proceeding. A boolean that is evaluated but never checked is a silent security hole.

```csharp
// ✅ Correct
bool isAdmin = userContext.HasRole("secret-admin");
if (!isAdmin) return TypedResults.Forbid();
// proceed

// ❌ Wrong — isAdmin computed but never used
bool isAdmin = userContext.HasRole("secret-admin");
var allLogs = await auditRepository.GetAllAsync(); // proceeds regardless
```

Authorization failures must return `403 Forbidden`. Using `200` (empty list), `404`, or `400` for access-denied cases makes it impossible for clients to distinguish "you don't have permission" from "it doesn't exist" or "bad request".

---

### Configuration Alignment

Every `appsettings.json` section must use the exact property names defined in its corresponding `Options` class. Mismatches silently bind as defaults and can cause startup validation failures or subtly broken behaviour.

When modifying or adding an `Options` class, update `appsettings.json` (and any documentation examples) in the same PR.

| Config section      | Options class              | Validated in             |
| ------------------- | -------------------------- | ------------------------ |
| `Keycloak`          | `KeycloakOptions`          | `Validate()` on startup  |
| `Encryption`        | `EncryptionOptions`        | `Validate()` on startup  |
| `AuditLogging`      | `AuditLoggingOptions`      | Bound via `Configure<T>` |
| `ReverseProxy`      | `ReverseProxyOptions`      | Validated on startup     |
| `Database`, `ConnectionStrings` | Read by `DatabaseConnection` | On startup, but only that one of them is set |

**`Keycloak` section shape** (matches `KeycloakOptions`):

```json
"Keycloak": {
  "Url": "http://localhost:8080",
  "Realm": "master",
  "ClientId": "keydral-api"
}
```

**`Encryption` section shape** (matches `EncryptionOptions`):

```json
"Encryption": {
  "Provider": "File",
  "MasterKeyFilePath": "/path/to/masterkey.txt",
  "Algorithm": "AES-256-GCM"
}
```

---

### Credentials in Source

`appsettings.json` and `appsettings.Development.json` **must not contain real or plausible credentials**. Use empty strings or `"<replace-me>"` placeholders. Supply real values via:

- `dotnet user-secrets` for local development
- Environment variables for CI and production

These are committed to git. Anything put here will exist in history permanently.

---

### Entity Framework Seed Data

`HasData` values are captured in the migration model snapshot. **Never use non-deterministic values** (`DateTime.UtcNow`, `Guid.NewGuid()`, etc.) in seed data — they cause EF to detect phantom model changes on every build and generate spurious empty migrations.

```csharp
// ✅ Correct
CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)

// ❌ Wrong — changes every run, causes noisy migrations
CreatedAt = DateTime.UtcNow
```

---

### Vulnerable Packages

The `Package Audit` workflow fails when a direct or transitive package has a known vulnerability, or when the vulnerability data can't be read. It runs on pull requests, on pushes to `main` and every Monday. GitHub turns off the weekly run after 60 days without activity in the repository; turn it on again under Actions. Run the same check locally:

```bash
dotnet restore --force --no-http-cache -p:PackageAudit=true
```

Fix a finding by updating the package. For a transitive package, update the package that brings it in, or add a direct reference to a fixed version.

If there is no fix, or the vulnerability doesn't affect Keydral, add an exception to `Directory.Build.targets`. It must name the advisory and give a reason:

```xml
<NuGetAuditSuppress Include="https://github.com/advisories/GHSA-xxxx-xxxx-xxxx"
                    Reason="Why this is acceptable, and when to remove it" />
```

Don't hide the `NU1900` to `NU1905` warnings with `NoWarn`. The check ignores it in projects and rejects it on package references.

---

### Formatting

The build fails when `dotnet format` would change a file. Run it before you push:

```bash
dotnet format                      # fix
dotnet format --verify-no-changes  # check, as CI does
```

Run it after `dotnet ef migrations add` too. The tool writes a byte order mark (BOM) in the new migration, which `.editorconfig` doesn't allow.

---

### Test Quality

- Every test method must contain at least one assertion.
- Remove or replace placeholder tests (`UnitTest1`, `[Fact] public void Test1() {}`) before merging.
- Test project paths follow the `tests/` directory structure (not `src/`).
