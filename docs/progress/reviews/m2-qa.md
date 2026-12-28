# M2 QA and Security Review

Verdict: PASS WITH FIXES

## Findings

### Minor

1. **`src/HookBastion.Web/Application/EndpointService.cs:234-236` — `FOR UPDATE` without an explicit transaction in `PatchAsync`**
   - **Scenario:** `PatchAsync` executes `SELECT * FROM endpoints WHERE id = {id} AND deleted_at IS NULL FOR UPDATE` without calling `BeginTransactionAsync`. In PostgreSQL auto-commit mode, the row lock is released as soon as the `SELECT` finishes, so concurrent `PATCH` or `DELETE` requests can interleave before `SaveChangesAsync`.
   - **Smallest fix:** Wrap `PatchAsync` in `await using var tx = await db.Database.BeginTransactionAsync(ct);` and commit after `SaveChangesAsync(ct)`, matching `DeleteAsync`.

## Requirement Coverage

- **FR-001, FR-002, FR-003, FR-011:** Endpoint CRUD, `whsec_` secret generation/encryption via Data Protection (`SecretProtector`), `*`/event-type subscriptions, and `hookbastion.ping` test endpoint implemented in `EndpointService`, `EndpointsApi`, and `PublishService.PingAsync`.
- **FR-004, FR-005:** Transactional outbox fan-out (`FOR SHARE` on subscribed endpoints) and per-API-key idempotency (`IX_messages_api_key_id_idempotency_key` unique violation handling + SHA-256 body hash check) implemented in `PublishService.PublishAsync`.
- **FR-009, FR-010:** Delivery queries, attempt history ordering, and atomic conditional `ReplayAsync` (`DeadLettered` + non-deleted endpoint) implemented in `DeliveryQueries` and `DeliveriesApi`.
- **FR-012, FR-015:** Admin CLI (`AdminCommands`), `KeyService`, and `/openapi/v1.json` (`Program.cs`) implemented.
- **NFR-010:** RFC 9457 `application/problem+json` with `https://hookbastion.dev/problems/<code>` and `traceId` implemented in `Problems.cs`.
- **SEC-001, SEC-005, SEC-006, SEC-007, SEC-008, SEC-009, SEC-010:** `UrlPolicy`/`IpPolicy` enforced on create and `PATCH`; `System.Net.Http` tracing excluded in `Telemetry.cs`; `ApiKeyAuthenticationHandler` + `AuthFailureLimiter` + `RateLimiting` enforce scopes and per-key/IP limits; 256 KiB chunked-safe body cap, JSON depth 64, and duplicate-key rejection enforced in `MessagesApi`.

## Missing Tests

- None identified in `ContractCoverageTests.cs` (all routes and status/problem-code pairs in the contract are exercised).

## Unverified

- `dotnet test tests/HookBastion.Web.Tests` — not run (no Docker / Testcontainers in sandbox).
- `git diff ce991d0..HEAD -- src tests` — not run (`.git` is not a valid git repository in this sandbox).
- `dotnet build --no-restore -m:1` — **PASSED** (0 warnings, 0 errors).
- `dotnet test tests/HookBastion.Core.Tests --no-build` — **PASSED** (243/243).
