# M3 Security Review — Delivery Engine

Verdict: PASS

## Findings

### Minor
1. **Multi-instance Data Protection key-sharing not documented** (`docs/ARCHITECTURE.md:235`, `README.md`)
   - **Scenario**: Neither `docs/ARCHITECTURE.md` nor `README.md` states that multiple HookBastion instances must share the same `DataProtection:KeysPath` directory. An instance that cannot decrypt an endpoint's `SecretProtected` throws in `DeliveryProcessor.ProcessOneAsync`, leaving the delivery `InFlight` until its lease expires, repeatedly consuming `AttemptCount` until dead-lettered.
   - **Smallest fix**: Add a note to `docs/ARCHITECTURE.md` (§10 config table for `DataProtection__KeysPath`) and `README.md` that all instances sharing a database must mount the same `DataProtection:KeysPath` volume.

## Security Checklist Verification
- **SSRF & Connection Pinning**: `PinnedConnectionFactory.ConnectAsync` (`src/HookBastion.Web/Delivery/PinnedConnectionFactory.cs`) validates every resolved IP via `IpPolicy.Evaluate` before connecting a `Socket` directly to `addresses[0]`. `SocketsHttpHandler` (`src/HookBastion.Web/Program.cs:78-89`) sets `AllowAutoRedirect = false`, `UseProxy = false`, `UseCookies = false`, `AutomaticDecompression = None`, `ConnectTimeout = 5s`, `MaxResponseHeadersLength = 16`, and `DeliveryClient.BuildRequest` sets `ConnectionClose = true` so pooled connections never bypass `ConnectCallback`.
- **Redirects**: `DeliveryClient.SendAsync` (`src/HookBastion.Web/Delivery/DeliveryClient.cs`) loops up to `SsrfOptions.MaxRedirects`, follows only 307/308, resolves `Location` against the current URI, and re-runs `UrlPolicy.Check` and `ConnectCallback` on every hop. Other 3xx or exceeded hops return `RedirectRejected` (`DeadLettered`).
- **Resource Caps**: `DeliveryClient` enforces `AttemptTimeout` (default 10s) across all hops, uses `HttpCompletionOption.ResponseHeadersRead`, reads at most 4 KiB (`MaxBodyReadBytes`), and strips control/bidi characters into a ≤ 1 KiB UTF-8 snippet.
- **No Secret/URL Leaks**: `Program.cs` sets `ActivityHeadersPropagator = null` and `.RemoveAllLoggers()`; `Telemetry.cs` excludes `System.Net.Http`. `DeliveryClient` logs only host, port, outcome, and status; `FormatSafeError` emits only `SsrfBlockedException.Reason`, `SocketErrorCode`, or generic text.
- **Concurrency & Retention**: `DeliveryProcessor.ClaimBatchAsync` uses `FOR UPDATE OF d SKIP LOCKED` with `LockToken`-conditional `ExecuteUpdateAsync` in `PersistOutcomeAsync`. `RetentionJob` deletes only `Succeeded`/`DeadLettered` deliveries past `Retention:Days` and orphaned messages.
- **Demo Receiver**: `DemoReceiverApp.cs` verifies signatures over raw bytes with 5-minute tolerance, bounds state to 10,000 IDs under a lock, and strips control characters before logging.

## Requirement Coverage
- **FR-006, FR-007, FR-008, FR-009, FR-013, FR-014**: Implemented as specified.
- **SEC-001..SEC-005, SEC-007, SEC-011**: Implemented as specified.

## Unverified
- `dotnet build` and `dotnet test` could not run in the sandbox (read-only `.nuget/NuGet/NuGet.Config` and no Docker).
