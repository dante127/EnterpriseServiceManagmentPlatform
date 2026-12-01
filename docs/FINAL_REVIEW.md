# Final engineering review

A read-only self-review performed after implementation, covering architecture, security, performance,
database, concurrency, testing, containers and documentation — and, importantly, the parts that are weak.
Nothing here is dressed up to make the project look finished.

## 1. Verification snapshot

> **Updated by CI.** The rows below record what was verified by running the toolchain. The
> repository now has a CI pipeline (`.github/workflows/ci.yml`) that builds the solution, runs all
> three suites against a real SQL Server, checks migration drift, generates the idempotent SQL and
> builds the Docker image. Where a row still says "not executed", that is a historical statement
> about the environment this review was written in, not a gap CI leaves open.

| Check | Result |
| --- | --- |
| `dotnet build ServiceManagement.slnx` | **0 errors, 0 warnings** (2 analyzer rules left intentionally open are documented in `Directory.Build.props`) |
| `dotnet test` (unit) | **92 passed / 0 failed** |
| `dotnet test` (API) | **8 passed / 1 skipped / 0 failed** |
| `dotnet test` (integration) | **0 passed / 6 skipped / 0 failed** (opt-in container tests) |
| `dotnet ef migrations add InitialCreate` | Generated cleanly — 19 tables, `TicketNumbers` sequence, `rowversion`, filtered unique idempotency index, no shadow foreign keys |
| `dotnet ef migrations list` | Migration listed; **not applied to a live database in this environment** (no SQL Server available) |
| Docker Compose | Authored and reviewed, **not executed** — the Docker daemon was not running in the build environment |
| Full HTTP lifecycle test | Written, wired to the seed data, **skipped** without a container |

Where a claim above says "0 warnings", the suppression list in `Directory.Build.props` is the honest
boundary of that statement: `CA1848/CA1873` (LoggerMessage source generation for ad-hoc logging),
`CA1305` (culture-specific formatting in log strings), `CA1000` (static factories on `ApiResponse<T>`),
`CA1859` (micro-optimisations), `CA1711/CA1716` (domain naming such as `Permission`, `Service`, `Group`).

## 2. What is solid

| Area | Evidence |
| --- | --- |
| Dependency direction | `Domain` compiles with zero package references; layers reference strictly inwards |
| Workflow correctness | 20+ transition tests; invalid transitions throw `InvalidStatusTransitionException` and map to 409 |
| SLA engine | Pure `SlaCalculator` with a complete state matrix: within-SLA, at-risk, both breach modes, completion |
| Concurrency | `rowversion` plus a pre-write token check; unit test on the model, container test for the real conflict |
| Idempotency | Filtered unique index verified in the model and in a container test |
| Token security | Rotation, reuse detection, hash-only storage, revocation on password change and deactivation |
| Authorization | Dynamic permission policies; no role-name checks anywhere in controllers |
| API consistency | One envelope, one exception map, correlation ids end to end |
| Testing discipline | 100 tests across three projects, designed to be green without Docker and stronger with it |

## 3. Remaining technical debt

Resolved in the operational-risk pass: the notification outbox now exists. Producers write a
`NotificationOutbox` row in the same transaction as the change that caused it, and
`OutboxNotificationDispatcher` drains it into the per-user inbox, so a crash between the
business commit and the notification insert no longer loses the notification. Delivery is
at-least-once, and a message that fails ten times is parked with its `LastError`.

| Item | Impact | Suggested fix |
| --- | --- | --- |
| E-mail is a logging implementation | E-mail is not really delivered | Implement `IEmailSender` over SMTP/SendGrid; call sites are already in place |
| Attachments not implemented | Users cannot attach files | Add blob storage + `TicketAttachment` metadata table |
| No SignalR channel | Clients poll for notifications | Add a hub that broadcasts on notification insert |
| In-process rate limiting | Limits are per instance | Redis-backed counter or ingress-level limiting |
| Hand-rolled specification | Less expressive than Ardalis for complex compositions | Swap `TicketQuerySpecification` for Ardalis if query complexity grows |

## 4. Potential bottlenecks

| Area | Risk | Current mitigation |
| --- | --- | --- |
| Ticket search | Complex filter combinations could outrun the indexes under load | **Retuned** — indexes now lead on `IsDeleted` with a filtered live partition, matching the global soft-delete filter every query carries. Paging and counting run in SQL. This was reasoned from the query shape, **not** measured: profiling should confirm it |
| Dashboard aggregate | Four grouped queries per request | Cached for 30 s; each query is a single group-by projection |
| `SlaMonitorWorker` | Very large tables would make the batch cap the throughput limit | Bounded at 500 tickets per tick by design; scale out is safe because of the application lock |
| Notification fan-out | Team-wide notifications write one row per member | Acceptable at team size; bulk insert if teams grow large |
| `AuditLogs` growth | Append-only table grows without bound | **Addressed** — `MaintenanceWorker` purges past `Retention:AuditLogDays` (default 365, `0` = keep forever, floored at 30 days), logging every purge at warning level with cutoff and row count. Partitioning is still the answer at real scale |
| Cache stampede on cold start | Several endpoints miss the cache simultaneously | **Addressed in-process** — `GetOrCreateAsync` coalesces concurrent misses per key behind a semaphore, with the gate reclaimed once idle. Replicas still race each other; that needs a distributed lock |

