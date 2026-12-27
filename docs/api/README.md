# Keydral API Documentation

## Overview

Keydral is a **local-first secrets management vault** providing:

- **Secure storage** with AES-256-GCM envelope encryption
- **Identity-based access control** via Keycloak OIDC
- **Fine-grained RBAC** with policy-based authorization
- **Complete audit trail** of all access and modifications
- **REST API** and **CLI tool** for easy integration

## Quick Start

### Authentication

All API endpoints (except `/health`) require OAuth 2.0 Bearer token authentication via Keycloak:

```bash
curl -H "Authorization: Bearer <token>" \
  http://localhost:5001/api/secrets
```

The API accepts only access tokens for a user that were issued by the configured realm (`Keycloak:Url` and `Keycloak:Realm`), have the audience `keydral-api`, and are signed with a public-key algorithm (RSA or ECDSA). ID tokens, refresh tokens and tokens without `sub` or `preferred_username` are rejected with `401`.

Obtain a token using the CLI:

```bash
keydral login      # Initiates device flow
keydral secret list # Uses cached token
```

### API Base URL

- **Development**: `http://localhost:5001`
- **Production**: `https://keydral.your-domain.com`

---

## Endpoints

### Health Check

**GET** `/health`

- No authentication required
- Returns API health status

**Example:**

```bash
curl http://localhost:5001/health
```

**Response:**

```json
{
  "status": "healthy"
}
```

---

## 🔐 Secrets Endpoints

### List Secrets

**GET** `/api/secrets?pageNumber=1&pageSize=50`

Lists all secrets the authenticated user has read permission for.

**Parameters:**

- `pageNumber` (query, int): Page number (default: 1)
- `pageSize` (query, int): Items per page (default: 50, maximum: 200)

**Response:**

```json
{
  "items": [
    {
      "name": "db-password",
      "version": 3,
      "description": "PostgreSQL password",
      "createdBy": "john@example.com",
      "createdAt": "2026-03-15T10:30:00Z"
    }
  ],
  "pageNumber": 1,
  "pageSize": 50,
  "totalCount": 1,
  "hasNextPage": false
}
```

---

### Search Secrets

**GET** `/api/secrets/search?q=postgres&tags=production,backend&created-by=alice@example.com`

Search secret metadata with full-text matching across **name**, **description**, and **tags**.

**Parameters:**

- `q` (query, string): Full-text search term
- `tags` (query, string): Comma-separated tags that must all match
- `created-after` (query, date): Filter by creation timestamp lower bound
- `created-before` (query, date): Filter by creation timestamp upper bound
- `updated-after` (query, date): Filter by update timestamp lower bound
- `updated-before` (query, date): Filter by update timestamp upper bound
- `created-by` (query, string): Filter by creator
- `pageNumber` (query, int): Page number (default: 1)
- `pageSize` (query, int): Items per page (default: 50)

**Examples:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5001/api/secrets/search?q=postgres&tags=production"

