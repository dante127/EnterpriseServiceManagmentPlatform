# Development guide

Everything needed to build, run, migrate, seed and debug the platform locally.

## 1. Prerequisites

| Tool | Version | Required |
| --- | --- | --- |
| .NET SDK | 10.0+ | yes |
| SQL Server | 2022+ (or the Compose container) | yes |
| Redis | 7 (or the Compose container) | optional — the API degrades to an in-memory cache |
| Docker | any recent | only for Compose and container-backed tests |
| Git | — | yes |

Verify the SDK:

```bash
dotnet --list-sdks     # expect 10.0.x
dotnet tool restore    # installs the local dotnet-ef tool from .config/dotnet-tools.json
```

## 2. First run

### Option A — Docker Compose

```bash
cp .env.example .env
docker compose up -d
docker compose logs -f migrate       # schema + seed data, then the container exits
docker compose logs -f api
```

Swagger: <http://localhost:8080/swagger>

Compose runs the schema through a one-shot `migrate` service (`--migrate-only`), and the API
waits for it to exit successfully. The API itself no longer migrates or seeds on startup —
see [§4](#4-migrations).

### Option B — Local SDK

```bash
docker compose up -d sqlserver redis

cd src/ServiceManagement.Api
dotnet user-secrets set "ConnectionStrings:Default" "Server=localhost,1433;Database=ServiceManagement;User Id=sa;Pwd=YourStrong!Passw0rd;TrustServerCertificate=True"
dotnet user-secrets set "Jwt:SigningKey" "$(openssl rand -base64 48)"

dotnet ef database update --project ../ServiceManagement.Infrastructure
dotnet run
```

The API does not migrate on startup by default. Either run `dotnet ef database update`
explicitly (above), or opt in for a local run:

```bash
Database__ApplyMigrationsOnStartup=true Database__SeedOnStartup=true dotnet run
```

## 3. Configuration map

| Key | Purpose | Default |
| --- | --- | --- |
| `ConnectionStrings:Default` | SQL Server connection | placeholder — must be set |
| `Jwt:Issuer` / `Jwt:Audience` | Token validation | `ServiceManagement.Api` / `ServiceManagement.Clients` |
| `Jwt:SigningKey` | HMAC-SHA256 key, **≥32 chars** | placeholder — must be set |
| `Jwt:AccessTokenMinutes` | Access token lifetime | 30 |
| `Auth:RefreshTokenDays` | Refresh token lifetime | 7 |
| `SecurityStamp:Enabled` | Validate the token's security stamp on every authenticated request (revokes tokens on password change/deactivation) | true |
| `SecurityStamp:CacheSeconds` | How long a user's stamp is cached for that check | 30 |
| `Auth:MaxFailedLoginAttempts` | Consecutive failures before an account is locked (0 disables) | 5 |
| `Auth:LockoutMinutes` | Lockout duration | 15 |
| `Auth:MaxRefreshTokensPerUser` | Live sessions per user; older ones are revoked on login | 10 |
| `RateLimit:PermitsPerWindow` / `RateLimit:WindowMinutes` | Credential throttle, per address **and** account | 10 / 1 |
| `ForwardedHeaders:KnownProxies` / `KnownNetworks` | Sources whose `X-Forwarded-*` is trusted | loopback only |
| `ForwardedHeaders:ForwardLimit` | Proxy hops allowed to append | 1 |
| `Redis:Configuration` / `Redis:Enabled` | Distributed cache | `localhost:6379` / true |
| `Database:CommandTimeoutSeconds` | EF command timeout | 30 |
| `Database:MaxRetryCount` | Transient-fault retries | 3 |
| `Database:ApplyMigrationsOnStartup` | Migrate on boot | false (true in Development) |
| `Database:SeedOnStartup` | Seed reference data on boot | false (true in Development; **refused in Production**) |
| `Database:StartupConnectTimeoutSeconds` | Wait for SQL Server before acting; 0 skips the wait | 0 (60 in Development) |
| `Swagger:Enabled` | Serve `/swagger` | false in Production, true otherwise |
| `Sla:Fallback*` | Targets used when no policy matches | 120 / 1440 minutes, 20% |
| `BackgroundJobs:Enabled` | Start the workers | true |
| `BackgroundJobs:SlaScanIntervalMinutes` | SLA monitor cadence | 5 |
| `BackgroundJobs:RefreshTokenCleanupIntervalMinutes` | Maintenance cadence | 60 |
| `BackgroundJobs:OutboxPollIntervalSeconds` | Notification outbox drain cadence | 15 |
| `Notifications:EmailEnabled` | Send e-mail (mock transport) | false |
| `Retention:AuditLogDays` | Audit history retained before the maintenance worker purges it; **0 keeps forever**, floored at 30 | 365 |
| `Retention:ProcessedOutboxDays` | Delivered outbox rows kept as proof of delivery | 7 |
| `Cors:AllowedOrigins` | Browser origins; empty = deny all | `[]` |

Every one of these is bound to a strongly typed options class; nothing reads `IConfiguration` ad hoc.

## 4. Migrations

```bash
# create
dotnet ef migrations add <DescriptiveName> \
  --project src/ServiceManagement.Infrastructure \
  --startup-project src/ServiceManagement.Api \
  --output-dir Persistence/Migrations

# apply
dotnet ef database update \
  --project src/ServiceManagement.Infrastructure \
  --startup-project src/ServiceManagement.Api

# inspect the SQL that will run
dotnet ef migrations script --idempotent \
  --project src/ServiceManagement.Infrastructure \
  --startup-project src/ServiceManagement.Api

# undo the last (unapplied) migration
dotnet ef migrations remove --project src/ServiceManagement.Infrastructure --startup-project src/ServiceManagement.Api --force

# one-shot migrate (what the Compose `migrate` service runs)
dotnet run --project src/ServiceManagement.Api -- --migrate-only
```

**Migrations are not applied by the API on startup.** `Database:ApplyMigrationsOnStartup`
defaults to `false`, and `database update` / `--migrate-only` are the supported paths. The
reason is replicas: `MigrateAsync` from several instances at once contends on schema locks
and can leave a half-migrated database, and the instance that loses the race may serve
traffic against an old schema.

`--migrate-only` applies the configured startup work and then exits, with status `1` when
SQL Server could not be reached. That makes it safe as an ordering gate:

```yaml
api:
  depends_on:
    migrate:
      condition: service_completed_successfully
```

`Database:SeedOnStartup` is refused in `Production` (a warning is logged) so the
development credentials documented in [§5](#5-seed-data) can never be created in a real
environment. Seeding is still idempotent and only runs when `Users` is empty.

## 5. Seed data

The seeder runs in `Development` when `Users` is empty, and is a no-op otherwise. It only
runs when `Database:SeedOnStartup` is `true` (or when the Compose `migrate` service runs),
and it never runs in `Production`.

| Account | Password | Role |
| --- | --- | --- |
| `admin@servicemanagement.local` | `Admin#Dev12345!` | Administrator |
| `manager@servicemanagement.local` | `Manager#Dev12345!` | Manager |
| `agent@servicemanagement.local` | `Agent#Dev12345!` | Agent |
| `requester@servicemanagement.local` | `Requester#Dev12345!` | Requester |

Also seeded: `Northwind Services` → `IT Operations` → `Service Desk` team; Hardware/Software/Network
categories; P1–P4 priorities with matching SLA policies (30 min/4 h for Critical, 8 h/48 h for Low); three
services; four tickets spread across the workflow and the SLA clock.

To re-seed from scratch, drop the database and let the API migrate + seed again:

```bash
dotnet ef database drop --force \
  --project src/ServiceManagement.Infrastructure \
  --startup-project src/ServiceManagement.Api
```

## 6. Running the tests

```bash
dotnet test                                   # full suite; container tests skip
ESMP_RUN_INTEGRATION_TESTS=1 dotnet test      # also spins up a SQL Server container
```

### Continuous integration

`.github/workflows/ci.yml` runs on every push and pull request:

| Job | Fails when |
| --- | --- |
| Build and unit tests | The solution does not compile or a unit test fails |
| Database-backed tests | The API or integration suite fails, **or when every container-backed test skipped** |
| Migrations match the model | `dotnet ef migrations has-pending-model-changes` reports drift |
| Migration script | The idempotent script cannot be generated |
| Docker image | The image does not build, or its `HEALTHCHECK` no longer probes `/health/live` |

The skip guard exists because a suite that reports "0 passed, 12 skipped" looks identical to
success in a CI summary. If Docker or the SQL Server image is unavailable on the runner, the job
fails loudly instead of quietly proving nothing.

The migrations job supplies a throwaway `ConnectionStrings__Default` because the design-time host
runs the real DI setup, which refuses to start without one. No server is contacted.

### Test projects

| Project | Purpose | Needs a container |
| --- | --- | --- |
| `ServiceManagement.UnitTests` | Domain, validation, mapping, EF model configuration | no |
| `ServiceManagement.IntegrationTests` | Persistence, concurrency, sequences, soft delete, idempotency | yes (opt-in) |
| `ServiceManagement.ApiTests` | Host boot, Swagger, auth, correlation id, full HTTP lifecycle | smoke: no · lifecycle: opt-in |

The container-backed fixture starts `mcr.microsoft.com/mssql/server:2022-latest`, applies migrations and
seeds. If Docker is unavailable the tests report as **skipped**, not failed.

Run a single test project:

```bash
dotnet test tests/ServiceManagement.UnitTests/ServiceManagement.UnitTests.csproj
```

## 7. Project conventions

| Rule | Why |
| --- | --- |
| Nullable reference types everywhere | Nullability is explicit, not discovered in production |
| `async`/`await` end to end, `CancellationToken` threaded through | No `.Result`, no `.Wait()`, no accidental fire-and-forget |
| No business logic in controllers | Controllers only translate HTTP ⇄ MediatR requests |
| DTOs at the API boundary | EF entities never leave the infrastructure |
| Strongly typed options | No scattered `IConfiguration` keys |
| Permission-based authorization | Controllers never inspect role names |
| One handler, one `SaveChangesAsync` | Each request commits once |

Build settings shared by every project live in `Directory.Build.props`; naming and style rules in
`.editorconfig`. A few analyzer rules are deliberately suppressed and documented in that file.

## 8. Debugging tips

| Symptom | Check |
| --- | --- |
| API exits immediately at startup | Connection string missing → the clear `InvalidOperationException` names the key |
| 401 on a valid token | Signing key, issuer or audience mismatch; clock skew beyond 30 s |
| 409 on a benign update | Another writer really did change the ticket — compare `rowVersion` |
| `Pwd` masked in a log copy | Copy secrets via user secrets, never paste them into chat or tickets |
| Background job not firing | `BackgroundJobs:Enabled`, and remember each cycle needs the DB application lock (`sp_getapplock`, owned by the cycle's transaction) |
| Background job runs on only one replica at a time | Expected: that is the application lock. The other replicas log "skipping this tick" |
| Swagger 404 | Set `Swagger:Enabled=true`; it is off by default in Production |
| Wrong credentials after seeding | `Database:SeedOnStartup` is false in Production **by design**; seed in Development or via a deliberate one-off |
| Notifications never arrive | Check `NotificationOutbox` for unprocessed rows with `Attempts` > 0 and `LastError` |

Logs are written to the console and to `logs/api-YYYYMMDD.log`; every line carries the `CorrelationId`
enricher, so `grep <correlationId> logs/*.log` reconstructs a full request trace together with its audit
records.

## 9. Useful commands

```bash
dotnet build                                        # whole solution
dotnet format --verify-no-changes                   # style check
dotnet ef migrations list \
  --project src/ServiceManagement.Infrastructure \
  --startup-project src/ServiceManagement.Api
docker compose ps                                   # stack health
docker compose logs -f sqlserver
```
