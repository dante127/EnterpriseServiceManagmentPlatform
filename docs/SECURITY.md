# Security

## 1. Principles

1. **Credentials never reach source control, logs, or the audit trail.**
2. **Authorization is about capabilities (permissions), not role names.**
3. **Fail closed** — an unknown origin is rejected, a missing configuration is a startup error, an
   unauthenticated request is 401 rather than silently proceeding.
4. **Security failures are observable** — login failures, token reuse and permission denials are audited
   and logged with correlation ids.

## 2. Threat model (abbreviated STRIDE)

| Threat | Vector | Control |
| --- | --- | --- |
| Spoofing | Stolen access token | 30-minute lifetime, HTTPS-only metadata (`RequireHttpsMetadata = true`), and a **security stamp check on every authenticated request** (`JwtBearerEvents.OnTokenValidated`), so password change and deactivation revoke tokens immediately instead of at expiry |
| Spoofing | Stolen refresh token | 64 random bytes, stored **hashed** (SHA-256), rotated on every use, reuse detection revokes the family |
| Tampering | Arbitrary status/field writes | Domain-enforced workflow, `rowversion` optimistic concurrency, DTO-only projections |
| Repudiation | "I never did that" | `AuditLogs` with actor, action, entity, IP, correlation id and old/new JSON snapshots; login failures audited too |
| Information disclosure | Verbose error responses | `IExceptionHandler` maps exceptions to fixed messages; internals logged server-side only |
| Information disclosure | Internal comments leaking | `tickets.comment.internal` permission enforced in the handler; history filter and notifications both exclude them |
| Information disclosure | Secrets in logs | Passwords/tokens/hashes/keys are never logged; audit JSON passes a redactor before persistence |
| Denial of service | Credential brute force | Fixed-window rate limit on `login` and `refresh`, partitioned on **client address + targeted account** (so one account cannot be hammered from a botnet, and one noisy account cannot starve everyone else); plus per-account lockout after `Auth:MaxFailedLoginAttempts` consecutive failures |
| Denial of service | Unbounded queries | Pagination clamped to 100, indexed filters, server-side paging everywhere |
| Elevation of privilege | Role-name guessing | Permissions are issued as claims from the database; a client cannot claim a permission the token was not issued with |
| Elevation of privilege | Reading or impersonating other requesters | Requesters (no `tickets.assign`/`tickets.update`/`tickets.manage`/`reports.read`) are scoped to tickets they raised: list, detail and history all filter on the caller, a `requesterId` query filter cannot widen the scope, and `POST /tickets` rejects a `requesterId` that is not the caller. Out-of-scope tickets answer **404**, not 403, so existence is not disclosed |
| Spoofing | Forged client IP via `X-Forwarded-For` | Forwarded headers are honoured only from configured proxies/networks, with `ForwardLimit` defaulting to 1 |
| Injection | Malicious input | EF Core parameterised queries; FluentValidation with explicit length/range rules; no raw SQL with user input |
| Misconfiguration | Committed secrets | `appsettings.json` holds placeholders only; user secrets / environment variables documented; `.env` git-ignored |

## 3. Token lifecycle

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant A as API
    participant D as Database

    C->>A: login
    A->>D: verify PBKDF2 hash, user must be active
    A->>D: store RefreshToken(SHA-256 hash, expiry, IP)
    A-->>C: access token (30 min) + refresh token (7 days)

    C->>A: refresh with current token
    A->>D: lookup by hash
    alt active
        A->>D: revoke(old, reason "Rotated", replacedBy new hash) + insert new token
        A-->>C: new pair
    else revoked or expired
        A->>D: revoke every active token of the user (reason "ReuseDetected")
        A-->>C: 401
    end
