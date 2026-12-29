# Architecture — hookbastion

_Owner: architect. Keep this in step with the accepted ADRs in `docs/decisions/`._
_Status: based on ADR 0001 (Accepted, 2026-12-24)._

## 1. Overview

One ASP.NET Core process hosts the admin/publish API and a `BackgroundService` delivery worker.
PostgreSQL is both the store and the queue (transactional outbox). Several instances can run at
once; row leases with `FOR UPDATE SKIP LOCKED` keep them from delivering the same attempt together.

```
 producer ──POST /api/v1/messages──▶ ┌──────────── HookBastion.Web ─────────────┐
 (curl, sarifdesk)   Bearer hb_…     │ API ─▶ PublishService ──one tx──▶ messages + deliveries │──▶ PostgreSQL 17
 admin ──/api/v1/endpoints…────────▶ │                                          │      ▲
                                     │ DeliveryWorker (BackgroundService)       │      │ claim (SKIP LOCKED), lease
                                     │   └▶ DeliveryProcessor ─▶ DeliveryClient ─┼──────┘ record attempt, reschedule
                                     │          sign (Standard Webhooks)        │
                                     │          SsrfGuard: URL policy + pinned  │
                                     │          ConnectCallback + redirect loop │──HTTPS──▶ subscriber endpoint
                                     └───────────── OTel (OTLP, optional) ──────┘
```

## 2. Stack (pinned)

Versions checked on nuget.org and the .NET release feed on 2026-12-16; pin in `Directory.Packages.props`.

| Item | Version | Notes |
|---|---|---|
| .NET SDK | 10.0.405 (`global.json`, `rollForward: latestFeature`) | .NET 10 LTS, runtime 10.0.16 |
| Target framework | `net10.0`, C# 14 | |
| ASP.NET Core 10 shared framework | in-box | minimal APIs, hosted services, rate limiting, problem details, Data Protection, OpenAPI generation |
| Microsoft.AspNetCore.OpenApi | 10.0.16 | |
| Microsoft.EntityFrameworkCore / .Design | 10.0.16 | |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | |
| Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore | 10.0.16 | |
| OpenTelemetry.Extensions.Hosting / .Exporter.OpenTelemetryProtocol | 1.22.0 | |
| OpenTelemetry.Instrumentation.AspNetCore | 1.21.0 | **no** `OpenTelemetry.Instrumentation.Http` (SEC-007) |
| dotnet-ef (local tool) | 10.0.16 | |
| PostgreSQL | `postgres:17-alpine` | |
| Tests | xunit.v3 4.0.4, xunit.runner.visualstudio 4.0.2, Microsoft.NET.Test.Sdk 18.13.0, Microsoft.AspNetCore.Mvc.Testing 10.0.16, Testcontainers.PostgreSql 4.17.0, Microsoft.Extensions.TimeProvider.Testing 10.11.1, coverlet.collector 10.1.1 | |

Deliberately not used: Polly / `Microsoft.Extensions.Http.Resilience` (retries are persisted in the
database across restarts, not held in memory; LEARNING.md explains the trade-off), Prometheus exporter,
circuit breaker, FluentAssertions, Moq/NSubstitute, Serilog, MediatR, Swashbuckle, any SSRF or IP-range package
(the policy is ~200 lines of our own code over `System.Net.IPNetwork` and is the point of the project).

## 3. Project layout

