# AGENTS.md — hookbastion

Category: **DotNet** · Path: `~/Projects/DotNet/hookbastion` · Created: 2026-12-16

This repo is **hookbastion**, an SSRF-safe, signed, retrying webhook delivery service (ASP.NET Core 10,
EF Core 10, PostgreSQL outbox). Claude owns planning, architecture and review; **Google Antigravity
writes all code and unit tests**. The plan is binding: if you think it is wrong, stop and write the
question into `docs/progress/TASKS.md` (Handoff → Blockers) instead of improvising.

For Claude sessions this project also follows the global delegation-first workflow in
`~/.claude/CLAUDE.md`; this file wins where they conflict.

## 1. Read first, in this order
1. `docs/progress/TASKS.md`
2. `docs/plans/IMPLEMENTATION_PLAN.md` (your work queue)
3. `docs/ARCHITECTURE.md` (especially §5 delivery pipeline and §6 SSRF guard) and `docs/API_CONTRACTS.md`
4. `docs/REQUIREMENTS.md` (stable IDs FR-, NFR-, SEC-; never drop or renumber one)
5. `docs/decisions/0001-stack-and-scope.md`
6. The existing code under `src/`, `samples/` and `tests/` before changing it.

## 2. How to work
- **One milestone per delegation** (M0 → M4), task by task in the plan's order. **STOP at the end of
  that milestone. Do not start the next one.** Report and wait.
- For every task:
  1. Write the tests named in the task first where practical, then the code.
  2. Run the acceptance command (`A-NET`, `A-MIG` or `A-DEMO`, defined at the top of the plan). Base:
     `dotnet build -warnaserror && dotnet test && dotnet format --verify-no-changes`.
  3. Only when it passes and the definition of done holds, tick the checkbox in
     `docs/plans/IMPLEMENTATION_PLAN.md` and update the board in `docs/progress/TASKS.md`.
  4. **Exactly one commit per task**: `type(scope): <TASK-ID> <summary>` (e.g.
     `feat(ssrf): M1-01 add IpPolicy with IPv6 and mapped ranges`). **Never push.** No remotes, tags,
     releases or pull requests.
- Every change ships with tests. Never delete, skip or weaken a test to get green; fix the code or
  explain in the commit message why the test was wrong.
- Write **UNVERIFIED** for anything you could not run. Never tick what you did not run.
- Do not edit `docs/decisions/`, `docs/REQUIREMENTS.md`, `docs/ARCHITECTURE.md` or `docs/API_CONTRACTS.md`.
  A contract that looks wrong is a blocker, not something to fix yourself.
- Task M4-05 belongs to **the user**. Do not write it.
- Open decisions (D1–D3 in the plan) are the user's. Use the documented default.

## 3. Hard rules (never break these)
- **No secrets in the repo**: not in code, `appsettings*.json`, tests, scripts, logs, test output,
  commit messages or screenshots. Config from environment variables or `dotnet user-secrets`;
  `.env.example` has names with empty values; `.env` is git-ignored. The demo script passes the
  receiver secret through a tmpfs file at runtime only.
- **The SSRF guard is the product.** Never set `AllowAutoRedirect=true`, never enable a proxy on the
  delivery client, never connect to an address that `IpPolicy` did not approve inside
  `ConnectCallback`, never weaken a blocked range, never make `169.254.169.254` or `fd00:ec2::254`
  allowable. `Ssrf:AllowedCidrs` and `Ssrf:AllowHttp` are for tests and the labelled demo only.
- **Never log or store** signing secrets, API keys, `Authorization` headers, request bodies, or the
  path/query of an endpoint URL. Never add `OpenTelemetry.Instrumentation.Http` or listen to the
  `System.Net.Http` activity source.
- **Free tier only.** No paid service or cloud deploy. GitHub Actions on a public repo and local Docker only.
- **Tests never use the internet.** Receivers run in-test on `127.0.0.1`; DNS is faked with `FakeDnsResolver`.
- Never add, upgrade or remove a dependency outside §5. Need one? Stop and ask.
- Never commit `bin/`, `obj/`, `TestResults/`, coverage output, `.env` or Data Protection key files.

