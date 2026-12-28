# Requirements — hookbastion

_Owner: coordinator. IDs are stable. Never drop a requirement during compaction. Change one only with the user's approval, and log the change below._
_Priority: **M** = must (v1), **S** = should, **C** = could (stretch)._

## Functional
| ID | Requirement | Priority | Source |
|---|---|---|---|
| FR-001 | Register, list, read, update (enabled, event types, description, URL) and delete webhook endpoints. | M | research §3.4 feature 1 |
| FR-002 | Generate a per-endpoint signing secret (`whsec_…`) at registration; return it exactly once. | M | research feature 1 |
| FR-003 | Each endpoint subscribes to a list of event types or `*` (all). | M | architect |
| FR-004 | Publish an event (`eventType`, JSON object `payload`) with an optional `Idempotency-Key`; create one delivery per enabled subscribed endpoint in the same transaction (transactional outbox). | M | research features 2–3 |
| FR-005 | Same `Idempotency-Key` + same body → original response (200); same key + different body → 422. Keys are scoped per API key and kept for the retention period. | M | research feature 2 |
| FR-006 | A delivery worker claims due deliveries with leases (`FOR UPDATE SKIP LOCKED`), so several worker instances never deliver the same attempt twice concurrently. | M | research feature 3 |
| FR-007 | Sign every attempt per Standard Webhooks v1: headers `webhook-id`, `webhook-timestamp`, `webhook-signature`. | M | research feature 4 |
| FR-008 | Retry retryable failures with exponential backoff and jitter, honouring `Retry-After`, up to `MaxAttempts`; then dead-letter. Non-retryable failures dead-letter immediately. | M | research feature 6 |
| FR-009 | Record every attempt: time, duration, outcome, HTTP status, pinned IP, redirect hops, truncated response snippet. | M | research feature 7 |
| FR-010 | Replay a dead-lettered delivery on request. | M | research feature 7 |
| FR-011 | Send a `hookbastion.ping` test event to one endpoint on request. | S | architect (demo) |
| FR-012 | Admin commands: `migrate`, `keys create`, `keys list`, `keys revoke`. | M | architect |
| FR-013 | Purge succeeded, dead-lettered and cancelled deliveries, their attempts, and messages older than `Retention:Days` (default 7). | S | architect |
| FR-014 | A demo receiver sample that verifies signatures and timestamp tolerance, dedupes on `webhook-id`, and can fail the first N attempts. | M | critique §4 operability |
| FR-015 | OpenAPI document at `/openapi/v1.json`. | S | architect |

## Non-functional
| ID | Requirement | Target | Source |
|---|---|---|---|
| NFR-001 | Runtime and SDK | `net10.0`; SDK pinned in `global.json` (10.0.405, rollForward `latestFeature`) | research §4.2 |
| NFR-002 | Build hygiene | `dotnet build -warnaserror` clean; nullable enabled; `dotnet format --verify-no-changes` clean | brief |
| NFR-003 | Tests | Every task ships tests; Core line coverage ≥ 85 % (SSRF and signing code ≥ 95 % branch, reported) | brief |
| NFR-004 | Delivery latency | With an idle worker, a published event reaches a local receiver in < 2 s (integration test, measured) | architect |
| NFR-005 | Throughput (indicative only) | 1,000 deliveries to a local receiver finish in < 60 s with 2 workers (integration test, `Perf` trait, not gated) | architect |
| NFR-006 | Observability | OpenTelemetry traces and metrics; OTLP export only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set; `/health/live`, `/health/ready` | brief, critique §4 |
| NFR-007 | Cost | Free tools only; public-repo GitHub Actions; no cloud deploy | user rule |
| NFR-008 | Explainability | `docs/LEARNING.md` covers every C#/.NET concept used, with file references | brief, critique §4 |
| NFR-009 | Delivery semantics | At-least-once, unordered; documented in README and API_CONTRACTS | architect |
| NFR-010 | Errors | RFC 9457 problem details with stable `type` URIs | architect |
| NFR-011 | Demo | `docker compose up` + `scripts/demo.sh` shows success, retry, SSRF rejection, dead-letter and replay in < 2 min | critique §4 |