```
hookbastion/
├─ global.json  Directory.Build.props  Directory.Packages.props  HookBastion.slnx  .editorconfig
├─ .config/dotnet-tools.json
├─ src/
│  ├─ HookBastion.Core/                    # pure logic, BCL only
│  │  ├─ Ssrf/      IpPolicy.cs, BlockedRanges.cs, UrlPolicy.cs, SsrfOptions.cs, SsrfDecision.cs
│  │  ├─ Signing/   WebhookSigner.cs, WebhookVerifier.cs, EndpointSecret.cs
│  │  ├─ Delivery/  Backoff.cs, AttemptClassifier.cs, AttemptOutcome.cs, DeliveryStatus.cs, RetryAfter.cs
│  │  └─ Keys/      ApiKeyFormat.cs, KeyScope.cs
│  ├─ HookBastion.Data/                    # EF Core context, entities, migrations
│  └─ HookBastion.Web/
│     ├─ Program.cs
│     ├─ Api/          EndpointsApi.cs, MessagesApi.cs, DeliveriesApi.cs, Dtos.cs, Problems.cs
│     ├─ Application/  EndpointService.cs, PublishService.cs, DeliveryQueries.cs, SecretProtector.cs
│     ├─ Delivery/     DeliveryWorker.cs, DeliveryProcessor.cs, DeliveryClient.cs, PinnedConnectionFactory.cs,
│     │                IDnsResolver.cs, SystemDnsResolver.cs, RetentionJob.cs
│     ├─ Auth/  Cli/  Observability/
├─ samples/HookBastion.DemoReceiver/       # minimal API, references Core for WebhookVerifier
├─ tests/
│  ├─ HookBastion.Core.Tests/
│  └─ HookBastion.Web.Tests/               # [Trait("Category","Integration")], Testcontainers + in-test Kestrel receivers
├─ scripts/demo.sh
├─ Dockerfile  docker-compose.yml  .env.example  .dockerignore
├─ .github/workflows/ci.yml
└─ README.md  LICENSE  docs/
```

## 4. Components

| Component | Responsibility | Tech | Path |
|---|---|---|---|
| IpPolicy | Classify an `IPAddress` as allowed/blocked with a reason (§6.2) | `System.Net.IPNetwork` | `src/HookBastion.Core/Ssrf/` |
| UrlPolicy | Syntactic URL checks at registration and on every redirect hop (SEC-001) | `System.Uri` | `src/HookBastion.Core/Ssrf/` |
| WebhookSigner / Verifier | Standard Webhooks v1 signing and verification | `HMACSHA256.HashData`, `CryptographicOperations.FixedTimeEquals` | `src/HookBastion.Core/Signing/` |
| Backoff, AttemptClassifier | Pure retry maths and outcome classification | BCL | `src/HookBastion.Core/Delivery/` |
| SecretProtector | Encrypt/decrypt endpoint secrets | ASP.NET Core Data Protection | `src/HookBastion.Web/Application/` |
| PublishService | Validate, idempotency, fan-out in one transaction | EF Core | `src/HookBastion.Web/Application/` |
| PinnedConnectionFactory | `ConnectCallback`: resolve, vet all addresses, connect to the vetted IP | `SocketsHttpHandler` | `src/HookBastion.Web/Delivery/` |
| DeliveryClient | One attempt: sign, send, manual 307/308 loop, caps, classify | `HttpClient` | `src/HookBastion.Web/Delivery/` |
| DeliveryProcessor | Claim a batch with leases, run attempts with bounded parallelism, persist outcome | EF Core raw SQL `FOR UPDATE SKIP LOCKED` | `src/HookBastion.Web/Delivery/` |
| DeliveryWorker | Loop: run processor, sleep `PollInterval` when idle; hourly retention | `BackgroundService`, `PeriodicTimer` | `src/HookBastion.Web/Delivery/` |
| DemoReceiver | Verify, dedupe, log, optionally fail first N | minimal API | `samples/HookBastion.DemoReceiver/` |

## 5. Delivery pipeline

### 5.1 Publish (FR-004, FR-005)
1. Auth (scope `publish`), rate limit, body ≤ 256 KiB, parse with `MaxDepth=64`, `payload` must be an object.
2. If `Idempotency-Key` present: look up (`api_key_id`, key). Found and `request_sha256` equal → return
   the stored response (200). Found and different → 422 `idempotency-key-reused`.
