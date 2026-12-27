# Keydral Setup Guide

## Local Development Setup

This guide walks you through setting up Keydral for local development on Windows, macOS, or Linux.

There are three supported approaches:

- **[Aspire Orchestration](#option-a-aspire-orchestration-recommended)** — fully automated service orchestration via .NET Aspire (recommended)
- **[Dev Container](#option-b-dev-container)** — zero-config, fully isolated environment inside VS Code
- **[Manual setup](#option-c-manual-setup)** — run infrastructure locally via Docker Compose and the API with the .NET SDK

---

## Option A: Aspire Orchestration (Recommended)

.NET Aspire automatically orchestrates PostgreSQL, Keycloak, and the Keydral API as managed services. The only manual step is creating a master key file. This is the fastest and most integrated way to develop locally.

### Prerequisites

- **Podman** (v5.0+) with [Podman Desktop](https://podman.io/podman-desktop/) (recommended) — or **Docker** (v20.0+) - [Download](https://docs.docker.com/get-docker/)
- **.NET SDK 10.0** - [Download](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Git**

### Steps

1. Clone the repository:

   ```bash
   git clone https://github.com/LittleAndi/keydral.git
   cd keydral
   ```

2. Create a master key file. The API encrypts secrets with it. Keep it outside the repository and never commit it.

   Run the command for your system in [Generate New Master Key](#generate-new-master-key), and then set the path to the file:

   ```bash
   export Encryption__MasterKeyFilePath="$HOME/.keydral/master.key"   # macOS / Linux
   ```

   ```powershell
   $env:Encryption__MasterKeyFilePath = "$HOME/.keydral/master.key"   # PowerShell 7 on Windows
   ```

   Create the file once, and set the variable in every terminal you start Aspire from. If you lose the key, secrets encrypted with it can't be recovered. The API starts and reports healthy without a key file, but storing or reading a secret then fails.

3. Trust the .NET development certificate (once per machine). The API and Keycloak use it for HTTPS:

   ```bash
   dotnet dev-certs https --trust
   ```

4. Start Aspire orchestration:

   ```bash
   cd src/Keydral.AppHost
   dotnet run
   ```

   The Aspire CLI doesn't have to be installed: the first run downloads the matching version from nuget.org. If Aspire picks the wrong container runtime, set `ASPIRE_CONTAINER_RUNTIME` to `podman` or `docker`.

5. Wait for services to be ready (30-60 seconds, longer the first time):
   - **Aspire Dashboard** at `http://localhost:15023`. Use the login link printed in the terminal.
   - **Keydral API** at `https://localhost:5001`
   - **Keycloak admin console** at `https://localhost:8080/admin` (`http://` if the development certificate isn't trusted)

### What's Included

- PostgreSQL 18 (automatic connection string injection)
- Keycloak 26 with pre-imported `keydral` realm
- Keydral API with automatic database migrations
- .NET 10 SDK
- Service discovery and health checks (via ServiceDefaults)

### Forwarded Ports

| Port  | Service          |
| ----- | ---------------- |
| 5001  | Keydral API      |
| 8080  | Keycloak         |
| 15023 | Aspire Dashboard |

PostgreSQL gets a random port, shown in the dashboard.

### Verify Setup

```bash
# Check API health
curl https://localhost:5001/health
# Response: {"status":"healthy"}
```

The Keycloak admin user is `admin`. Aspire generates its password: open the `keycloak` resource in the dashboard and look at `KC_BOOTSTRAP_ADMIN_PASSWORD`.

### Browse the API

Open `https://localhost:5001/scalar/v1` for the interactive API reference. The OpenAPI document is at `https://localhost:5001/openapi/v1.json`.

### Configure Keycloak (if needed)

The `keydral` realm is automatically imported with pre-configured:

- **Clients**: `keydral-api` (bearer-only), `keydral-cli` (device flow)
- **Roles**: `secret-reader`, `secret-writer`, `secret-admin`
- **Users**: none. See [First User, Roles and Policies](#first-user-roles-and-policies)

The realm file [src/Keydral.AppHost/realm/keydral-realm.json](../src/Keydral.AppHost/realm/keydral-realm.json) is only imported when the realm doesn't exist yet. Changes to the file do not reach an existing `keydral-keycloak-data` volume. If your volume is from an older version, see [Update an Existing Realm](#update-an-existing-realm).

### Stop Services

```bash
# Press Ctrl+C in the terminal running 'dotnet run'
# The containers are removed. Data stays in the volumes
# keydral-postgres-data and keydral-keycloak-data.
```

### Troubleshooting Aspire

**Services fail to start:**

```bash
# Check Docker is running
docker ps

# Restart Aspire
# Press Ctrl+C, then run 'dotnet run' again
```

**PostgreSQL exits after an update ("there appears to be PostgreSQL data in"):**

Aspire 17 runs PostgreSQL 18, which can't open a volume created by version 17. If you need the data, first export it with `pg_dump` from a `postgres:17.6` container that uses the old volume. Then delete the volume and start Aspire again:

```bash
# Deletes all local Keydral data. Use docker instead of podman if needed
podman volume rm keydral-postgres-data
```

**Port conflicts:**

```bash
# If port 5001 (API) is already in use, change it:
# Edit src/Keydral.API/Properties/launchSettings.json
# Change applicationUrl port from 5001 to another (e.g., 5002)
```

**Keycloak not responding:**

```bash
# Keycloak takes 30-60 seconds to start. Check the Aspire Dashboard at http://localhost:15023
# Wait for Keycloak health to show "Healthy"
```

---

## Option B: Dev Container

An alternative lightweight option: the dev container spins up the full environment (app, PostgreSQL, Keycloak) automatically using VS Code Dev Containers. No local .NET SDK or PostgreSQL installation needed on your host machine.

### Prerequisites

- **Podman** (v5.0+) with [Podman Desktop](https://podman.io/podman-desktop/) (recommended) — or **Docker** (v20.0+) - [Download](https://docs.docker.com/get-docker/)
- **VS Code** with the [Dev Containers extension](https://marketplace.visualstudio.com/items?itemName=ms-vscode-remote.remote-containers)
- **Git**

### Steps

1. Clone the repository:

   ```bash
   git clone https://github.com/LittleAndi/keydral.git
   cd keydral
   ```

2. Open the folder in VS Code:

   ```bash
   code .
   ```

3. When prompted _"Reopen in Container"_, click it — or open the command palette (`Ctrl+Shift+P` / `Cmd+Shift+P`) and run **Dev Containers: Reopen in Container**.

4. VS Code will build the container and install dependencies automatically (`dotnet restore` runs on creation).

### Forwarded Ports

| Port | Service     |
| ---- | ----------- |
| 5001 | Keydral API |
| 5432 | PostgreSQL  |
| 8080 | Keycloak    |

### What's Included

- .NET 10 SDK
- C# and C# Dev Kit VS Code extensions pre-installed
- PostgreSQL 16 and Keycloak 24 as service containers
- Environment variables pre-configured to connect API → PostgreSQL and Keycloak

### Run the API (inside the container)

```bash
cd src/Keydral.API
dotnet run
# API available at http://localhost:5001
```

To apply database migrations:

```bash
cd src/Keydral.API
dotnet ef database update
```

Keycloak admin console is available at `http://localhost:8080/admin` (admin / admin).

Continue from [Step 4: Configure Keycloak](#step-4-configure-keycloak) to finish setup.

---

## Option C: Manual Setup

For maximum control: run container infrastructure locally via Docker Compose (or Podman Compose) and the API using the .NET SDK directly. This approach gives you explicit control over each component.

### Prerequisites

- **Podman** (v5.0+) with `podman-compose` (recommended) — or **Docker** (v20.0+) - [Download](https://docs.docker.com/get-docker/)
  - For Podman: `podman run -it --rm --volume /run/podman/podman.sock:/run/podman/podman.sock ghcr.io/containers/podman-compose`
- **.NET SDK 10.0** - [Download](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Node.js 18+** (optional) - For frontend development
- **Git** - For cloning the repository
- **Command-line tools**: `curl`, `jq` (for API testing)

### Verify Installation

```bash
# Check Podman (or Docker)
podman --version
# Podman version 5.0.x or later
# (or 'docker --version' for Docker 20.10.x or later)

# Check .NET
dotnet --version
# 10.0.x or later

# Check Git
git --version
# git version 2.x or later
```

---

## Step 1: Clone the Repository

```bash
git clone https://github.com/LittleAndi/keydral.git
cd keydral
```

---

## Step 2: Start Infrastructure

Keydral requires PostgreSQL and Keycloak running via Docker Compose.

### Start Services

```bash
# From the keydral root directory
# Using Podman (recommended):
podman-compose up -d

# Or using Docker:
# docker-compose up -d

# Verify services are running
podman-compose ps
# (or 'docker-compose ps' if using Docker)
```

You should see:

- `keydral-postgres` (port 5432)
- `keydral-keycloak` (port 8080)

### Wait for Startup

Services take 30-60 seconds to start:

```bash
# Watch logs (Ctrl+C to exit)
podman-compose logs -f
# (or 'docker-compose logs -f' if using Docker)

# Check Keycloak readiness
curl -s http://localhost:8080/health | jq '.status'
# Should return: "UP"

# Check PostgreSQL readiness
podman-compose exec postgres pg_isready -U keydral_user -d keydral_dev
# (or 'docker-compose exec postgres ...' if using Docker)
# Should return: "accepting connections"
```

---

## Step 3: Database Setup

### Run EF Core Migrations

```bash
cd src/Keydral.API

# The database in docker-compose.yml. The API and dotnet ef both use this setting in Development.
# The environment variable Database__ConnectionString overrides it. Aspire and the Dev Container set their own
dotnet user-secrets set "Database:ConnectionString" "Host=localhost;Database=keydral;Username=keydral;Password=keydral_dev_password"

# Apply pending migrations
dotnet ef database update

# Verify tables created
dotnet ef dbcontext info
```

Expected output:

```
Provider: Npgsql.EntityFrameworkCore.PostgreSQL
Database: keydral_dev
Connections strings: Host=localhost;Port=5432;Database=keydral_dev;...
```

### Seed Initial Data (Optional)

```bash
# Run seed script if exists
# Currently no automated seeding; manual creation via API/CLI recommended
```

---

## Step 4: Configure Keycloak

Keycloak runs at `http://localhost:8080`. Initial setup:

### Access Keycloak Admin Console

1. Navigate to: `http://localhost:8080/admin`
2. Login with:
   - **Username**: `admin`
   - **Password**: `admin` (default, change in production!)

### Create Keydral Client

1. Navigate to **Clients** → **Create**
2. **Client ID**: `keydral-api`
3. **Client Protocol**: `openid-connect`
4. **Root URL**: `http://localhost:5001`
5. Click **Save**

### Configure Client Settings

1. **Settings** tab:
   - **Access Type**: `confidential`
   - **Valid Redirect URIs**: `http://localhost:5001/swagger/oauth2-redirect.html`, `http://localhost:5001/callback`
   - **Web Origins**: `http://localhost:5001`
2. Click **Save**

### Get Client Credentials

1. Navigate to **Credentials** tab
2. Copy **Client Secret**
3. Update `appsettings.Development.json`:

```json
{
  "Keycloak": {
    "Url": "http://localhost:8080",
    "Realm": "master",
    "ClientId": "keydral-api",
    "ClientSecret": "YOUR_CLIENT_SECRET_HERE"
  }
}
```

### Create Test Users

1. Navigate to **Users** → **Add User**
2. Create user: `john` (email: `john@example.com`)
3. Set password (non-temporary)
4. Repeat for additional test users

### Create Test Roles

1. Navigate to **Roles** → **Create**
2. Create roles:
   - `keydral-admin` - Full access
   - `keydral-user` - Read/write secrets
   - `keydral-viewer` - Read-only secrets

3. Assign roles to users:
   - Users tab → Select user → Role Mappings → Assign roles

---

## Step 5: Build & Run API

### Restore Dependencies

```bash
cd src/Keydral.API
dotnet restore
```

### Run API Server

Create a master key file first, and point `Encryption__MasterKeyFilePath` at it: see [Generate New Master Key](#generate-new-master-key).

```bash
# From Keydral.API directory
dotnet run

# Or with hot-reload during development
dotnet watch run
```

Expected output:

```
info: Microsoft.Hosting.Lifetime[14]
      Now listening on: http://localhost:5001
info: Microsoft.Hosting.Lifetime[0]
      Application started. Press Ctrl+C to quit.
```

### Test API Health

```bash
curl http://localhost:5001/health
# Response: {"status":"healthy"}
```

---

## Step 6: Access Swagger UI

Interactive API documentation:

1. Navigate to: `http://localhost:5001/swagger`
2. Click **Authorize** button
3. Enter Keycloak credentials to get OAuth token
4. Try API endpoints from the UI

---

## Step 7: Build & Run CLI

### Build CLI Tool

```bash
cd src/Keydral.CLI
dotnet build -c Release

# On Windows:
# CLI executable: bin/Release/net10.0/Keydral.CLI.exe

# On MacOS/Linux:
# CLI executable: bin/Release/net10.0/Keydral.CLI
```

### Test CLI

```bash
# Show help
dotnet run -- --help

# Login
keydral login

# List secrets
keydral secret list

# Get secret
keydral secret get db-password

# Create or update secret
keydral secret set api-key "my-secret-value"

# List the versions of a secret, without values
keydral secret versions api-key

# Make the value of version 1 current again, as a new version
keydral secret restore api-key 1

# Log out
keydral logout
```

### Where the CLI Stores Your Login

The CLI keeps its settings and your login tokens in one file:

| System  | File                                                  |
| ------- | ----------------------------------------------------- |
| Linux   | `~/.config/keydral/config.json`                       |
| macOS   | `~/Library/Application Support/keydral/config.json`   |
| Windows | `%APPDATA%\keydral\config.json`                       |

On Linux, `XDG_CONFIG_HOME` replaces `~/.config` when it is set.

Only your user can read the file. On Linux and macOS it has mode `0600`, and the CLI creates the directory with mode `0700`. On Windows, SYSTEM and administrators also have access. An existing file with wider permissions is corrected the next time the CLI writes it, and when you log out. If the file is a symbolic link, the CLI updates the file it points to. Some file systems don't support these permissions. The CLI then stores the login anyway, and `keydral login` shows a warning.

The CLI also keeps an empty file named `config.json.lock` in the same directory, so that two commands don't change the configuration at the same time. It is safe to delete when no command is running.

**Linux without `~/.config`:** if that directory did not exist, an older CLI version may have stored your login in `keydral/config.json` under the directory where you ran the CLI. `keydral logout` does not find that file. Delete it if you have one.

The file also records which Keycloak server and realm issued your tokens. The CLI sends the refresh token only to that server, and the access token only to the API in `api_url`. If you change `keycloak_url` or `realm`, the CLI stops using the stored tokens and you have to log in again. The old session then stays active in Keycloak until it expires, so log out before you change the settings.

Older CLI versions did not record the server. For such a login, the CLI compares the issuer in the access token with the configured server. If they match, everything works as usual. If they don't, for example because Keycloak uses another address behind a proxy, log in again.

When you log in again, the CLI ends your previous session in Keycloak. If you logged in from the same browser session, Keycloak continues the existing session instead, and it stays active until you log out.

### Log Out

`keydral logout` removes the tokens and your user name from the file and keeps the other settings. It then revokes the refresh token, which ends the CLI's session in Keycloak.

| Result                                          | Exit code | What it means                                                                                                   |
| ----------------------------------------------- | --------- | --------------------------------------------------------------------------------------------------------------- |
| Logged out                                      | 0         | The tokens are removed and the session has ended.                                                               |
| Logged out, with a warning about the session    | 0         | The tokens are removed, but Keycloak did not confirm. An administrator can end the session in the admin console. |
| Not logged in                                   | 0         | There was nothing to remove.                                                                                    |
| Logout failed                                   | 1         | The file could not be read or updated. The message says why.                                                    |

An access token that was already issued can stay valid until it expires, because the API checks tokens without asking Keycloak. Keycloak's default lifetime is five minutes.

---

## Step 8: Run Tests

### Unit Tests

```bash
# From project root
dotnet test

# Run specific test file
dotnet test tests/Keydral.Encryption.Tests/Keydral.Encryption.Tests.csproj

# Run with coverage
dotnet test /p:CollectCoverage=true
```

### PostgreSQL Tests

Some tests need a PostgreSQL server and are reported as skipped without one. Set `KEYDRAL_TEST_POSTGRES` to the connection string of a user that may create databases. Each test creates its own database and deletes it afterwards. CI always runs them.

```bash
export KEYDRAL_TEST_POSTGRES="Host=localhost;Port=5432;Username=<user>;Password=<password>;Database=postgres"
dotnet test tests/Keydral.API.Tests/Keydral.API.Tests.csproj --filter "FullyQualifiedName~PostgreSql"
```

### Integration Tests

```bash
# Requires API running (from Step 5)
dotnet test tests/Keydral.API.Tests/Keydral.API.Tests.csproj
```

---

## First User, Roles and Policies

The realm has no users, and Keydral has no policies. Until you add both, nobody can log in or use a secret.

### Create the First User

1. Open the Keycloak admin console and switch to the `keydral` realm.
2. **Users** → **Create new user**. Fill in username, email, first name and last name, or Keycloak asks for the missing ones at the first login.
3. **Credentials** tab → **Set password**. Leave **Temporary** on if somebody else will use the account.
4. **Role mapping** tab → **Assign role** → **Realm roles** → `secret-admin`.

### What the Roles Do

| Role | Gives access to |
| ---- | --------------- |
| `secret-admin` | Policies and the audit log. **Not** secrets |
| `secret-reader`, `secret-writer` | Nothing until a policy names them |

Access to secrets comes only from policies, for administrators too. A policy can apply to a role, a group, a user ID or everyone. See [Policy rules](api/README.md#policy-rules).

### Log In

The CLI must use the same Keycloak address as the API, including `http` or `https`. Its default is `https://localhost:8080`, which matches Aspire with a trusted development certificate.

If Keycloak uses another address, set `keycloak_url` in the [CLI configuration file](#where-the-cli-stores-your-login) before you log in. Create the file if it doesn't exist. Use `http` only for local development, when HTTPS is turned off in the local stack. That is the case with Aspire when the development certificate isn't trusted, and with the Dev Container and the manual setup:

```json
{ "keycloak_url": "http://localhost:8080" }
```

The CLI never switches between `https` and `http` by itself. It stores the address when you log in, so a file from an older CLI version can contain the old default, `http://localhost:8080`. If `keydral login` can't reach Keycloak, change `keycloak_url` in that file to `https://localhost:8080`.

Then run `keydral login`, open the address it shows, enter the code and approve the login. If the CLI also shows an address that contains the code, you can open that one instead. Password login is turned off for the CLI's client.

### Create the First Policies

Policies are managed through the API by a user with `secret-admin`. This example lets everyone with the role `secret-writer` use all secrets. The token is the one that `keydral login` stored. It is valid for five minutes, and any CLI command that contacts the API renews it.

Linux (on macOS, change the path to the configuration file):

```bash
TOKEN=$(jq -r .access_token ~/.config/keydral/config.json)
curl -X POST https://localhost:5001/api/policies \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"name":"writers","principal":"role:secret-writer","resourcePattern":"/secrets/**","effect":"Allow","actions":"secrets:*","isEnabled":true}'
```

PowerShell 7 on Windows:

```powershell
$token = (Get-Content "$env:APPDATA/keydral/config.json" | ConvertFrom-Json).access_token
$policy = @{ name = "writers"; principal = "role:secret-writer"; resourcePattern = "/secrets/**"; effect = "Allow"; actions = "secrets:*"; isEnabled = $true }
Invoke-RestMethod https://localhost:5001/api/policies -Method Post -Headers @{ Authorization = "Bearer $token" } -ContentType application/json -Body ($policy | ConvertTo-Json)
```

Then assign `secret-writer` to the users who need it. New roles and groups apply from the user's next access token, within five minutes or after a new login.

---

## Update an Existing Realm

Keycloak does not import a realm that already exists. If yours was created from an older version of the realm file, or by hand, change it in the admin console. Without the first step, the API answers `401` to every request.

**Review your policies first.** `group:` policies that matched nobody start to apply when you add the groups mapper in step 2, both Allow and Deny.

In the `keydral` realm, open **Clients** → `keydral-cli`:

1. **Client scopes** tab → `keydral-cli-dedicated` → **Add mapper** (or **Configure a new mapper**) → **By configuration** → **Audience**:
   - **Name**: `keydral-api audience`
   - **Included Client Audience**: `keydral-api`
   - **Add to ID token**: off
   - **Add to access token**: on
2. In the same place, add a **Group Membership** mapper:
   - **Name**: `groups`
   - **Token Claim Name**: `groups`
   - **Full group path**: on
   - **Add to ID token**: off
   - **Add to access token**: on
   - **Add to userinfo**: off
3. **Client scopes** tab: remove the optional scope `microprofile-jwt`. It would add the user's role names to the `groups` claim. The CLI uses none of the optional scopes, so you can remove them all, as the realm file does. Keep the default scopes.
4. **Settings** tab → **Capability config**: turn **Direct access grants** off and keep **OAuth 2.0 Device Authorization Grant** on. Save.

Then log in again with `keydral login`.

---

## Configuration Files

### Encryption Configuration

The `Encryption` section in `appsettings.json` controls envelope encryption behaviour. The authoritative schema is:

```json
{
  "Encryption": {
    "Algorithm": "AES-256-GCM",
    "Provider": "file",
    "MasterKeyFilePath": "/path/to/masterkey.txt",
    "SecureWipeEnabled": true
  }
}
```

| Field | Type | Default | Description |
| ----- | ---- | ------- | ----------- |
| `Algorithm` | `string` | `"AES-256-GCM"` | Encryption algorithm. **Only `"AES-256-GCM"` is supported.** Setting any other value causes an `InvalidOperationException` **at startup** during service registration. |
| `Provider` | `string` | `"file"` | Master key provider. Valid values: `"file"` (local file), `"kubernetes"` (Kubernetes Secret). |
| `MasterKeyFilePath` | `string` | *(none)* | Path to the base64-encoded master key file. **Required** when `Provider` is `"file"`. |
| `SecureWipeEnabled` | `bool` | `true` | When `true`, key material is overwritten with random bytes before zeroing (slower, more secure). When `false`, only a cryptographic zero-wipe is performed. |

> **Important:** Setting `Algorithm` to any value other than `"AES-256-GCM"` — for example `"AES-128-GCM"` or `"ChaCha20"` — will cause Keydral to throw a clear `InvalidOperationException` **at startup** during service registration. No other algorithms are implemented or planned.

### Master Key

The API encrypts each secret value with its own random data key, and encrypts that data key with the master key. Both encryptions are tied to the ID of the secret, its exact name, its version number and the ID of the master key. A secret cannot be renamed today. Changing the name in the database makes the value unreadable, so a future rename has to encrypt the value again.

This detects some changes made directly in the database, but not all:

- **Detected,** so that reading fails: values, data keys or names moved between secrets, and an older value put back without its version number.
- **Not detected:** a complete older state of the same secret (the encrypted fields together with `CurrentVersion`), a deleted row, changes to other columns such as `Description`, `Tags`, `CreatedBy` and `IsDeleted`, and changes to policies. Setting `IsDeleted` back to false makes a deleted secret readable again. If another secret uses the name, the database rejects that, unless the other secret is marked as deleted first. The name then returns the value of the older secret.

Restrict write access to the database for this reason.

**The `EncryptionKeys` table lists the master keys that have protected a secret.** It holds IDs and metadata, never keys. The API adds a row in the same transaction as the first secret that uses a master key. The encrypted data keys are stored with the secrets and their versions.

**The ID of a master key is calculated from the key** with a one-way function (HMAC-SHA256). The same key has the same ID in every installation, and another key has another ID. The ID does not reveal the key and can be logged. To see which master key protects each secret:

```sql
SELECT s."Name", s."CurrentVersion", s."EncryptionKeyId" AS "MasterKeyId", k."CreatedAt" AS "KeyFirstUsed"
FROM "Secrets" s
LEFT JOIN "EncryptionKeys" k ON k."Id" = s."EncryptionKeyId"
WHERE NOT s."IsDeleted"
ORDER BY s."Name";
```

**If the master key is lost, the secrets it protects are lost.** Nothing in the database can recover them. Keep a backup of the key, separate from the database backups.

**If the master key is replaced,** the API uses the new key after a restart. All API instances must use the same key. Rotation is not supported yet ([#2](https://github.com/LittleAndi/keydral/issues/2)), so existing secrets are not converted:

- Reading a secret that another master key protects returns `500`, and the audit log has a `FAILED` entry. The application log names both keys: `The value was encrypted with master key <ID>, but the loaded master key is <ID>`.
- Put the earlier key back and restart the API to read those secrets again.
- Updating a secret stores the new value with the new key. The earlier value is not needed for that.
- Earlier versions of a secret stay encrypted with the key that was in use when they were stored. Restoring one of them returns `500` unless that key is loaded, so keep a backup of every master key whose versions you may need.

### appsettings.Development.json

Located at `src/Keydral.API/appsettings.Development.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information"
    }
  },
  "Keycloak": {
    "Url": "http://localhost:8080",
    "Realm": "master",
    "ClientId": "keydral-api",
    "ClientSecret": "YOUR_SECRET"
  },
  "Database": {
    "ConnectionString": "Host=localhost;Database=keydral;Username=<user>;Password=<password>"
  },
  "Serilog": {
    "MinimumLevel": "Debug",
    "WriteTo": [
      {
        "Name": "Console"
      },
      {
        "Name": "File",
        "Args": {
          "path": "logs/keydral-.txt",
          "rollingInterval": "Day"
        }
      }
    ]
  }
}
```

---

## Environment Variables

Optional environment variable overrides:

```bash
# PostgreSQL
export POSTGRES_PASSWORD=keydral_password
export KEYDRAL_DB_PASSWORD=keydral_password

# Keycloak
export KEYCLOAK_ADMIN_PASSWORD=admin

# Keydral API
export ASPNETCORE_ENVIRONMENT=Development
export Encryption__MasterKeyFilePath=/path/to/master.key
```

---

## Troubleshooting

### Issue: Cannot connect to PostgreSQL

```bash
# Check if container is running
podman-compose ps
# (or 'docker-compose ps' if using Docker)

# Restart PostgreSQL
podman-compose restart postgres
# (or 'docker-compose restart postgres' if using Docker)

# Check logs
podman-compose logs postgres
# (or 'docker-compose logs postgres' if using Docker)
```

> **Dev Container**: The `postgres` service is a sidecar container. Verify it is healthy with
> `podman inspect keydral-devcontainer-postgres-1 | grep Status` (or `docker inspect` if using Docker).

### Issue: Keycloak not responding

```bash
# Check if container is running
podman-compose ps keycloak
# (or 'docker-compose ps keycloak' if using Docker)

# Restart Keycloak
podman-compose restart keycloak
# (or 'docker-compose restart keycloak' if using Docker)

# Wait 30+ seconds for startup
```

> **Dev Container**: Keycloak may take up to 60 seconds to become ready after the container starts.
> Check **Ports** view in VS Code to confirm port 8080 is forwarded before accessing the admin console.

### Issue: Dev Container fails to build

```bash
# Rebuild from scratch (clears cached layers)
# Command palette → Dev Containers: Rebuild Container

# Or from the terminal
podman-compose -f .devcontainer/podman-compose.devcontainer.yml down -v
# (or 'docker-compose -f .devcontainer/docker-compose.devcontainer.yml down -v' if using Docker)
# Then reopen in container
```

### Issue: JWT Token validation fails

```bash
# Verify Client ID and Secret in appsettings.Development.json
# Verify Keycloak Authority URL is correct
# Check that token is from same realm (master)

# Clear local token cache
rm ~/.config/keydral/config.json  # Linux
rm ~/"Library/Application Support/keydral/config.json"  # macOS
del %APPDATA%\keydral\config.json  # Windows
```

### Issue: Database migration fails

```bash
# Check database exists
docker-compose exec postgres psql -U keydral_user -l

# View migration history
dotnet ef migrations list

# Rollback to previous migration
dotnet ef database update <previous-migration-name>
```

### Issue: Port already in use

```bash
# Find process using port 5001
lsof -i :5001  # Mac/Linux
netstat -ano | findstr :5001  # Windows

# Kill process
kill -9 <PID>  # Mac/Linux
taskkill /PID <PID> /F  # Windows

# Or change port in appsettings.Development.json
```

---

## Next Steps

After setup is complete:

1. **Read API Documentation**: [docs/api/README.md](README.md)
2. **Review Architecture**: [docs/architecture/](../architecture/)
3. **Create Your First Secret**:
   ```bash
   keydral secret set myapp-password "super-secret-value"
   ```
4. **Run Tests**: `dotnet test`
5. **Explore Swagger**: `http://localhost:5001/swagger`

---

## Development Tips

### Hot Reload

For automatic recompilation during development:

```bash
dotnet watch run

# Watches for file changes and restarts application
```

### Database Reset

Start fresh with clean database:

```bash
# Stop and remove containers
docker-compose down -v

# Start fresh
docker-compose up -d

# Run migrations again
dotnet ef database update
```

### View Logs

```bash
# API logs
tail -f logs/keydral-*.txt  # Unix/Mac
Get-Content logs/keydral-*.txt -Tail 100 -Wait  # Windows

# Docker logs
docker-compose logs -f api
docker-compose logs -f postgres
docker-compose logs -f keycloak
```

### Generate New Master Key

These commands create a random master key outside the repository. Only you can read the file from the moment it exists, and an existing key is never overwritten.

macOS / Linux:

```bash
mkdir -p ~/.keydral
(umask 077; set -o noclobber; openssl rand -base64 32 > ~/.keydral/master.key)
```

PowerShell 7 on Windows. Use this instead of Git Bash, where `umask` does not restrict access to files:

```powershell
$path = "$HOME/.keydral/master.key"
New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
$acl = [Security.AccessControl.FileSecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$user = [Security.Principal.WindowsIdentity]::GetCurrent().User
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($user, 'FullControl', 'Allow'))
$key = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$file = [IO.FileSystemAclExtensions]::Create($path, 'CreateNew', 'FullControl', 'None', 4096, 'None', $acl)
$file.Write([Text.Encoding]::ASCII.GetBytes($key))
$file.Dispose()
```

---

## Cleanup

To completely clean up:

```bash
# Stop and remove all containers, volumes, and networks
docker-compose down -v

# Remove local database files
rm -rf ./data/postgres

# Remove the CLI configuration, which holds your login tokens
rm ~/.config/keydral/config.json  # Linux
rm ~/"Library/Application Support/keydral/config.json"  # macOS
del %APPDATA%\keydral\config.json  # Windows

# Your master key is in ~/.keydral. Delete it only when you no longer need
# any secret encrypted with it.

# Clean build artifacts
dotnet clean
```

---

## Support

For issues or questions:

1. Check [docs/decisions/](../decisions/) for architectural decisions
2. Review [GitHub Issues](https://github.com/LittleAndi/keydral/issues)
3. Create new issue with setup details