keydral secret search postgres --tag production --tag backend
```

---

### Get Secret

**GET** `/api/secrets/{name}`

Retrieve a specific secret by name with decrypted value.

**Path Parameters:**

- `name` (string): Secret name (URL-encoded)

**Response:**

```json
{
  "name": "db-password",
  "value": "super-secret-password",
  "version": 3,
  "description": "PostgreSQL password",
  "tags": "production,backend",
  "createdBy": "john@example.com",
  "createdAt": "2026-03-15T10:30:00Z"
}
```

**Errors:**

- `404 Not Found`: Secret not found
- `403 Forbidden`: User lacks read permission. The answer is the same whether or not the secret exists
- `500 Internal Server Error` with the title `The stored value cannot be decrypted`: The API uses another master key than the one that protects the secret, or the stored data is damaged or was changed directly in the database. The application log has the reason. See [Master Key](../SETUP.md#master-key)
- `503 Service Unavailable`: The read could not be recorded in the [audit log](#what-is-recorded), so the value is not returned

---

### Secret Names

A new secret needs a name that follows these rules. Otherwise the request returns `400 Bad Request`.

- 1 to 256 characters: the letters `a`-`z` and `A`-`Z`, digits, `-`, `_` and `.`
- The first character is a letter or a digit
- Not `search`, in any case, because `/api/secrets/search` is the [search](#search-secrets)

A slash is not allowed, also not as `%2F`. Use another separator to group secrets, for example `team-a.db-password` or `team-a-db-password`.

Names are case-sensitive and cannot be changed. The name of a [deleted](#delete-secret) secret can be used again, for a new and separate secret. Existing secrets with names that do not follow the rules can still be read, updated and deleted.

---

### Create Secret

**POST** `/api/secrets`

Create a new secret. An existing secret is never changed, even if two requests create the same name at the same time: one of them gets `409 Conflict`.

**Request Body:**

```json
{
  "name": "db-password",
  "value": "super-secret-password",
  "description": "Optional description",
  "tags": "production,backend"
}
```

- `name` (string): See [Secret Names](#secret-names)
- `value` (string): The value. It cannot be empty or only whitespace
- `description` (string, optional)
- `tags` (string, optional): Comma-separated tags

**Response:** `201 Created` with the address of the secret in the `Location` header

```json
{
  "id": "0f8fad5b-d9cb-469f-a165-70867728950e",
  "name": "db-password",
  "description": "Optional description",
  "value": "super-secret-password",
  "version": 1,
  "createdAt": "2026-03-15T10:30:00Z",
  "updatedAt": "2026-03-15T10:30:00Z",
  "createdBy": "john@example.com",
  "isDeleted": false,
  "tags": "production,backend"
}
```

**Errors:**

- `400 Bad Request`: The name or the value is not valid. The message says why
- `403 Forbidden`: User lacks write permission for this name. The answer is the same whether or not the secret exists
- `409 Conflict`: A secret with this name already exists. Nothing was changed
- `503 Service Unavailable`: The secret could not be recorded in the [audit log](#what-is-recorded), so it was not created

---

### Create or Update Secret

**PUT** `/api/secrets/{name}`

Update the secret with this name, or create it if it does not exist. An update replaces the value and increases the version number. The earlier value stays in the [version history](#get-secret-versions). To be sure that no existing secret is changed, use [POST](#create-secret).

**Path Parameters:**

- `name` (string): Secret name. A new secret must follow the rules for [Secret Names](#secret-names)

**Request Body:**

```json
{
  "value": "new-secret-value",
  "description": "Optional description",
  "tags": "production,backend"
}
```

In an update, a `description` or `tags` that is omitted or `null` keeps its stored value.

**Response:** `200 OK` after an update, or `201 Created` for a new secret. The body is the same as for [Create Secret](#create-secret).

After an update by a user without read permission, the body has only `name`, `value`, `version`, `updatedAt`, and the `description` and `tags` that the request sent.

**Errors:**

- `400 Bad Request`: The value is not valid, or the secret does not exist and the name is not valid. The message says why
- `403 Forbidden`: User lacks write permission. The answer is the same whether or not the secret exists
- `409 Conflict`: The secret was changed or created by another request at the same time. Nothing was changed
- `503 Service Unavailable`: The change could not be recorded in the [audit log](#what-is-recorded), so nothing was changed

---

### Delete Secret

**DELETE** `/api/secrets/{name}`

Soft-delete a secret (marks as inactive). The encrypted values of all versions stay in the database, but they can no longer be listed or restored.

The name can be used again. That creates a new secret, which starts at version 1 and has nothing from the deleted one: no description, tags or versions.

**Path Parameters:**

- `name` (string): Secret name (URL-encoded)

**Response:** `204 No Content`

**Errors:**

- `404 Not Found`: Secret not found
- `403 Forbidden`: User lacks delete permission
- `409 Conflict`: The secret was changed by another request at the same time, so nothing was changed
- `503 Service Unavailable`: The change could not be recorded in the [audit log](#what-is-recorded), so nothing was changed

---

### Get Secret Versions

**GET** `/api/secrets/{name}/versions?pageNumber=1&pageSize=50`

List the versions of a secret, oldest first, in [pages](#pagination). The list never contains values. Every create, update and restore adds a version, and all versions are kept.

Values that were replaced before version history was added are not in the list: see [Upgrading: Version History](../deployment.md#upgrading-version-history).

**Parameters:**

- `name` (path, string): Secret name (URL-encoded)
- `pageNumber` (query, int): Page number (default: 1)
- `pageSize` (query, int): Items per page (default: 50, maximum: 200)

**Response:**

```json
{
  "items": [
    {
      "versionNumber": 1,
      "changeDescription": null,
      "createdAt": "2026-03-15T10:30:00Z",
      "createdBy": "john@example.com"
    },
    {
      "versionNumber": 2,
      "changeDescription": null,
      "createdAt": "2026-03-15T11:00:00Z",
      "createdBy": "john@example.com"
    },
    {
      "versionNumber": 3,
      "changeDescription": "Restored from version 1",
      "createdAt": "2026-03-15T12:00:00Z",
      "createdBy": "jane@example.com"
    }
  ],
  "pageNumber": 1,
  "pageSize": 50,
  "totalCount": 3,
  "totalPages": 1,
  "hasNextPage": false
}
```

- `changeDescription`: Set by a restore, otherwise `null`
- `createdBy`: The user who stored this version. `null` if that is not known
- A secret that does not exist, or is deleted, has an empty list with `totalCount` 0

The CLI shows every page, or one page with `--page-number` or `--page-size`. Use these for a history with more pages than the [rate limit](#rate-limiting) allows requests. With `--json`, every page together is a JSON array, and one page is an object as above:

```bash
keydral secret versions db-password
keydral secret versions db-password --page-number 3 --page-size 200
```

**Errors:**

- `403 Forbidden`: User lacks read permission

---

### Restore Secret Version

**POST** `/api/secrets/{name}/restore/{version}`

Make the value of an earlier version the current value. It is stored as a new version with the next number, so no version is changed and no number is used twice. The description and tags of the secret stay as they are. The request has no body.

The name and the version number refer to the secret that has the name when the request arrives. If the secret was deleted and its name used again after you listed the versions, the number belongs to the new secret.

**Path Parameters:**

- `name` (string): Secret name (URL-encoded)
- `version` (int): Number of the version whose value is restored

**Response:** `200 OK`. `version` is the number of the new version. The value and the other details of the secret are not included, because a user can have write permission without read permission.

```json
{
  "name": "db-password",
  "version": 3,
  "updatedAt": "2026-03-15T12:00:00Z"
}
```

With the CLI, for version 1:

```bash
keydral secret restore db-password 1
```

**Errors:**

- `403 Forbidden`: User lacks write permission. The answer is the same whether or not the secret or the version exists
- `404 Not Found`: The secret or the version was not found
- `409 Conflict`: The secret was changed by another request at the same time, so nothing was changed
- `500 Internal Server Error`: The version cannot be decrypted, for example because [another master key](../SETUP.md#master-key) protects it. Nothing was changed
- `503 Service Unavailable`: The change could not be recorded in the [audit log](#what-is-recorded), so nothing was changed

---

## 🛡️ Policy Endpoints (Admin Only)

Every policy endpoint returns `403 Forbidden` without the `secret-admin` role. A change that cannot be recorded in the [audit log](#what-is-recorded) is not made and returns `503 Service Unavailable`. An update or deletion returns `409 Conflict`, and changes nothing, if another request changed the policy at the same time.

### List Policies

**GET** `/api/policies?pageNumber=1&pageSize=50`

Lists all enabled RBAC policies. **Admin-only operation**.

**Response:**

```json
{
  "items": [
    {
      "id": "policy-123",
      "name": "team-a-read",
      "description": "Allow team A to read secrets",
      "principal": "group:team-a",
      "resourcePattern": "/secrets/team-a-*",
      "effect": "Allow",
      "actions": "secrets:read",
      "isEnabled": true,
      "createdAt": "2026-03-15T10:00:00Z"
    }
  ],
  "pageNumber": 1,
  "pageSize": 50,
  "totalCount": 1,
  "hasNextPage": false
}
```

---

### Create Policy

**POST** `/api/policies`

Create a new RBAC policy. **Admin-only operation**.

**Request Body:**

```json
{
  "name": "team-a-read",
  "description": "Allow team A to read secrets",
  "principal": "group:team-a",
  "resourcePattern": "/secrets/team-a-*",
  "effect": "Allow",
  "actions": "secrets:read",
  "isEnabled": true
}
```

**Response:**

```json
{
  "id": "policy-123",
  "name": "team-a-read",
  ...
}
```

**Errors:**

- `400 Bad Request`: A field does not follow the [policy rules](#policy-rules). The message names every problem.

---

### Update Policy

**PUT** `/api/policies/{id}`

Update a policy. **Admin-only operation**. Fields that are omitted or `null` keep their stored value. The resulting policy must follow the same rules as a new one; otherwise the request returns `400 Bad Request` and nothing changes.

There is one exception: `{"isEnabled": false}` disables any policy, even one with stored values that are no longer accepted. The request must not change another field. To enable the policy again, or to change it, correct it first.

---

### Policy Rules

A request is allowed when at least one enabled Allow matches the user, the secret and the action, and no enabled Deny does. **Any matching Deny wins over every Allow**, whatever their order or number. Without a matching Allow, access is denied. Lists, searches and their counts include only secrets the user may read.

| Field | Accepted values |
|---|---|
| `effect` | `Allow` or `Deny`, case-sensitive |
| `actions` | Comma-separated list of `secrets:read`, `secrets:write` and `secrets:delete`, or a wildcard such as `secrets:*`. Case is ignored |
| `resourcePattern` | `*` for everything, or a path that starts with `/secrets/<name>` or `/**`. `*` matches within one path level, `**` across levels. Case-sensitive, like secret names |
| `principal` | See below |

| Principal | Applies to |
|---|---|
| `*` | Every authenticated user |
| `user:<user id>` | The user with this ID: the token's `sub` claim, which is the ID that Keycloak shows for the user. Usernames do not work here, because they can change |
| `<user id>` | The same as `user:<user id>`. IDs of federated users (`f:<component id>:<external id>`) work in both forms. Write other IDs that contain a colon with the `user:` prefix |
| `role:<name>` | Users with this Keycloak realm role |
| `group:<name>` | Users with this value in the token's `groups` claim. A leading slash is ignored, so `group:team-a` and `group:/team-a` are the same. For a subgroup, write the whole path: `group:/parent/team-a` |

Names must match exactly, including case, and cannot contain wildcards. Any other prefix is rejected.

**Groups:** The included realm sends the user's groups with their full path. A realm that was created before this was added, or by hand, does not: see [Update an Existing Realm](../SETUP.md#update-an-existing-realm). Without the groups, `group:` policies match nobody, **including Deny policies**. In your own realm, add a Group Membership mapper with the claim name `groups` and **Full group path** on, so that groups with the same name under different parents stay distinct. Add it to the client or to a *default* client scope: with an *optional* scope, a client can choose to leave the groups out. Membership of a subgroup does not count as membership of its parent.

---

## 📋 Audit Log Endpoints

### What Is Recorded

Every request has one entry with the user, the action, the resource, the source address and the final status code. A refused or failed request has the result `FAILED`. Requests without a valid login have the actor `anonymous`.

| Request | `action` | `resourceType` |
|---|---|---|
| Read a secret value | `READ` | `Secret` |
| List the versions of a secret | `LIST_VERSIONS` | `Secret` |
| Create, update or delete a secret | `CREATE`, `UPDATE`, `DELETE`. A `PUT` is recorded as `CREATE` if the secret does not exist, and as `UPDATE` if access is denied | `Secret` |
| Restore a secret | `UPDATE`, with `"operation": "restore"`, the restored `version` and the `newVersion` in `metadata` | `Secret` |
| List or read policies | `READ` | `Policy` |
| Create, update or delete a policy | `CREATE`, `UPDATE`, `DELETE` | `Policy` |
| Everything else, such as lists, searches and requests that never reach an operation (`401`, `429`, invalid JSON) | From the HTTP method, or `FAILED_ACCESS` for status 400 and above | First part of the path after `/api`, such as `SECRETS` or `AUDIT-LOGS` |

- **Policy changes** have the old and new name, effect, principal, resource pattern, actions and enabled state in `metadata`. Updates also have `changedFields`. For a description, only the fact that it changed is recorded.
- **Secrets with the same name:** `resourceId` is the name of the secret. If the name of a deleted secret was used again, the entries of both secrets have the same `resourceId`. Use `secretId` to tell them apart, not the order of the entries. It is set for every successful read and change of a secret, and `null` for failed requests and version lists. It also becomes `null` if the row of the secret is removed from the database.
- **Secret values** and tokens are never recorded.
- **A second entry** is written only if a request ends in another way than its operation. If the client disconnects after a secret was updated, there is one entry for the update (`SUCCESS`) and one with status `499` (`FAILED`). Both have the same `requestId`. Status `499` means that the client disconnected before it had the whole response. If the `SUCCESS` entry of a read is stored but the database's confirmation is lost, the secret value is not returned, and there is a second entry with status `503`.
- **Source addresses** of IPv4 clients are stored as plain IPv4 (`192.0.2.1`, not `::ffff:192.0.2.1`).
- **Not recorded:** health endpoints, paths in `AuditLogging:IgnorePaths`, and requests rejected by the [per-IP limit](#per-ip-global-limit). `AuditLogging:Enabled` and `IgnorePaths` never turn off entries about secrets and policies.

**If the audit log is unavailable**, the API does not return secret values and does not change secrets or policies. Those requests return `503 Service Unavailable`. A change and its `SUCCESS` entry are saved in one transaction. Other requests still work, because they neither return secret values nor change anything, and an administrator may need them to find the cause: lists, searches, version history, reading policies and the audit log. Denied requests still return `403`. The missing entries are reported as errors in the application log (`Failed to save audit entry`). Saving an entry separately from a change is given up after 5 seconds. Before a refused request is answered, the API tries once more to record it, with status `503`. If that works, the audit log has a `FAILED` entry for the request.

### List Audit Logs

**GET** `/api/audit-logs?actor=john&action=READ&result=SUCCESS&pageNumber=1`

Query audit logs with filtering.

**Parameters:**

- `actor` (query, string): Filter by user
- `action` (query, string): Filter by action type (READ, LIST_VERSIONS, CREATE, UPDATE, DELETE, FAILED_ACCESS)
- `resource-id` (query, string): Filter by exact resource ID (`resourceId` is still accepted)
- `result` (query, string): Filter by result (SUCCESS, FAILED)
- `pageNumber` (query, int): Page number (default: 1)
- `pageSize` (query, int): Items per page (default: 50)

**Response:**

```json
{
  "items": [
    {
      "id": "log-123",
      "action": "READ",
      "actor": "john@example.com",
      "userId": "5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11",
      "resourceType": "Secret",
      "resourceId": "db-password",
      "resourceName": "db-password",
      "secretId": "0f8c2a51-6d3e-4b7a-9c14-7e5d2b9a4f60",
      "result": "SUCCESS",
      "statusCode": 200,
      "sourceIp": "192.168.1.100",
      "userAgent": "curl/7.68.0",
      "timestamp": "2026-03-15T10:30:00Z",
      "requestId": "0HNABCDEF1234:00000001",
      "metadata": null
    }
  ],
  "pageNumber": 1,
  "pageSize": 50,
  "totalCount": 100,
  "hasNextPage": true
}
```

---

### Search Audit Logs

**GET** `/api/audit-logs/search?actor=alice@example.com&action=CREATE&result=SUCCESS&from-date=2026-01-01&to-date=2026-01-31`

Search audit logs with full-text matching plus advanced filters.

**Parameters:**

- `q` (query, string): Full-text search term across actor, action, resource type, resource ID, resource name, and errors
- `actor` (query, string): Filter by actor
- `action` (query, string): Filter by action type
- `result` (query, string): Filter by result (SUCCESS, FAILED)
- `resource-type` (query, string): Filter by resource type
- `resource-id` (query, string): Filter by exact resource identifier
- `from-date` (query, date): Filter by timestamp lower bound
- `to-date` (query, date): Filter by timestamp upper bound
- `pageNumber` (query, int): Page number (default: 1)
- `pageSize` (query, int): Items per page (default: 50)

**Examples:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5001/api/audit-logs/search?action=CREATE&result=SUCCESS&resource-type=Secret"

keydral audit search --action CREATE --result SUCCESS --resource-type Secret
```

---

## 🔎 Query DSL

### Cross-Resource Search

**GET** `/api/search?q=name:"*password" AND tags:production AND action:CREATE`

Search secrets and audit logs together with a lightweight AND-based query DSL.

**Supported fields:**

| Field | Meaning |
|---|---|
| `name` | Secret name, supports `*` wildcards |
| `description` | Text contained in the secret description |
| `tags` | Secret tag filter |
| `created` | Secret created date range, e.g. `[2026-01-01 TO 2026-01-31]` |
| `updated` | Secret updated date range |
| `created-by` | Secret creator |
| `actor` | Audit actor |
| `action` | Audit action |
| `result` | Audit result |
| `resource-type` | Audit resource type |
| `resource-id` | Audit resource ID |
| `date` / `timestamp` | Audit date range |

**Example:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5001/api/search?q=name:%22*password%22%20AND%20tags:production%20AND%20action:CREATE"
```

The response contains paginated `secrets` and `auditLogs` sections. A query that only uses fields of one side leaves the other empty.

Audit fields require the `secret-admin` role (otherwise `403 Forbidden`). Unknown fields, empty values, repeated fields (except `tags`), invalid ranges or dates and unbalanced quotes return `400 Bad Request`. Quote a clause to search for text containing a colon.

---

### Get Audit Log

**GET** `/api/audit-logs/{id}`

Retrieve a specific audit log entry.

**Path Parameters:**

- `id` (string): Audit log ID

**Response:**

```json
{
  "id": "log-123",
  "action": "READ",
  "actor": "john@example.com",
  "userId": "5b1d7e0c-8f5a-4a57-9f0e-2f6f3f1f9f11",
  "resourceType": "Secret",
  "resourceId": "db-password",
  "resourceName": "db-password",
  "secretId": "0f8c2a51-6d3e-4b7a-9c14-7e5d2b9a4f60",
  "result": "SUCCESS",
  "statusCode": 200,
  "errorMessage": null,
  "sourceIp": "192.168.1.100",
  "userAgent": "curl/7.68.0",
  "timestamp": "2026-03-15T10:30:00Z",
  "requestId": "0HNABCDEF1234:00000001",
  "metadata": null
}
```

---

## Error Responses

### 400 Bad Request

Invalid input or malformed request

```json
{
  "type": "https://tools.ietf.org/html/rfc7231#section-6.5.1",
  "title": "Bad Request",
  "status": 400,
  "detail": "The request body is invalid"
}
```

### 401 Unauthorized

Missing or invalid authentication token

```json
{
  "type": "https://tools.ietf.org/html/rfc7235#section-3.1",
  "title": "Unauthorized",
  "status": 401,
  "detail": "Token not provided or expired"
}
```

### 403 Forbidden

User lacks permission for the resource. The response has no body.

### 404 Not Found

Resource not found

```json
{
  "type": "https://tools.ietf.org/html/rfc7231#section-6.5.4",
  "title": "Not Found",
  "status": 404,
  "detail": "Secret 'db-password' not found"
}
```

### 409 Conflict

Another request changed the same secret or policy after this request had loaded it. Nothing was saved, and the API does not try again. Get the current state, and repeat the request if it is still needed. The audit log has a `FAILED` entry with status 409. The body is a JSON string:

```json
"Changed by another request at the same time. Nothing was saved."
```

### 500 Internal Server Error

Server error

```json
{
  "type": "https://tools.ietf.org/html/rfc7231#section-6.6.1",
  "title": "Internal Server Error",
  "status": 500,
  "detail": "An unexpected error occurred"
}
```

### 503 Service Unavailable

The request returns a secret value or changes something, and could not be recorded in the [audit log](#what-is-recorded)

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.4",
  "title": "Audit log unavailable",
  "status": 503,
  "detail": "The request was not carried out, because it could not be recorded in the audit log. Try again later."
}
```

---

## Rate Limiting

The API enforces rate limits at two levels to ensure stability and prevent abuse.

### Per-IP Global Limit

Every IP address is limited to **1000 requests per minute** across all endpoints. This is the primary DDoS/noisy-neighbour mitigation layer. For IPv6, all addresses in the same /64 network share one limit. NAT64 addresses (`64:ff9b::/96`) are the exception: each has its own limit.

The limit is applied before authentication and audit logging, so requests that fail authentication count towards it. Each request counts once. A plain HTTP request that is redirected to HTTPS also counts, so the redirected request and its follow-up count as two. Health endpoints (`/health`, `/alive`) are included.

Requests rejected by this limit are not written to the audit log. The API counts them and writes a summary to the application log at most once a minute, and once more at shutdown. The summary has the total number of rejected requests and up to ten source addresses with their counts.

The source address is the address of the network connection, and `X-Forwarded-For` is ignored. Behind a reverse proxy or ingress, all clients then share the proxy's address and therefore one limit. To give each client its own limit, list the proxies (see below).

Trusted source IPs (internal services, monitoring agents) can be whitelisted in `appsettings.json`:

```json
"RateLimiting": {
  "WhitelistedIPs": ["10.0.0.1", "192.168.1.50"]
}
```

Each entry is one complete IPv4 or IPv6 address and whitelists only that address, not its /64 network. IPv4 entries also match when the server reports the client as `::ffff:10.0.0.1`. The API does not start if an entry is not a valid address.

#### Trusted proxies

If the API runs behind a reverse proxy, list the proxy's own addresses. Entries are single addresses or CIDR networks. The list is empty by default.

```json
"ReverseProxy": {
  "TrustedProxies": ["10.0.0.5", "10.0.1.0/28"]
}
```

- For requests from a listed proxy, the API takes the client address from `X-Forwarded-For`. The per-IP limit, `WhitelistedIPs` and the audit log's source address all use it. The header is ignored for all other senders.
- The header is read from right to left. The first address that is not a listed proxy is the client, and values to the left of it are ignored. If there are several proxies in a row, list all of them.
- The proxy must append the address of its client to the header or overwrite the header. It must not pass it on unchanged.
- List only proxies. Any machine in a listed network can choose the client address that the API sees.
- The API does not start if an entry is invalid or covers all addresses (`/0`).
- `ASPNETCORE_FORWARDEDHEADERS_ENABLED` does not make the API trust `X-Forwarded-For`. Only this list does.

### Per-User Per-Endpoint Limits

After authentication, requests are additionally limited per user per endpoint group:

| Endpoint Group | Limit |
|---|---|
| `GET /api/secrets` | 100 requests / minute |
| `POST /api/secrets`, `PUT`, `DELETE`, `restore` | 10 requests / minute |
| `GET /api/audit-logs` | 50 requests / minute |
| `GET /health` | No per-user limit (only global per-IP) |

Requests that fail authentication return `401` and are only subject to the per-IP limit.

### Rate Limit Response Headers

Responses to authenticated requests on a rate-limited endpoint include the headers below. They describe the per-user quota, so `401` responses and `429` responses from the per-IP limit do not have them.

| Header | Description |
|---|---|
| `X-RateLimit-Limit` | Maximum requests allowed per window |
| `X-RateLimit-Remaining` | Permits remaining in the current window |
| `X-RateLimit-Reset` | Unix timestamp when the window resets |

When a request is rejected (HTTP **429 Too Many Requests**):

| Header | Description |
|---|---|
| `Retry-After` | Seconds to wait before retrying |

### 429 Too Many Requests

```json
{
  "type": "https://tools.ietf.org/html/rfc6585#section-4",
  "title": "Too Many Requests",
  "status": 429,
  "detail": "Rate limit exceeded. Please try again later."
}
```

### Configuration (`appsettings.json`)

```json
"RateLimiting": {
  "Enabled": true,
  "WhitelistedIPs": [],
  "PerIp": {
    "PermitLimit": 1000,
    "WindowSeconds": 60
  },
  "SecretsGet": {
    "PermitLimit": 100,
    "WindowSeconds": 60
  },
  "SecretsPost": {
    "PermitLimit": 10,
    "WindowSeconds": 60
  },
  "AuditLogsGet": {
    "PermitLimit": 50,
    "WindowSeconds": 60
  }
}
```

All limits use a **6-segment sliding window** (replenished every 10 seconds) for smooth rate distribution.

---

## Pagination

List endpoints return their results in pages:

```json
{
  "items": [...],
  "pageNumber": 2,
  "pageSize": 50,
  "totalCount": 127,
  "hasNextPage": true
}
```

Use `pageNumber` and `pageSize` to navigate results. `pageSize` is capped at 200.

---

## Swagger/OpenAPI

Interactive API documentation available at:

- **Development**: `http://localhost:5001/swagger`
- **Production**: `https://keydral.your-domain.com/swagger`

---

## Examples

### cURL

**List secrets:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  http://localhost:5001/api/secrets
```

**Get secret:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  http://localhost:5001/api/secrets/db-password
```

**Create or update a secret:**

```bash
curl -X PUT \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"value":"secret123","description":"My secret"}' \
  http://localhost:5001/api/secrets/my-secret
```

**Search secrets:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5001/api/secrets/search?q=postgres&tags=production"
```

**Search audit logs:**

```bash
curl -H "Authorization: Bearer $TOKEN" \
  "http://localhost:5001/api/audit-logs/search?action=CREATE&result=SUCCESS"
```

### JavaScript/Node.js

```javascript
const token = process.env.KEYDRAL_TOKEN;

const response = await fetch("http://localhost:5001/api/secrets", {
  headers: {
    Authorization: `Bearer ${token}`,
  },
});

const secrets = await response.json();
console.log(secrets);
```

### Python

```python
import requests

token = os.environ['KEYDRAL_TOKEN']
headers = {'Authorization': f'Bearer {token}'}

response = requests.get(
  'http://localhost:5001/api/secrets',
  headers=headers
)

secrets = response.json()
print(secrets)
```

---

## Support

For issues, questions, or suggestions, please:

1. Check the [Architecture Documentation](../architecture/)
2. Review [Deployment Guide](../deployment.md)
3. Check existing [GitHub Issues](https://github.com/LittleAndi/keydral/issues)
4. Create a new issue with detailed description