## Security
| ID | Requirement | Target | Source |
|---|---|---|---|
| SEC-001 | Endpoint URLs are untrusted. Registration rejects: non-absolute URLs, schemes other than `https` (`http` only when `Ssrf:AllowHttp`), userinfo, fragments, ports outside `Ssrf:AllowedPorts` (default 80, 443, 8080, 8443), `localhost`/`*.localhost` (any case, trailing dot), ambiguous numeric hosts (`2130706433`, `0x7f000001`, `127.1`), IP literals in blocked ranges, and URLs > 2,048 chars. | All cases unit-tested | critique §4 |
| SEC-002 | At delivery, resolve the host, block if **any** resolved address is in a blocked range, and connect to the vetted address itself (IP pinned per connection via `SocketsHttpHandler.ConnectCallback`). No proxy. | DNS-rebinding test passes | critique §4 (binding) |
| SEC-003 | Blocked ranges cover IPv4 and IPv6 per ARCHITECTURE §6.2, including `0.0.0.0/8`, `169.254.169.254`, IPv4-mapped (`::ffff:0:0/96`), IPv4-compatible, NAT64 (`64:ff9b::/96`, checked against the embedded IPv4), 6to4 and Teredo. | Table-driven tests for every row | critique §4 (binding) |
| SEC-004 | Redirects are never followed automatically. Only 307/308 are followed, at most `Ssrf:MaxRedirects` (default 3); every hop re-runs the URL policy and the connect-time IP check. Other 3xx fail as `RedirectRejected`. | Redirect-to-metadata test passes | critique §4 (binding) |
| SEC-005 | Metadata addresses `169.254.169.254` and `fd00:ec2::254` stay blocked even when `Ssrf:AllowedCidrs` would allow them. `AllowedCidrs` (default empty) logs a startup warning. | unit test | architect |
| SEC-006 | Signing secrets: 32 random bytes; stored encrypted with ASP.NET Core Data Protection (purpose `HookBastion.EndpointSecret.v1`); never returned after creation; never logged. | test | critique §4 |
| SEC-007 | No secret leakage in logs, traces or attempt records: never log or store signing secrets, API keys, `Authorization` headers, request bodies, or the endpoint URL path and query; telemetry and attempts carry host and port only. The built-in `System.Net.Http` tracing is not subscribed for delivery. | log-capture tests | critique §4 (binding) |
| SEC-008 | API keys: format `hb_<keyId>_<secret>`, SHA-256 of the secret stored, constant-time compare, shown once, revocable. Scopes `publish`, `admin`. | test | architect |
| SEC-009 | Rate limits per key: publish 600/min, admin 120/min; 429 with `Retry-After`. | test | architect |
| SEC-010 | Input caps: request body ≤ 256 KiB (413); payload must be a JSON object, depth ≤ 64; `eventType` ≤ 100 chars matching `^[a-z0-9]+([._-][a-z0-9]+)*$`; ≤ 20 event types per endpoint; ≤ 100 endpoints total. | tests | architect |
| SEC-011 | Delivery responses are capped: headers ≤ 16 KiB, body read ≤ 4 KiB (stored snippet ≤ 1 KiB, control chars stripped), per-attempt timeout 10 s, connect timeout 5 s, whole attempt incl. redirects ≤ 30 s. | tests | architect |
| SEC-012 | No secrets in the repo; config from env or `dotnet user-secrets`; `.env.example` names only. | review | user rule |
| SEC-013 | Dependencies limited to AGENTS.md §5; CI fails on `dotnet list package --vulnerable --include-transitive` findings. | CI | architect |

## Open questions
- Q1 (user): approve installing the .NET 10 SDK (10.0.405 or later). Needed for M0.
- Q2 (user): build order. Default: sarifdesk first; hookbastion after sarifdesk M2 (critique §6 ranks it optional, the user approved it on 2026-12-16).

## Change log
- 2026-12-16: Project created.
- 2026-12-16: Requirements written by the architect from the approved research and critique (narrow scope; SSRF requirements binding).