3. Build the envelope once: `{"type": eventType, "timestamp": <publishedAt ISO>, "data": payload}`;
   serialise to UTF-8 bytes; store as `messages.body` (these exact bytes are signed and sent on every attempt).
4. In one transaction insert the message and one `Pending` delivery (`next_attempt_at = now`) per enabled,
   non-deleted endpoint whose `event_types` contains the type or `*`. Unique violation on the idempotency
   index (concurrent duplicate) → roll back and go to step 2.
5. Return 202 with the message ID and delivery IDs.

### 5.2 Claim (FR-006)
In a short transaction:
```sql
SELECT d.* FROM deliveries d JOIN endpoints e ON e.id = d.endpoint_id
WHERE e.enabled AND e.deleted_at IS NULL
  AND ((d.status = 'Pending'  AND d.next_attempt_at <= @now)
    OR (d.status = 'InFlight' AND d.locked_until   <  @now))     -- crashed worker's lease expired
ORDER BY d.next_attempt_at
LIMIT @batch
FOR UPDATE OF d SKIP LOCKED;
```
then set `status='InFlight'`, `locked_until = now + Lease (60 s)`, `attempt_count += 1`, `lock_token = new Guid`; commit.
Counting the attempt at claim time means a delivery that crashes the worker still reaches `MaxAttempts`.
Attempts then run outside the transaction with `Parallel.ForEachAsync` (`MaxConcurrency`, default 8).
Every outcome write is conditional on `lock_token` (an expired lease taken by another worker makes the
stale write affect 0 rows, which is logged and ignored).

### 5.3 One attempt (FR-007, FR-009, SEC-002, SEC-004, SEC-011)
1. Decrypt the endpoint secret. `ts = now (unix seconds)`. `id = message.Id` (stable across retries and replays, so receivers can dedupe).
2. Headers: `Content-Type: application/json`, `User-Agent: hookbastion/<version>`, `webhook-id`, `webhook-timestamp`,
   `webhook-signature: v1,<base64(HMACSHA256(secretBytes, "{id}.{ts}.{body}"))>`.
3. `url = endpoint.Url`; loop up to `MaxRedirects + 1` times: `UrlPolicy.Check(url)`; send with the pinned
   handler; on 307/308 with a `Location`, resolve it against `url`, increment hops and repeat
   (re-signing is unnecessary: same id, ts, body); other 3xx → `RedirectRejected`.
4. Read at most 4 KiB of the body; keep a 1 KiB sanitised snippet; dispose the response.
5. `AttemptClassifier.Classify(status | exception)` → outcome; `Backoff` → next time; persist the attempt row and the delivery update.

### 5.4 Outcomes and retries (FR-008)
| Result | Outcome | Retry? |
|---|---|---|
| 2xx | `Success` | no → `Succeeded` |
| 307/308 within hop limit | followed | — |
| other 3xx, or hops > `MaxRedirects` | `RedirectRejected` | no → `DeadLettered` |
| 408, 429, 5xx | `HttpError` | yes; 429/503 honour `Retry-After` (seconds or HTTP date), capped at `Backoff.Cap` |
| other 4xx | `HttpError` | no → `DeadLettered` |
| timeout | `Timeout` | yes |
| connection refused/reset, DNS failure, TLS failure | `NetworkError` | yes |
| `SsrfBlockedException` (URL policy or connect-time) | `SsrfBlocked` | no → `DeadLettered` |
Retry delay for attempt `n` (1-based): `d = min(Cap, Base × 2^(n−1))`, then equal jitter `d/2 + rand × d/2`.
Defaults: `Base = 10 s`, `Cap = 1 h`, `MaxAttempts = 8`. When `attempt_count ≥ MaxAttempts` after a retryable
failure → `DeadLettered`. Replay (FR-010) sets `status=Pending`, `attempt_count=0`, `next_attempt_at=now`,
`replay_count += 1`; attempts history is kept.

## 6. SSRF guard (binding design)