```

| Property | Implementation |
| --- | --- |
| Access token | HMAC-SHA256 JWT, ≥32-char key (validated lazily with a clear error), issuer/audience validated, 30-second clock skew |
| Refresh token | 64 cryptographically random bytes, base64-encoded, single use |
| Storage | `TokenHash = SHA-256(token)`, unique index for O(1) lookup |
| Rotation | Old token is revoked with `ReplacedByTokenHash` pointing at its successor |
| Reuse detection | Presenting a revoked token revokes all active tokens for that user and is audited |
| Logout | Revokes the presented token; idempotent |
| Session cap | Each login revokes the oldest active tokens above `Auth:MaxRefreshTokensPerUser`, so old sessions do not stay valid indefinitely |
| Reuse detection audit | A replayed revoked token revokes the whole family **and** writes a `TokenReuseDetected` audit row with the number of tokens invalidated |
| Password change | Rotates the security stamp, evicts the cached stamp, and revokes all refresh tokens — existing access tokens are rejected on their next request |
| Deactivation | Same as password change: stamp rotation, cache eviction and refresh token revocation |
| Stamp validation | `SecurityStampValidator` compares the token's `security_stamp` claim with the account's current stamp and `IsActive` flag; the lookup is cached for `SecurityStamp:CacheSeconds` (default 30) and evicted by the handlers that rotate it. Set `SecurityStamp:Enabled=false` only for tests that do not model accounts |

## 4. Password handling

- Hashing uses ASP.NET Core Identity's PBKDF2 (HMAC-SHA256, per-password salt, 100k+ iterations) through
  `IdentityPasswordHasher` — no custom crypto is written.
- Policy enforced by FluentValidation: 12+ characters, upper case, lower case, digit, symbol, and the new
  password must differ from the current one.
- `LoginCommandHandler` returns the same generic message for "unknown user" and "wrong password", so the
  endpoint cannot enumerate accounts. Failed logins are audited as `LoginFailed`.

## 5. Authorization

- Permission → policy mapping is dynamic (`PermissionPolicyProvider`), so adding a permission requires no
  registration code.
- Controllers express intent as `[RequirePermission(Permissions.TicketsAssign)]`.
- Handlers re-check what matters semantically: internal comments (`TicketAccessPolicy`) are enforced in the
  application layer as well, so a new endpoint cannot expose them by accident.
- 401 responses (challenge/forbidden) are emitted in the standard envelope by `JwtBearerEvents`.

## 6. Input validation and injection defence

- Every command has a FluentValidation validator; `ValidationBehaviour` runs them before the handler.
- All data access goes through EF Core (parameterised). The only raw SQL is the ticket number sequence
  (`SELECT NEXT VALUE FOR dbo.TicketNumbers`) which contains no user input.
- String lengths are bounded at both the validator and the column (`nvarchar(n)`), so oversized payloads
  fail early instead of truncating silently.
- `AutomaticallyValidateAntiForgeryTokens`-style magic is not needed: the API is token-authenticated.

## 7. Secrets and configuration

| Secret | Where it lives | Where it must not live |
| --- | --- | --- |
| `Jwt:SigningKey` | User secrets (dev) / environment or secret store (prod) | `appsettings.json`, source control |
| `ConnectionStrings:Default` | User secrets (dev) / `.env` + Compose (local stack) | Source control |
| Development seed passwords | `DatabaseSeeder` constants, documented in the README | Any deployed environment |

- `appsettings.json` contains placeholders and an explanatory comment; the API refuses to start with an
  unconfigured connection string and fails with a clear message.
- `JwtTokenService` throws a descriptive exception if the signing key is missing, shorter than 32
  characters, **or still equal to the placeholder committed in `appsettings.json`** (`__SET_VIA_...__`).
  The placeholder is longer than 32 characters, so a length check alone would have let a deployment sign
  tokens with a key that is public in source control.
- `Jwt:RequireHttpsMetadata` stays `true`, so bearer tokens are never exchanged over plain HTTP in
  production configuration.

## 8. Logging and audit redaction

- Serilog writes structured events with the correlation id; request/response bodies are never logged.
- `AuditService.Redact` rewrites any JSON property whose name contains `password`, `secret`, `token`,
  `hash`, `signingKey` or `connectionString` before it is persisted, so even a careless caller cannot leak
  a credential into `AuditLogs`. It walks objects **and arrays**: the original implementation recursed
  into objects only, so `{"users":[{"password":"…"}]}` was stored verbatim. `AuditRedactionTests`
  covers nested arrays, arrays of arrays, top-level arrays and deep nesting — the guarantee is now
  tested rather than asserted.
- Background workers log outcomes (state transitions, purge counts) and errors — never payloads.

## 9. Transport, CORS and headers

- `RequireHttpsMetadata = true` for the metadata endpoint; deployment is expected to terminate TLS at the
  ingress and serve HSTS there.
- CORS is deny-by-default: with no `Cors:AllowedOrigins` configured, no browser origin is accepted.
  Development adds only localhost origins.
- Unmatched routes return the standard envelope with 404 via a `MapFallback` endpoint instead of an empty
  IIS/Kestrel body.
- Rate limiting returns 429 and is applied only to the sensitive endpoints, so it cannot be abused to
  starve normal traffic.

## 10. Operational safety

Fixes that are less about an attacker than about the platform being trustworthy under
failure. All four are in the current build.

| Concern | Behaviour |
| --- | --- |
| Migrating/seeding from every replica | Off by default (`Database:ApplyMigrationsOnStartup`, `Database:SeedOnStartup`). A one-shot `--migrate-only` run applies the schema and exits non-zero if SQL Server is unreachable, so an orchestrator can gate the API on it. |
| Seed credentials in a real environment | `Database:SeedOnStartup` is **refused in `Production`** with a warning. The documented `*#Dev12345!` accounts can only exist in Development. |
| API documentation exposure | `/swagger` is served only when `Swagger:Enabled` is true — off by default in `Production`, because the document describes the administrative surface too. |
| Container health | The image healthcheck calls `/health/live` (via `curl`) instead of `dotnet --info`. The old check exited 0 for a hung process, so orchestrators never restarted a broken container. `/health/ready` still gates on SQL Server and Redis. |
| Duplicate background cycles across replicas | A database application lock (`sp_getapplock`) is owned by the cycle's **transaction**, not its session. A connection reset or a transient retry cannot silently release the lock mid-cycle, and the whole cycle runs inside EF's execution strategy so a retry re-acquires it. A failed cycle rolls back. |
| Lost notifications on crash | Notifications are written to a `NotificationOutbox` table **in the same transaction** as the change that caused them, then drained into the per-user inbox by `OutboxNotificationDispatcher`. A crash between "ticket assigned" and "notification stored" no longer drops the notification. Delivery is at-least-once; `Attempts` and `LastError` make a repeatedly failing message visible instead of retried forever. |