## 4. Environment
- .NET SDK **10.0.405** or a later 10.0 feature band (`global.json`). It is **not installed** on the
  dev machine yet; installing it needs the user's approval (TASKS.md blocker).
- Docker is required for integration tests and the demo.
- Commands: setup `dotnet restore && dotnet tool restore`; test `dotnet test`; unit only
  `dotnet test tests/HookBastion.Core.Tests`; run `dotnet run --project src/HookBastion.Web`
  (needs `ConnectionStrings__HookBastion`); demo `docker compose up -d --build --wait && bash scripts/demo.sh`.

## 5. Allowed dependencies (exact versions in `Directory.Packages.props`)
Production:
- .NET 10 shared frameworks `Microsoft.NETCore.App`, `Microsoft.AspNetCore.App` (in-box)
- `Microsoft.AspNetCore.OpenApi` 10.0.16
- `Microsoft.EntityFrameworkCore` 10.0.16, `Microsoft.EntityFrameworkCore.Design` 10.0.16 (`PrivateAssets=all`)
- `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4
- `Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore` 10.0.16
- `OpenTelemetry.Extensions.Hosting` 1.22.0, `OpenTelemetry.Instrumentation.AspNetCore` 1.21.0, `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.22.0
Test only:
- `xunit.v3` 4.0.4, `xunit.runner.visualstudio` 4.0.2, `Microsoft.NET.Test.Sdk` 18.13.0
- `Microsoft.AspNetCore.Mvc.Testing` 10.0.16, `Testcontainers.PostgreSql` 4.17.0
- `Microsoft.Extensions.TimeProvider.Testing` 10.11.1, `coverlet.collector` 10.1.1
Tools: `dotnet-ef` 10.0.16 (local tool manifest).
Container images: `mcr.microsoft.com/dotnet/sdk:10.0`, `mcr.microsoft.com/dotnet/aspnet:10.0`, `postgres:17-alpine`, `jaegertracing/jaeger:2.23.0` (optional profile).
CI actions: `actions/checkout@v4`, `actions/setup-dotnet@v4`, `actions/upload-artifact@v4`.
**Not allowed**: Polly / `Microsoft.Extensions.Http.Resilience`, `OpenTelemetry.Instrumentation.Http`,
Prometheus exporters, any IP-range or SSRF library, FluentAssertions, Moq, NSubstitute, FluentValidation,
Serilog, MediatR, AutoMapper, Swashbuckle.

## 6. Module ownership
| Path | Owner role |
|---|---|
| `docs/progress/`, `docs/REQUIREMENTS.md`, `docs/PROJECT_BRIEF.md`, `AGENTS.md` | coordinator (Antigravity may tick plan checkboxes and update the TASKS.md board and Handoff) |
| `docs/ARCHITECTURE.md`, `docs/API_CONTRACTS.md`, `docs/decisions/`, `docs/plans/` | architect |
| `src/`, `samples/`, `tests/`, `scripts/`, `Dockerfile`, `docker-compose.yml`, `.github/`, root build files, `README.md`, `LICENSE`, `docs/LEARNING.md`, `docs/screenshots/` | implementation (Antigravity), one milestone worktree at a time |
| M4-05 files (listed in the plan) | the user |
| `docs/progress/reviews/` | qa-reviewer |

## 7. When you finish a milestone
Update the Handoff section of `docs/progress/TASKS.md` (last verified state with commands and results,
next action, blockers). Then **stop** and report (≤ 40 lines):
```
STATUS: done | partial | blocked
SUMMARY: <2-3 lines>
CHANGES: <commit hash — task ID — summary>, one per line
VERIFICATION: <command → result>; UNVERIFIED: <items>
DETAILS: <path> | none
DECISIONS NEEDED: <questions> | none
RISKS / FOLLOW-UPS: <≤5 bullets>
```