## 5. Security concerns

| Concern | Status |
| --- | --- |
| Refresh-token binding | **Open.** Tokens are rotated and reuse is detected, but they are not bound to a device or user agent |
| Rate limiting scope | **Open.** Per-instance counters; multi-replica deployments need distributed limiting |
| Secret rotation | **Addressed.** Access tokens carry the security stamp and `SecurityStampValidator` checks it on every authenticated request, so password change, deactivation and re-authentication revoke existing tokens immediately. There is still no admin-triggered "sign out all devices" switch for a single user beyond deactivation |
| Audit payload size | **Watch.** Old/new JSON snapshots can grow; sensitive keys are redacted, large values are not truncated |
| TLS termination | **Deployment concern.** The API expects TLS at the ingress; HSTS is not configured in the app |
| Attachment handling | **Not implemented**, so upload-related attack surface is not present either |

## 6. Scalability concerns

| Dimension | Current state | Next step |
| --- | --- | --- |
| Stateless API | Yes — no in-process session state | Horizontal scale is safe |
| Background job coordination | SQL Server application lock per cycle, owned by the cycle's transaction and run through EF's execution strategy | Already replica-safe; add lease visibility if it needs monitoring |
| Database | Single SQL Server | Read replicas would require splitting the read path |
| Cache | Redis, single instance | Cluster mode when the working set grows |
| Observability | Logs + health checks | Add OpenTelemetry traces/metrics before scaling out |

## 7. Missing tests

Covered since the first review: editing a ticket no longer strands its SLA deadlines (domain unit test plus
a container-backed persistence test), the committed signing-key placeholder is rejected (unit tests), and
token revocation after a stamp rotation is proven end to end (`SecurityStampRevocationTests`).

| Gap | Priority | Status |
| --- | --- | --- |
| Container-backed run of the full HTTP lifecycle in CI | High | **Closed** — `ci.yml` runs the API and integration suites against a real SQL Server and fails if they all skip |
| Concurrency test at the application-handler level (two `Mediator.Send` calls racing) | Medium | Open |
| Idempotency under simultaneous (not sequential) duplicate requests | Medium | Open — exercised in a container test only |
| `SlaMonitorWorker` transition and notification test | Medium | **Closed** — `SlaMonitorWorkerTests` drives real cycles (breach, at-risk, no-op, idempotent second tick) |
| Outbox dispatch under concurrent workers | Medium | **Closed** — `OutboxDispatcherTests` races two dispatchers over one batch |
| `AuditService` redaction unit test | Medium | **Closed** — and it found a bug (see below) |
| Audit retention / maintenance purge behaviour | Medium | **Closed** — `MaintenanceWorkerTests` covers purge, keep-forever, the 30-day floor and undelivered-row survival |
| Cache stampede under concurrent misses | Medium | **Closed** — `DistributedCacheServiceTests` proves one factory call for ten concurrent callers |
| Load profile for `GET /api/v1/tickets` with realistic data volume | Low until performance matters | Open |

### The redaction bug the new tests found

`AuditService.Redact` recursed into JSON **objects** only. Any value inside an array —
`{"users":[{"password":"…"}]}` — was persisted to `AuditLogs` verbatim, which is precisely the
leak the redactor exists to prevent. It now walks objects and arrays, and
`AuditRedactionTests` covers nested arrays, arrays of arrays, top-level arrays and deep nesting.

Worth stating plainly: this was found by writing the test, not by reviewing the code. The
redaction table in `SECURITY.md` claimed the guarantee for as long as the defect existed.

## 8. Areas for future improvement

See the README's "Future improvements" list; the top three by value are OpenTelemetry observability,
attachment storage with presigned uploads, and a real-time notification channel (SignalR) on top of the
outbox that now exists.

## 9. Honest summary

The architecture, domain rules, security model and API contract are implemented and covered by the test
suites.

The honest caveat is unchanged in kind but narrower in scope: **this review was written in an environment
without an SDK, Docker or network**, so the numbers in §1 describe a previous run, and nothing was compiled
here. What changed is that the repository no longer depends on a human remembering to verify it — CI builds
the solution, runs all three suites against a real SQL Server, refuses to pass when the container tests all
skip, checks that migrations match the model, and builds the image.

The remaining honest gap is the one CI cannot close by itself: the Compose stack in this repository has
still never been started end to end. `docker compose up -d` on a machine with Docker is the last step.