The trade-offs, stated plainly:

- Outbox delivery is **at-least-once**. A notification may be created twice if a worker
  dies between committing the inbox rows and marking the message processed. Consumers must
  treat notifications as informational, which the polling client already does.
- Seeding is idempotent but only runs when `Users` is empty; it is not a repair tool.
- The application lock serialises cycles, so a slow cycle delays the next tick rather than
  running concurrently. That is the intended behaviour for SLA evaluation.

## 11. Data retention

The maintenance worker deletes data on a schedule, which makes retention a security control as
much as a performance one: an audit trail that grows forever is an outage waiting to happen, and
one that is silently truncated is worse than no trail at all.

| Data | Setting | Default | Guard rail |
| --- | --- | --- | --- |
| `AuditLogs` | `Retention:AuditLogDays` | 365 days | `0` means keep forever; values below **30 days are raised to 30**; every purge logs a warning with the cutoff and row count |
| Delivered `NotificationOutbox` rows | `Retention:ProcessedOutboxDays` | 7 days | Undelivered rows are **never** purged — the filter requires `ProcessedAt IS NOT NULL` |
| Read notifications | `Notifications:ReadNotificationRetentionDays` | 30 days | Unread notifications are never purged |
| Refresh tokens | fixed | 7 days after expiry/revocation | Bounded by design, not configurable |

Two deliberate decisions:

- **The default deletes history.** 365 days is a judgement call, not a legal opinion. An
  organisation with a longer obligation must raise the value; assuming the default is compliant
  would be the mistake.
- **Purged history is unrecoverable.** There is no archive tier and no `ON DELETE` reverse. If
  audit retention ever needs to satisfy an evidentiary requirement, archiving must be added before
  shortening the window.

## 12. Known residual risks (tracked in the final review)

- Rate limiting is per instance; multi-replica deployments should move counters to Redis or the ingress.
- Lockout is per account and stored in the database, so it is shared across replicas — but a determined
  attacker can still lock a known account out deliberately (a denial-of-service trade-off inherent to
  account lockout). The rate limiter bounds the damage.
- Notifications are poll-based (`BackgroundJobs:OutboxPollIntervalSeconds`, default 15 s
  between drains); there is no real-time push channel.
- The outbox is drained by one replica at a time, so notification latency grows with the
  backlog rather than with the number of replicas.
- E-mail delivery is a logging mock until a provider is wired into `IEmailSender`.
- No device binding or IP pinning on refresh tokens (rotation + reuse detection only).
- No CSP/HSTS headers are emitted by the API itself; that belongs to the hosting layer today.