### 6.1 Layers
1. **Registration** (`UrlPolicy` + `IpPolicy` for IP literals + best-effort DNS): reject early with 400 `ssrf-blocked` or `invalid-url`. A hostname that does not resolve is accepted (delivery decides).
2. **Every connection** (`PinnedConnectionFactory` as `SocketsHttpHandler.ConnectCallback`):
   `IDnsResolver.ResolveAsync(host)` (IP literals are parsed, not resolved) → if the list is empty or **any**
   address is blocked → throw `SsrfBlockedException` → else connect a `Socket` to the **first vetted address**
   and return its `NetworkStream`. The `HttpClient` still uses the hostname for `Host` and TLS SNI and
   certificate validation, so TLS stays correct while the IP is fixed. The vetted IP is stored in
   `HttpRequestMessage.Options` for the attempt log.
3. **Every redirect hop**: `UrlPolicy` again, and layer 2 runs again because a new connection is needed for a new host.
Handler settings: `AllowAutoRedirect=false`, `UseProxy=false`, `AutomaticDecompression=None`,
`ConnectTimeout=5 s`, `MaxResponseHeadersLength=16` (KiB), `PooledConnectionLifetime=2 min`. Because the IP
is checked in the callback that opens the socket, there is no gap between check and use (no DNS-rebinding window).

### 6.2 Address policy (`IpPolicy.Evaluate`)
Normalise first: IPv4-mapped (`::ffff:a.b.c.d`) and IPv4-compatible (`::a.b.c.d`, deprecated) → check the
embedded IPv4 **and** block the IPv4-compatible form outright; NAT64 `64:ff9b::/96` → check the embedded IPv4.
The decision for mapped and NAT64 forms uses the embedded IPv4 (the socket still connects to the original address).
Otherwise the address is **allowed only if** it is IPv4 global unicast or IPv6 in `2000::/3`, and not in:

| IPv4 blocked | IPv6 blocked |
|---|---|
| `0.0.0.0/8` this-network | `::/128` unspecified, `::1/128` loopback |
| `10.0.0.0/8` private | `::/96` IPv4-compatible (deprecated) |
| `100.64.0.0/10` CGNAT | `64:ff9b:1::/48` local-use NAT64 |
| `127.0.0.0/8` loopback | `100::/64` discard |
| `169.254.0.0/16` link-local incl. **169.254.169.254** metadata | `2001::/32` Teredo, `2001::/23` IETF protocol assignments |
| `172.16.0.0/12` private | `2001:db8::/32`, `3fff::/20` documentation |
| `192.0.0.0/24` IETF protocol assignments | `2002::/16` 6to4 |
| `192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24` documentation | `fc00::/7` unique local incl. **fd00:ec2::254** metadata |
| `192.88.99.0/24` 6to4 relay | `fe80::/10` link-local, `fec0::/10` site-local |
| `192.168.0.0/16` private | `ff00::/8` multicast |
| `198.18.0.0/15` benchmarking | anything outside `2000::/3` |
| `224.0.0.0/4` multicast, `240.0.0.0/4` reserved, `255.255.255.255/32` | |

`Ssrf:AllowedCidrs` (default empty; demo and tests only) re-allows matching addresses **after** the
table, except `169.254.169.254/32` and `fd00:ec2::254/128`, which are never allowed (SEC-005).
`SsrfDecision` carries `Allowed`, `Reason` (e.g. `ipv4-private`, `ipv6-unique-local`, `metadata`) for logs and attempts.

### 6.3 What is logged
Attempts store: outcome, HTTP status, `target_host`, `target_port`, `resolved_ip`, `redirect_hops`,
duration, ≤ 1 KiB sanitised response snippet, ≤ 500-char error. Never: URL path or query, request
headers, request body, secrets. The delivery span `webhook.deliver` has tags `server.address`,
`server.port`, `hookbastion.attempt`, `hookbastion.outcome`, `http.response.status_code`.

