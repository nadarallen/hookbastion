# Tasks & Project State — hookbastion

_Owner: coordinator. Read this first in every session. Detail goes in linked files; keep this one short._

## Handoff
- **Goal right now:** M0 is built and reviewed on `t3/hookbastion-m0`; it waits for a PR into main (CI runs only there).
- **State:** M0-01 to M0-03 done; review fixes in `fe09ce9`. No M1 code yet.
- **Last verified state:** `fe09ce9`: build with 0 warnings, 12 tests passed, format clean, no vulnerable packages (2026-12-24). CI has not run yet.
- **Next action:** the user decides on a draft PR for M0; once CI is green, tick the M0 exit gate, then brief M1.
- **Follow-ups:** `bad-request` is used for 4xx statuses that `API_CONTRACTS.md` section 2 does not list; add it there or replace it in M2. For M3, keep `System.Net.Http.HttpClient` logs from exporting full URLs (SEC-007).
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
| M0 | Skeleton, host baseline, CI (M0-01..03) | implementation (Antigravity) | per plan | review | t3/hookbastion-m0; [review](reviews/m0.md) |
| M1 | Core: SSRF policy, signing, backoff, keys (M1-01..05) | implementation (Antigravity) | per plan | todo | — |
| M2 | Persistence, auth, API (M2-01..05) | implementation (Antigravity) | per plan | todo | — |
| M3 | Delivery engine and demo receiver (M3-01..04) | implementation (Antigravity) | per plan | todo | — |
| M4 | Demo, README, LEARNING.md, final QA (M4-01..06) | implementation; M4-05 user | per plan | todo | — |

Status values: todo · in progress · review · done · blocked · pending user approval

## Integration notes
- Standalone. sarifdesk (`~/Projects/DotNet/sarifdesk`) may publish `sarifdesk.findings.changed` to `POST /api/v1/messages` (its stretch task M4-06); hookbastion treats payloads as opaque.
- Demo port 8081 so it can run next to sarifdesk's 8080.

## Done
| ID | Task | Result |
|---|---|---|
| T-002 | Research + critique | picks approved by the user 2026-12-16 |
