# Tasks & Project State — hookbastion

_Owner: coordinator. Read this first in every session. Detail goes in linked files; keep this one short._

## Handoff
- **Goal right now:** everything except the user's own task M4-05 is built and reviewed.
- **State:** M0 to M4 built. The final QA (`docs/progress/reviews/final-qa.md`) ends with PASS, and all its findings are fixed.
- **Last verified state:** 2026-12-29, the commit that adds the final QA: `dotnet build -warnaserror`, `dotnet format --verify-no-changes`, 243 core tests and 243 web tests (PostgreSQL in Docker), `scripts/demo.sh` against the Compose stack, and the README's steps for running without Compose. UNVERIFIED: GitHub CI, because nothing is pushed.
- **Next action:** M4-05 (`GET /api/v1/endpoints/{id}/stats`, the user), then a short review of that change. Pushing the branch needs the user's approval.
- **Follow-ups:** For M3, keep `System.Net.Http.HttpClient` logs from exporting full URLs (SEC-007), and let `attempt_no` go on from the highest number after a replay. A ping to a disabled endpoint is sent; the contract does not say.
- **Blockers:**
  1. RESOLVED: .NET 10 SDK 10.0.405 installed user-locally in ~/.dotnet (user approved D1, 2026-12-16).
  2. RESOLVED: the user asked for M0 now (2026-12-24), ahead of the D2 default order.
  3. RESOLVED: ADR 0001 accepted by the user 2026-12-24 (plan D3).

## Open decisions
See `docs/plans/IMPLEMENTATION_PLAN.md` → Open decisions (D1 SDK install, D2 build order, D3 ADR 0001).

## Board
| ID | Task | Owner role | Owned paths | Status | Branch / result |
|---|---|---|---|---|---|
| T-001 | Requirements and brief | architect (for coordinator) | docs/REQUIREMENTS.md, docs/PROJECT_BRIEF.md | done | uncommitted |
| T-002 | Research the stack options | researcher → critic | job repo `docs/research/mobile-dotnet-project-ideas*.md` | done | 2026-12-16 |
| T-003 | Architecture, contracts, ADR 0001, plan, AGENTS.md | architect | docs/ARCHITECTURE.md, docs/API_CONTRACTS.md, docs/decisions/, docs/plans/, AGENTS.md | done (ADR Accepted) | uncommitted |
| T-004 | User approvals D1–D3 | user | — | done | 2026-12-24 |
| M0 | Skeleton, host baseline, CI (M0-01..03) | implementation (Antigravity) | per plan | done | merged to main (PR #1) |
| M1 | Core: SSRF policy, signing, backoff, keys (M1-01..05) | implementation (Antigravity) | per plan | done | t3/hookbastion-m1 |
| M2 | Persistence, auth, API (M2-01..05) | implementation (Antigravity) | per plan | done | t3/hookbastion-m1 |
| M3 | Delivery engine and demo receiver (M3-01..04) | implementation (Antigravity) | per plan | done | t3/hookbastion-m1 |
| M4 | Demo, README, LEARNING.md, final QA (M4-01..06) | implementation; M4-05 user | per plan | in progress | t3/hookbastion-m1; only M4-05 (user) is open |

Status values: todo · in progress · review · done · blocked · pending user approval

## Integration notes
- Standalone. sarifdesk (`~/Projects/DotNet/sarifdesk`) may publish `sarifdesk.findings.changed` to `POST /api/v1/messages` (its stretch task M4-06); hookbastion treats payloads as opaque.
- Demo port 8081 so it can run next to sarifdesk's 8080.

## Done
| ID | Task | Result |
|---|---|---|
| T-002 | Research + critique | picks approved by the user 2026-12-16 |

## M2 contract coverage
The `(route, status, code)` pairs exercised in `ContractCoverageTests.RouteError_MatchesContract` are listed below. `invalid-url` and `ssrf-blocked` are tested in `EndpointsTests`:
- `POST /api/v1/endpoints`: 400 `validation-failed`, 401 `unauthenticated`, 403 `forbidden`, 409 `limit-reached`
- `GET /api/v1/endpoints`: 401 `unauthenticated`, 403 `forbidden`
- `GET /api/v1/endpoints/{id}`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `PATCH /api/v1/endpoints/{id}`: 400 `validation-failed`, 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `DELETE /api/v1/endpoints/{id}`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `POST /api/v1/endpoints/{id}/test`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `POST /api/v1/messages`: 400 `invalid-payload`, 401 `unauthenticated`, 403 `forbidden`, 413 `payload-too-large`, 415 `unsupported-media-type`, 422 `idempotency-key-reused`, 429 `rate-limited`
- `GET /api/v1/messages/{id}`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `GET /api/v1/deliveries`: 400 `validation-failed`, 401 `unauthenticated`, 403 `forbidden`
- `GET /api/v1/deliveries/{id}`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`
- `POST /api/v1/deliveries/{id}/replay`: 401 `unauthenticated`, 403 `forbidden`, 404 `not-found`, 409 `invalid-state`