## 7. Data model (PostgreSQL, EF Core code-first)

IDs: `uuid` from `Guid.CreateVersion7()`; times `timestamptz` UTC via injected `TimeProvider`; enums as `text`.

| Table | Columns | Constraints / indexes |
|---|---|---|
| `api_keys` | `id`, `key_id text` (8), `name`, `secret_sha256 bytea`, `scopes text[]`, `created_at`, `last_used_at?`, `revoked_at?` | unique `key_id` |
| `endpoints` | `id`, `url text` (≤ 2048), `description text?` (≤ 200), `event_types text[]`, `enabled bool`, `secret_protected text` (Data Protection payload), `created_at`, `updated_at`, `deleted_at?` | index (`enabled`) where `deleted_at is null` |
| `messages` | `id`, `event_type`, `body bytea` (exact envelope bytes), `api_key_id` FK, `idempotency_key text?` (≤ 255), `request_sha256 bytea`, `created_at` | unique (`api_key_id`, `idempotency_key`) where key not null; index `created_at` |
| `deliveries` | `id`, `message_id` FK, `endpoint_id` FK, `status text` (`Pending`,`InFlight`,`Succeeded`,`DeadLettered`,`Cancelled`), `attempt_count int`, `next_attempt_at`, `locked_until?`, `lock_token uuid?`, `last_outcome text?`, `last_error text?` (≤ 500), `replay_count int`, `created_at`, `completed_at?` | index (`status`, `next_attempt_at`); index (`endpoint_id`, `status`); unique (`message_id`, `endpoint_id`) |
| `delivery_attempts` | `id`, `delivery_id` FK, `attempt_no int`, `started_at`, `duration_ms int`, `outcome text`, `http_status int?`, `target_host`, `target_port int`, `resolved_ip text?`, `redirect_hops int`, `response_snippet text?`, `error text?` | index (`delivery_id`, `attempt_no`) |

## 8. Security model
| Threat | Control |
|---|---|
| SSRF to internal services, cloud metadata | §6 layers; SEC-001..005 |
| DNS rebinding (resolve public, connect private) | IP vetted and connected inside the same `ConnectCallback`; any blocked address in the answer blocks |
| Redirect to internal address | manual 307/308 loop with per-hop checks; other 3xx rejected |
| Proxy bypass of the pin | `UseProxy=false` |
| Forged or replayed webhooks at receivers | HMAC-SHA256 Standard Webhooks, fresh timestamp per attempt, stable `webhook-id` for dedupe; DemoReceiver shows 5-minute tolerance and dedupe |
| Secret theft from DB dump | endpoint secrets encrypted with Data Protection; key ring in a separate volume (`DataProtection:KeysPath`); API keys hashed. Accepted risk: the key ring is not itself encrypted at rest on Linux (documented) |
| Leaks via logs and traces | SEC-007: host/port only; no `System.Net.Http` listener; log-capture tests |
| Slow or huge responses (resource exhaustion) | timeouts and size caps (SEC-011), bounded worker concurrency |
| Abuse of publish API | API keys, scopes, rate limits, payload caps (SEC-008..010) |
| Duplicate delivery from concurrent workers | leases + `lock_token`-conditional writes; at-least-once documented |

Auth: `Authorization: Bearer hb_<keyId>_<secret>`; scheme and constant-time verification identical to
sarifdesk's design (independent code, no shared package). Policies: `Publish` (scope `publish`), `Admin` (scope `admin`).

## 9. Observability
- `ActivitySource("HookBastion")`: `message.publish`, `delivery.claim`, `webhook.deliver` (§6.3 tags).
- `Meter("HookBastion")`: counter `hookbastion.delivery.attempts` (tag `outcome`), histogram `hookbastion.delivery.duration` (s), observable gauge `hookbastion.outbox.oldest_pending_age` (s), counter `hookbastion.ssrf.blocked` (tag `reason`).
- OTLP export only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set; compose profile `observability` runs `jaegertracing/jaeger:2.23.0` on `127.0.0.1:16686`.
- `/health/live`; `/health/ready` = DB reachable and the worker loop ticked within the last 30 s (when enabled).

