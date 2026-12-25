# 0001 — Stack, queue design, SSRF guard and v1 scope

- **Status:** Accepted (approved by the user 2026-12-24)
- **Date:** 2026-12-16
- **Deciders:** user (approval), coordinator, architect
- **Requirements:** FR-001..015, NFR-001..011, SEC-001..013
- **Evidence:** `job-agent repo (private) docs/research/mobile-dotnet-project-ideas.md` §3.4, `job-agent repo (private) docs/research/mobile-dotnet-project-ideas-critique.md` §4–§6 (binding: narrow scope; pin the resolved IP, re-check after every redirect, cover IPv6 and IPv4-mapped)

## Context
The user approved hookbastion on 2026-12-16 as the second .NET repo. Its value is showing
concurrency, reliability and security thinking in C#. It must be small (about 2 weeks), free,
explainable by a first-time C# developer, and its SSRF guard must survive DNS rebinding and redirects.

## Options considered

Queue / worker (scores 1–5):
| Option | Security | Cost | Complexity | Scalability | Maintainability | Effort | Notes |
|---|---|---|---|---|---|---|---|
| **A. Postgres outbox + `FOR UPDATE SKIP LOCKED` leases in a `BackgroundService`** | 4: one store, one trust boundary | 5: Postgres only | 4: one SQL pattern to learn | 3: fine to thousands/min; multiple instances safe | 5: one DB, transactional publish | 4 | chosen |
| B. RabbitMQ (or Redis streams) + worker | 4: extra service to secure | 4: free but another container | 2: broker semantics, acks, DLX | 4: higher throughput | 3: dual-write problem needs an outbox anyway | 2 | more infra than evidence |
| C. In-memory `Channel<T>` + Polly retries | 3 | 5 | 5 | 1: lost on restart, single instance | 3 | 5 | not a real delivery guarantee |

SSRF guard:
| Option | Security | Cost | Complexity | Scalability | Maintainability | Effort | Notes |
|---|---|---|---|---|---|---|---|
| **A. `SocketsHttpHandler.ConnectCallback` resolves, vets every address, connects to the vetted IP; manual 307/308 loop with per-hop checks; no proxy** | 5: no check/use gap; redirects covered | 5 | 3: socket-level code | 5 | 4: one well-tested class | 4 | chosen |
| B. Resolve and check before `SendAsync`, then let `HttpClient` resolve again | 2: DNS-rebinding window between check and connect | 5 | 5 | 5 | 4 | 5 | rejected by the critique |
| C. Egress proxy (e.g. Smokescreen) in front of the worker | 5 | 5: free | 2: second service, Go config | 5 | 3: logic outside the repo | 3 | right in production; hides the learning in someone else's code |

Signing: Standard Webhooks v1 (security 5: HMAC-SHA256 + timestamp + id, receiver libraries exist;
complexity 5) versus a custom `X-Signature` header (security 4, interview value lower). Secrets at
rest: ASP.NET Core Data Protection (in-box, security 4) versus plaintext (1) or a KMS (needs a cloud account).

## Decision
Queue A + SSRF A + Standard Webhooks + Data Protection. One `HookBastion.Web` host on .NET 10 LTS
serves the minimal API and runs `DeliveryWorker`; `HookBastion.Core` holds the pure policy, signing
and retry logic; `HookBastion.Data` holds EF Core 10 + Npgsql. Retries are persisted rows with
backoff and jitter (no Polly). v1 scope follows the critique: outbox, HMAC, SSRF guard, backoff,
dead-letter, attempt log, replay; no Prometheus, circuit breaker, load or chaos scripts.

When to choose otherwise:
- Queue B if throughput needs exceed what one Postgres comfortably serves (≫ 100 deliveries/s) or several producer services need a shared bus.
- SSRF C (egress proxy) for any real production deployment, in addition to A.
- Polly (`Microsoft.Extensions.Http.Resilience`) if in-request retries for a synchronous caller are ever needed.

## Consequences
- Positive: one container + Postgres; strong interview topics (outbox, SKIP LOCKED, leases, at-least-once, DNS rebinding, HMAC); deterministic tests via `FakeDnsResolver`, `FakeTimeProvider` and in-test receivers.
- Negative / accepted risks: socket-level code in `ConnectCallback` is subtle (mitigated by M1 and M3 security reviews); polling adds up to `PollInterval` latency; the Data Protection key ring is unencrypted at rest on Linux; versions read from nuget.org 2026-12-16 but not yet restored (SDK not installed); Standard Webhooks known-answer vector must be computed independently in M1-03 (UNVERIFIED until then).
- Follow-up tasks: plan D1 (SDK install approval), M0-01..M4-06 in `docs/plans/IMPLEMENTATION_PLAN.md`.

## Rejected alternatives
- Queue B: adds a broker without new evidence for a junior profile; the dual-write problem still needs an outbox.
- Queue C: loses messages on restart.
- SSRF B: vulnerable to DNS rebinding (critique, binding).
- SSRF C alone: moves the interesting code out of the repo.