## 10. Configuration
| Key | Default | Notes |
|---|---|---|
| `ConnectionStrings__HookBastion` | required | env / user-secrets |
| `DataProtection__KeysPath` | required outside Development | compose volume `/var/lib/hookbastion/keys`; all instances sharing a database must share this folder (an instance that cannot decrypt an endpoint's secret keeps claiming its deliveries and each lease runs out until attempts are used up) |
| `Ssrf__AllowHttp` | false | demo sets true |
| `Ssrf__AllowedPorts__*` | 80, 443, 8080, 8443 | |
| `Ssrf__AllowedCidrs__*` | empty | demo: the compose subnet `172.30.0.0/24`; tests: `127.0.0.1/32` |
| `Ssrf__MaxRedirects` | 3 | |
| `Delivery__Base`, `__Cap`, `__MaxAttempts`, `__AttemptTimeout`, `__Lease`, `__BatchSize`, `__MaxConcurrency`, `__PollInterval` | 10 s, 1 h, 8, 10 s, 60 s, 20, 8, 1 s | |
| `Worker__Enabled` | true | tests disable it and call `DeliveryProcessor.RunOnceAsync` |
| `Retention__Days` | 7 | |
| `RateLimits__PublishPerMinute`, `__AdminPerMinute` | 600, 120 | |

## 11. Deployment and demo
- Multi-stage Dockerfile, `aspnet:10.0` runtime, non-root, port 8080.
- `docker-compose.yml`: network `demo` with subnet `172.30.0.0/24`; `db`; `migrate` (one-shot); `app` (`127.0.0.1:8081:8080`, `Ssrf__AllowHttp=true`, `Ssrf__AllowedCidrs__0=172.30.0.0/24`, keys volume; these two settings are labelled DEMO ONLY in the file); `receiver` (DemoReceiver, `Receiver__FailFirst=2`, shares a demo secret only via the API response captured by the script, never committed); optional `jaeger` profile.
- `scripts/demo.sh` (bash + curl + `jq` if present): create keys via the CLI, register the receiver,
  try registering `http://169.254.169.254/latest/meta-data/` (400) and `http://[::ffff:127.0.0.1]/` (400),
  publish an event, watch two failures then success, force a dead-letter (endpoint whose receiver path returns 400), replay it.
- Port 8081 (not 8080) so both repos' demos can run side by side.

## 12. Integration with other projects
- **sarifdesk** (optional producer): calls `POST /api/v1/messages` with a `publish` key and the
  `sarifdesk.findings.changed` schema it owns (`~/Projects/DotNet/sarifdesk/docs/API_CONTRACTS.md` §6).
  hookbastion treats payloads as opaque JSON objects. README has a short "use with sarifdesk" recipe; no code dependency.
- **pinhttpx**: same SSRF idea in another language; README cross-links. No code sharing.

## 13. Testing strategy
- Core unit tests: every row of §6.2 (blocked and boundary-allowed addresses), every SEC-001 URL case, Standard Webhooks sign/verify (including a fixed known-answer vector computed in the test from a fixed secret, id, timestamp and body, cross-checked by `WebhookVerifier`), backoff maths, classifier table, `Retry-After` parsing, key format.
- Web integration tests: Testcontainers Postgres; receivers are real Kestrel apps started inside the test on `127.0.0.1:0` with `AllowedCidrs=127.0.0.1/32` and `AllowHttp=true`; a `FakeDnsResolver` maps test hostnames (e.g. `receiver.test`, `rebind.test`) to chosen addresses to prove pinning and rebinding protection without real DNS; `FakeTimeProvider` drives retries.
- No test uses the internet.
