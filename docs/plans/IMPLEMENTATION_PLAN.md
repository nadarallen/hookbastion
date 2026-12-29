# Implementation plan: hookbastion v1 (M0–M4)

Status: planning complete 2026-12-16 (architect). To be handed to **Google Antigravity** one milestone at a time.
Read first: `AGENTS.md`, `docs/progress/TASKS.md`, `docs/PROJECT_BRIEF.md`, `docs/REQUIREMENTS.md`,
`docs/ARCHITECTURE.md`, `docs/API_CONTRACTS.md`, `docs/decisions/0001-stack-and-scope.md`.

Work **milestone by milestone, task by task, in the order below**. Do not start a milestone until the
previous exit gate is ticked by the coordinator. **STOP at the end of each milestone. Do not start the
next one. Do not push.**
Tick a task's checkbox only after its acceptance command passed and its definition of done holds.

Estimated effort: M0 1.5 days, M1 3 days, M2 3 days, M3 3.5 days, M4 2.5 days ≈ 13.5 working days.

---

## Conventions used by every task

**Acceptance commands** (repo root; Docker running for integration tests)
- `A-NET`: `dotnet build -warnaserror && dotnet test && dotnet format --verify-no-changes`
- `A-MIG`: `A-NET` plus `dotnet tool restore && dotnet ef migrations has-pending-model-changes --project src/HookBastion.Data --startup-project src/HookBastion.Web` (no pending changes) and the test `Migrations_ApplyToEmptyDatabase_Succeed` passing.
- `A-DEMO`: `A-NET` plus `docker compose up -d --build --wait && bash scripts/demo.sh && curl -fsS http://127.0.0.1:8081/health/ready && docker compose down -v`

**Definition of done (every task)**
1. Every listed test exists with the given name, asserts what is described, and passes. No test uses the internet; HTTP receivers are in-test Kestrel apps on `127.0.0.1`; DNS is faked with `FakeDnsResolver` where a hostname matters.
2. The acceptance command passes with zero failures and zero warnings.
3. No secret, personal data or home-directory path in the repo, fixtures, logs or test output.
4. Only packages from AGENTS.md §5, at the versions in `Directory.Packages.props`.
5. `README.md`, `.env.example` and `docs/` updated when settings, commands or behaviour change.
6. One commit per task: `type(scope): <TASK-ID> <summary>` with the checkbox ticked in that commit. Never push.
7. New public types and non-obvious methods carry `///` comments that explain *why*, for a reader new to C#.

**Test layout and naming**: unit `tests/HookBastion.Core.Tests/<Area>/`, integration `tests/HookBastion.Web.Tests/<Area>/` with `[Trait("Category","Integration")]`; names `Method_Scenario_Expected`.

---

## Open decisions (the user must answer; do not guess)

| ID | Question | Affects | Default until answered |
|---|---|---|---|
| D1 | Approve installing the .NET 10 SDK (10.0.405+)? | all | **Blocked** until approved. |
| D2 | Build order relative to sarifdesk and the earlier projects. | start date | Start after sarifdesk M2 exit gate, and only when the user says go. |
| D3 | Accept ADR 0001 (stack, scope, SSRF design)? | all | Proceed once approved. |

---

## Milestone overview

| Milestone | Scope | Tasks | Exit gate |
|---|---|---|---|
| M0 | Skeleton, host baseline, CI, licence | 3 | `A-NET` green; coordinator confirms CI after the first push |
| M1 | Core: IP policy, URL policy, signing, backoff/classifier, key format | 5 | SSRF and signing branch coverage ≥ 95 %; independent security review |
| M2 | Persistence, auth, endpoints API, publish API, queries and replay | 5 | Every route and error code integration-tested; QA review |
| M3 | Delivery: pinned client, processor with leases, worker, demo receiver | 4 | DNS-rebinding, redirect and concurrency tests pass; security QA review |
| M4 | Demo, CI hardening, README, LEARNING.md, user feature, final QA | 6 | Final QA PASS; user can explain the SSRF guard and the lease loop |
| **Total** | | **23** | |

---

# M0: Skeleton, host baseline, CI

### [x] M0-01 Solution skeleton and build settings
- Requirements: NFR-001, NFR-002.
- Files: `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `HookBastion.slnx`, `.config/dotnet-tools.json`, `src/HookBastion.Core/*.csproj`, `src/HookBastion.Data/*.csproj`, `src/HookBastion.Web/*.csproj`, `src/HookBastion.Web/Program.cs`, `samples/HookBastion.DemoReceiver/*.csproj` + `Program.cs` (hello endpoint only), `tests/HookBastion.Core.Tests/*`, `tests/HookBastion.Web.Tests/*`.
- Behaviour: same build settings as described in ARCHITECTURE §2/§3 (`net10.0`, nullable, `AnalysisLevel latest-recommended`, `EnforceCodeStyleInBuild`, central package management, `InvariantGlobalization`); `Program.cs` maps `/health/live` and ends with `public partial class Program;`.
- Tests: `Assembly_Loads_HasExpectedName`; `Live_Returns200`.
- Acceptance: `A-NET`. DoD: `dotnet --version` and command results in the commit message.

### [x] M0-02 Web host baseline: problem details, security headers, telemetry, time
- Requirements: NFR-006, NFR-010, SEC-007.
- Files: `src/HookBastion.Web/Program.cs`, `src/HookBastion.Web/Api/Problems.cs`, `src/HookBastion.Web/Observability/Telemetry.cs`, `src/HookBastion.Web/appsettings.json`, `tests/HookBastion.Web.Tests/Host/*`.
- Behaviour: problem details with `type` `https://hookbastion.dev/problems/<code>` and `traceId`; exception handler without stack traces outside Development; response headers `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `Cache-Control: no-store` on `/api`; `TimeProvider.System`; OTel tracing/metrics/logging with `ActivitySource`/`Meter` `HookBastion`, OTLP only when the env var is set, **no HTTP client instrumentation and no `System.Net.Http` source**; `AddServerHeader=false`.
- Tests: `Problem_HasTypeUriAndTraceId`; `UnhandledException_Production_NoStackTrace`; `ApiResponse_HasNoStoreAndNosniff`; `Telemetry_DoesNotListenToSystemNetHttp` (assert the configured tracer sources exclude `System.Net.Http`); `ServerHeader_IsAbsent`.
- Acceptance: `A-NET`.

### [x] M0-03 GitHub Actions CI, licence, README stub, env example
- Requirements: NFR-002, NFR-003, NFR-007, SEC-012, SEC-013.
- Files: `.github/workflows/ci.yml`, `LICENSE`, `README.md`, `.env.example`, `.dockerignore`.
- Behaviour: same CI shape as sarifdesk's M0-03 (checkout, setup-dotnet from `global.json`, restore, format verify, build `-warnaserror`, test with coverage, vulnerable-package check, `permissions: contents: read`, no secrets, no deploy). MIT `LICENSE` (year 2026, holder = `git config user.name`; ask if unset). README stub. `.env.example`: `POSTGRES_PASSWORD=`, `ConnectionStrings__HookBastion=` empty.
- Tests: YAML parse check with `python3 -c "import yaml; yaml.safe_load(open('.github/workflows/ci.yml'))"`; `actionlint` if available, else UNVERIFIED.
- Acceptance: `A-NET` and the YAML check.

**M0 exit gate:** [ ] 3 tasks ticked · [ ] coordinator pushed and CI is green · [ ] TASKS.md Handoff updated. **STOP.**

---

# M1: Core logic (pure C#, no database, no sockets)

### [x] M1-01 `IpPolicy` and blocked ranges
- Requirements: SEC-002, SEC-003, SEC-005.
- Files: `src/HookBastion.Core/Ssrf/IpPolicy.cs`, `BlockedRanges.cs`, `SsrfOptions.cs`, `SsrfDecision.cs`, `tests/HookBastion.Core.Tests/Ssrf/IpPolicyTests.cs`.
- Signatures: `public sealed class IpPolicy(SsrfOptions options) { public SsrfDecision Evaluate(IPAddress address); public SsrfDecision EvaluateAll(IReadOnlyList<IPAddress> addresses); }`; `public readonly record struct SsrfDecision(bool Allowed, string Reason)`.
- Behaviour: ARCHITECTURE §6.2 exactly, using `System.Net.IPNetwork.Parse`/`Contains`. `EvaluateAll` blocks on an empty list (`no-addresses`) and when any address is blocked (`mixed-answer` if some were allowed).
- Tests (`[Theory]`, one `InlineData` per address):
  - `Evaluate_Blocked_ReturnsReason`: `0.0.0.0`, `0.1.2.3`, `10.0.0.1`, `100.64.0.1`, `127.0.0.1`, `127.255.255.254`, `169.254.0.1`, `169.254.169.254` (reason `metadata`), `172.16.0.1`, `172.31.255.255`, `192.0.0.1`, `192.0.2.1`, `192.88.99.1`, `192.168.1.1`, `198.18.0.1`, `198.51.100.1`, `203.0.113.1`, `224.0.0.1`, `240.0.0.1`, `255.255.255.255`, `::`, `::1`, `::ffff:127.0.0.1`, `::ffff:169.254.169.254`, `::ffff:10.0.0.1`, `::127.0.0.1`, `::8.8.8.8` (IPv4-compatible, always blocked), `64:ff9b::7f00:1`, `64:ff9b::a9fe:a9fe`, `64:ff9b:1::1`, `100::1`, `2001::1`, `2001:db8::1`, `2002:7f00:1::1`, `fc00::1`, `fd00:ec2::254` (`metadata`), `fe80::1`, `fec0::1`, `ff02::1`. Do **not** add ranges that are not in ARCHITECTURE §6.2; propose them as a blocker instead.
  - `Evaluate_Allowed_Boundaries`: `1.1.1.1`, `8.8.8.8`, `172.15.255.255`, `172.32.0.0`, `100.63.255.255`, `100.128.0.0`, `169.253.255.255`, `192.167.255.255`, `2606:4700:4700::1111`, `::ffff:8.8.8.8`, `64:ff9b::808:808`.
  - `Evaluate_AllowedCidrs_Reallows127`: options `127.0.0.1/32` → `127.0.0.1` allowed, `127.0.0.2` blocked.
  - `Evaluate_AllowedCidrs_NeverReallowsMetadata`: options `169.254.0.0/16` and `fd00::/8` → `169.254.169.254` and `fd00:ec2::254` still blocked; `169.254.1.1` allowed.
  - `EvaluateAll_Empty_Blocked`; `EvaluateAll_PublicAndPrivate_Blocked`; `EvaluateAll_AllPublic_Allowed`.
- Acceptance: `A-NET`.

### [x] M1-02 `UrlPolicy`
- Requirements: SEC-001, SEC-004.
- Files: `src/HookBastion.Core/Ssrf/UrlPolicy.cs`, `tests/HookBastion.Core.Tests/Ssrf/UrlPolicyTests.cs`.
- Signature: `public SsrfUrlResult Check(string url)` and `Check(Uri uri)` → `{ Ok, ErrorCode ("invalid-url" | "ssrf-blocked"), Reason, Uri? }`.
- Behaviour: SEC-001 list; IP-literal hosts go through `IpPolicy`; hostnames: lower-case, strip one trailing dot, reject `localhost`, `*.localhost`, and ambiguous numeric hosts (`^[0-9.]+$` that is not a valid dotted quad, `^0x`, any label with a leading `0` followed by digits, e.g. `0177.0.0.1`). IDN hosts are converted with `IdnMapping` before checks.
- Tests (`[Theory]`): reject `ftp://a.example`, `file:///etc/passwd`, `https://user:pw@a.example/`, `https://a.example/#x`, `https://a.example:22/`, `http://a.example/` (when `AllowHttp=false`), `https://localhost/`, `https://LOCALHOST./`, `https://foo.localhost/`, `https://127.0.0.1/`, `https://[::1]/`, `https://[::ffff:169.254.169.254]/`, `https://2130706433/`, `https://0x7f000001/`, `https://0177.0.0.1/`, `https://127.1/`, relative `/hook`, a 2049-char URL; accept `https://hooks.example.com/x?y=1`, `https://hooks.example.com:8443/`, `http://a.example:8080/` when `AllowHttp=true`, `https://bücher.example/`.
- Acceptance: `A-NET`.

### [x] M1-03 Standard Webhooks signer and verifier
- Requirements: FR-002, FR-007, SEC-006.
- Files: `src/HookBastion.Core/Signing/*`, `tests/HookBastion.Core.Tests/Signing/*`.
- Signatures: `EndpointSecret.Generate() -> string` (`whsec_` + base64 of 32 bytes), `EndpointSecret.Decode(string) -> byte[]`; `WebhookSigner.Sign(byte[] secret, string id, long timestamp, ReadOnlySpan<byte> body) -> string` (`v1,<base64>`); `WebhookVerifier.Verify(string secret, IReadOnlyDictionary<string,string> headers, ReadOnlySpan<byte> body, DateTimeOffset now, TimeSpan tolerance) -> VerifyResult` (accepts a space-separated list of signatures, any match passes; constant-time compare).
- Tests: `Sign_KnownAnswer_MatchesHardCodedValue` (fixed secret/id/ts/body; expected value computed once with an independent `openssl dgst -sha256 -hmac` style calculation documented in the test comment); `Verify_RoundTrip_Ok`; `Verify_TamperedBody_Fails`; `Verify_OldTimestamp_Fails`; `Verify_FutureTimestampBeyondTolerance_Fails`; `Verify_MultipleSignaturesOneValid_Ok`; `Verify_MissingHeader_Fails`; `Generate_Is32BytesAndPrefixed`; `Decode_BadPrefix_Throws`.
- Acceptance: `A-NET`.

### [x] M1-04 `Backoff`, `RetryAfter` and `AttemptClassifier`
- Requirements: FR-008.
- Files: `src/HookBastion.Core/Delivery/*`, `tests/HookBastion.Core.Tests/Delivery/*`.
- Signatures: `Backoff.NextDelay(int attempt, BackoffOptions o, double random01) -> TimeSpan`; `RetryAfter.TryParse(string? header, DateTimeOffset now, out TimeSpan delay)`; `AttemptClassifier.Classify(int? httpStatus, Exception? error) -> (AttemptOutcome Outcome, bool Retryable)`; `DeliveryStatus` and `AttemptOutcome` enums.
- Tests: `NextDelay_Attempt1_Between5And10s`; `NextDelay_Grows_Exponentially`; `NextDelay_NeverExceedsCap`; `NextDelay_Random0And1_Bounds`; `RetryAfter_Seconds`; `RetryAfter_HttpDate`; `RetryAfter_Garbage_False`; classifier `[Theory]` for every row of ARCHITECTURE §5.4 (200, 204, 302, 307-over-limit, 400, 401, 404, 408, 410, 429, 500, 503, `TaskCanceledException` timeout, `HttpRequestException` with `SocketError.ConnectionRefused`, `SsrfBlockedException`).
- Acceptance: `A-NET`.

### [x] M1-05 `ApiKeyFormat` and scopes
- Requirements: SEC-008.
- Files: `src/HookBastion.Core/Keys/*`, `tests/HookBastion.Core.Tests/Keys/*`.
- Behaviour: as sarifdesk's design with prefix `hb_` and scopes `[Flags] KeyScope { Publish=1, Admin=2 }` (independent code; do not reference sarifdesk).
- Tests: `Generate_Format_MatchesPattern`; `TryParse_WrongPrefix_False`; `TryParse_Valid_ReturnsHash`; `Verify_ConstantTime_DifferentLengthFalse`; `Scope_Parse_Unknown_Throws`.
- Acceptance: `A-NET`.

**M1 exit gate:** [ ] 5 tasks ticked · [ ] branch coverage of `Ssrf/` and `Signing/` ≥ 95 % (report the numbers) · [ ] independent security review `docs/progress/reviews/m1-security.md` PASS. **STOP.**

---

# M2: Persistence, auth and API

### [x] M2-01 DbContext, entities, migration, Data Protection, test fixture
- Requirements: FR-001, FR-004, FR-009, SEC-006.
- Files: `src/HookBastion.Data/**`, `src/HookBastion.Web/Program.cs`, `src/HookBastion.Web/Application/SecretProtector.cs`, `tests/HookBastion.Web.Tests/Infrastructure/*`, `tests/HookBastion.Web.Tests/Data/*`.
- Behaviour: ARCHITECTURE §7 (snake_case, constraints, partial unique index on idempotency). Migration `0001_Initial`. `AddDataProtection().SetApplicationName("hookbastion").PersistKeysToFileSystem(KeysPath)` (ephemeral in tests). `/health/ready` checks the DB. Postgres fixture as in sarifdesk.
- Tests: `Migrations_ApplyToEmptyDatabase_Succeed`; `Deliveries_DuplicateMessageEndpoint_Violates`; `Messages_SameIdempotencyKeySameApiKey_Violates`; `Messages_NullIdempotencyKeys_DoNotConflict`; `SecretProtector_RoundTrip`; `SecretProtector_StoredValueIsNotPlaintext`; `Ready_DatabaseDown_503`.
- Acceptance: `A-MIG`.

### [x] M2-02 API-key auth, scopes, rate limits, admin CLI
- Requirements: FR-012, SEC-008, SEC-009, SEC-012.
- Files: `src/HookBastion.Web/Auth/*`, `src/HookBastion.Web/Cli/*`, `src/HookBastion.Web/Program.cs`, `tests/HookBastion.Web.Tests/Auth/*`, `tests/HookBastion.Web.Tests/Cli/*`.
- Tests: `NoHeader_401`; `RevokedKey_401SameBody`; `PublishKeyOnAdminRoute_403`; `KeysCreate_PrintsOnce_StoresHashOnly`; `KeysList_NoSecrets`; `Publish_601stInWindow_429WithRetryAfter` (limit lowered in config); `Logs_NeverContainBearerSecret`.
- Acceptance: `A-NET`.

### [x] M2-03 Endpoints API with registration-time SSRF checks
- Requirements: FR-001..003, SEC-001, SEC-005, SEC-006, SEC-010.
- Files: `src/HookBastion.Web/Api/EndpointsApi.cs`, `src/HookBastion.Web/Api/Dtos.cs`, `src/HookBastion.Web/Application/EndpointService.cs`, `src/HookBastion.Web/Delivery/IDnsResolver.cs`, `src/HookBastion.Web/Delivery/SystemDnsResolver.cs`, `tests/HookBastion.Web.Tests/Api/EndpointsTests.cs`, `tests/HookBastion.Web.Tests/Infrastructure/FakeDnsResolver.cs`.
- Behaviour: API_CONTRACTS §3/§4; `UrlPolicy` then best-effort DNS (2 s timeout) through `IDnsResolver`; any blocked resolved address → 400 `ssrf-blocked`; unresolvable → accepted. Secret generated, encrypted, returned once. Soft delete cancels pending/in-flight deliveries.
- Tests: `Create_Valid_201WithSecretOnce` (GET afterwards has no `secret`); `Create_MetadataIp_400SsrfBlocked`; `Create_Ipv4MappedLoopback_400`; `Create_HostResolvingToPrivate_400` (FakeDnsResolver); `Create_HostResolvingMixed_400`; `Create_Unresolvable_201`; `Create_101stEndpoint_409`; `Create_BadEventType_400`; `Patch_NullField_400`; `Patch_UrlToPrivate_400`; `Delete_CancelsPendingDeliveries`; `Get_Deleted_404`; `Responses_NeverContainSecretAfterCreate`.
- Acceptance: `A-NET`.

### [x] M2-04 Publish API: idempotency and fan-out in one transaction
- Requirements: FR-004, FR-005, SEC-010, NFR-009.
- Files: `src/HookBastion.Web/Api/MessagesApi.cs`, `src/HookBastion.Web/Application/PublishService.cs`, `tests/HookBastion.Web.Tests/Api/PublishTests.cs`.
- Behaviour: ARCHITECTURE §5.1.
- Tests: `Publish_TwoSubscribers_202TwoDeliveries`; `Publish_WildcardAndExactSubscribers_BothGetIt`; `Publish_DisabledEndpoint_NoDelivery`; `Publish_NoSubscribers_202Empty`; `Publish_SameKeySameBody_200SameResult`; `Publish_SameKeyDifferentBody_422`; `Publish_SameKeyConcurrent_OneMessage` (`Task.WhenAll` × 5); `Publish_DifferentApiKeysSameIdempotencyKey_TwoMessages`; `Publish_PayloadArray_400`; `Publish_Depth65_400`; `Publish_257KiB_413`; `Publish_TextPlain_415`; `Publish_StoredBody_IsExactEnvelopeBytes`.
- Acceptance: `A-NET`.

### [x] M2-05 Message and delivery queries, replay, ping, OpenAPI
- Requirements: FR-009..011, FR-015.
- Files: `src/HookBastion.Web/Api/DeliveriesApi.cs`, `src/HookBastion.Web/Api/MessagesApi.cs`, `src/HookBastion.Web/Application/DeliveryQueries.cs`, `src/HookBastion.Web/Api/EndpointsApi.cs` (ping route), `src/HookBastion.Web/Program.cs`, `tests/HookBastion.Web.Tests/Api/DeliveriesTests.cs`.
- Tests: `Deliveries_FilterByStatus`; `DeliveryDetail_AttemptsOldestFirst` (seed attempts directly); `Replay_DeadLettered_202ResetsAttemptsKeepsHistory`; `Replay_Succeeded_409`; `Ping_CreatesDeliveryOnlyForThatEndpoint`; `Message_DoesNotReturnBody`; `OpenApi_ListsAllV1Routes` (excluding the reserved `/stats`).
- Acceptance: `A-NET`.

**M2 exit gate:** [ ] 5 tasks ticked · [ ] every route and error code in API_CONTRACTS has an integration test (list them) · [ ] QA review `docs/progress/reviews/m2-qa.md` PASS. **STOP.**

---

# M3: Delivery engine

### [x] M3-01 Pinned connection factory and `DeliveryClient`
- Requirements: FR-007, FR-009, SEC-002..004, SEC-007, SEC-011.
- Files: `src/HookBastion.Web/Delivery/PinnedConnectionFactory.cs`, `src/HookBastion.Web/Delivery/DeliveryClient.cs`, `src/HookBastion.Web/Program.cs` (named `HttpClient` with the handler from ARCHITECTURE §6.1), `tests/HookBastion.Web.Tests/Delivery/DeliveryClientTests.cs`, `tests/HookBastion.Web.Tests/Infrastructure/TestReceiver.cs`.
- Behaviour: ARCHITECTURE §5.3 and §6. `TestReceiver` is a real Kestrel app on `127.0.0.1:0` whose routes can return any status, `Location`, delay or large body, and record received headers.
- Tests: `Send_Success_SignatureVerifiesAtReceiver`; `Send_HostHeaderIsHostname_ConnectionUsesPinnedIp` (FakeDnsResolver `receiver.test` → 127.0.0.1; receiver sees `Host: receiver.test:<port>`; attempt `resolvedIp == "127.0.0.1"`); `Send_HostResolvesToBlocked_SsrfBlockedNoConnection` (receiver's request count stays 0); `Send_DnsRebinding_SecondResolutionPrivate_Blocked` (FakeDnsResolver returns 127.0.0.1 (allowlisted) for the registration lookup, then `10.0.0.5` at connect → `SsrfBlocked`); `Send_MixedAnswer_Blocked`; `Send_307ToAllowedPath_Followed`; `Send_307ToMetadata_SsrfBlocked`; `Send_307ToIpv4MappedLoopbackNotAllowlisted_Blocked` (`[::ffff:127.0.0.2]`); `Send_302_RedirectRejected`; `Send_FourRedirects_RedirectRejected`; `Send_SlowReceiver_TimeoutAfter10s` (`AttemptTimeout` lowered to 500 ms in the test); `Send_HugeBody_SnippetCapped1KiB`; `Send_ControlCharsInBody_SnippetSanitised`; `Send_ProxyEnvVarSet_Ignored` (`HTTPS_PROXY` set to a dead address; delivery still succeeds); `Logs_NeverContainPathQueryOrSecret` (URL with `?token=s3cr3t`; capture logs and the attempt row).
- Acceptance: `A-NET`.

### [x] M3-02 `DeliveryProcessor`: claim with leases, attempt, persist, retry, dead-letter
- Requirements: FR-006, FR-008, FR-009, NFR-004.
- Files: `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`, `tests/HookBastion.Web.Tests/Delivery/DeliveryProcessorTests.cs`.
- Signature: `public Task<int> RunOnceAsync(CancellationToken ct)` (returns deliveries processed).
- Behaviour: ARCHITECTURE §5.2–§5.4; `FakeTimeProvider` drives `now`; writes conditional on `lock_token`.
- Tests: `RunOnce_Success_MarksSucceededWithOneAttempt`; `RunOnce_500_SchedulesRetryWithBackoff`; `RunOnce_429RetryAfter_Honoured`; `RunOnce_400_DeadLettersImmediately`; `RunOnce_SsrfBlocked_DeadLetters`; `RunOnce_MaxAttemptsReached_DeadLetters`; `RunOnce_NotDueYet_Skipped`; `RunOnce_DisabledEndpoint_Skipped`; `RunOnce_ExpiredLease_Reclaimed` (row `InFlight` with past `locked_until`); `RunOnce_StaleLockToken_WriteIgnored`; `TwoProcessorsConcurrently_EachDeliveryAttemptedOnce` (two processors, 200 deliveries, `Task.WhenAll`; receiver counts exactly 200 requests and 200 distinct `webhook-id`+endpoint pairs); `Replay_ThenRunOnce_Delivers`; `PublishToReceipt_Under2s` (NFR-004, measured with the real worker loop enabled, logs the time; asserts < 5 s for CI tolerance).
- Acceptance: `A-NET`.

### [x] M3-03 `DeliveryWorker`, retention and metrics
- Requirements: FR-006, FR-013, NFR-005, NFR-006.
- Files: `src/HookBastion.Web/Delivery/DeliveryWorker.cs`, `src/HookBastion.Web/Delivery/RetentionJob.cs`, `src/HookBastion.Web/Observability/Telemetry.cs`, `src/HookBastion.Web/Program.cs`, `tests/HookBastion.Web.Tests/Delivery/WorkerTests.cs`.
- Behaviour: `BackgroundService` loop: `RunOnceAsync`; if 0 processed wait `PollInterval` (`PeriodicTimer` or `Task.Delay` with `TimeProvider`); exceptions are logged and the loop continues after a 5 s pause; graceful stop on cancellation (in-flight attempts finish or their leases expire). Retention hourly (FR-013). Metrics per ARCHITECTURE §9; readiness includes "worker ticked within 30 s".
- Tests: `Worker_DeliversPublishedMessage`; `Worker_ExceptionInRunOnce_ContinuesLooping` (fake processor throws once); `Worker_Stop_CompletesWithinTimeout`; `Retention_DeletesOldCompleted_KeepsPending`; `Metrics_AttemptCounterIncrementsWithOutcomeTag` (`MeterListener`); `Ready_WorkerStalled_503`; `Throughput_1000Deliveries_TwoWorkers` (`[Trait("Category","Perf")]`, logs duration; asserts < 180 s).
- Acceptance: `A-NET`.

### [x] M3-04 Demo receiver sample
- Requirements: FR-014.
- Files: `samples/HookBastion.DemoReceiver/**`, `tests/HookBastion.Web.Tests/Samples/DemoReceiverTests.cs`.
- Behaviour: `POST /webhooks` verifies with `WebhookVerifier` (secret from env `Receiver__Secret` or from a file path `Receiver__SecretFile`, never logged), 5-minute tolerance, in-memory dedupe on `webhook-id`, logs `type` and `webhook-id` only; `Receiver__FailFirst=N` returns 503 for the first N attempts of each `webhook-id`; `POST /webhooks/reject` always returns 400 (to demo dead-letter). Bad signature → 401.
- Tests: `Receiver_ValidSignature_200`; `Receiver_BadSignature_401`; `Receiver_Duplicate_200NotReprocessed`; `Receiver_FailFirst2_ThirdSucceeds`.
- Acceptance: `A-NET`.

**M3 exit gate:** [ ] 4 tasks ticked · [ ] security QA review `docs/progress/reviews/m3-security.md` PASS (SSRF end to end, rebinding, redirects, leakage, concurrency). **STOP.**

---

# M4: Demo, documentation, interview readiness

### [x] M4-01 Dockerfile, compose and `scripts/demo.sh`
- Requirements: NFR-011, FR-014.
- Files: `Dockerfile`, `samples/HookBastion.DemoReceiver/Dockerfile`, `docker-compose.yml`, `scripts/demo.sh`, `.env.example`, `README.md` (demo section only).
- Behaviour: ARCHITECTURE §11. The demo script hands the endpoint secret to the receiver through a file in a shared tmpfs volume written by the script, never committed and never echoed.
> Note: `receiver` uses its own `tmpfs` mount (`/run/hookbastion`, mode `0700`, uid `1654`) rather than a shared tmpfs volume because a shared tmpfs volume is emptied when no container uses it and `DemoReceiverApp` requires `Receiver:SecretFile` at startup; `scripts/demo.sh` pipes the secret over stdin after registering the endpoint.
- Tests: `shellcheck scripts/demo.sh` if available (else UNVERIFIED); `A-DEMO` itself is the integration test.
- Acceptance: `A-DEMO`. DoD: app and receiver run as non-root; ports bound to `127.0.0.1`; script output (pasted in the report) shows: 400 for metadata URL, 400 for mapped loopback, success after 2 retries, one dead-letter, replay accepted.

### [x] M4-02 CI hardening
- Requirements: NFR-003, SEC-013.
- Files: `.github/workflows/ci.yml`.
- Behaviour: Core line coverage gate ≥ 85 % (inline `python3` over Cobertura XML); `docker build` job for both images (no push); a `demo` job running `A-DEMO`'s compose part on `ubuntu-latest`.
- Acceptance: `A-NET` and the coverage parse run locally.

### [x] M4-03 README
- Requirements: NFR-007, NFR-009, NFR-011.
- Files: `README.md`, `docs/screenshots/*` (terminal screenshots of the demo and a Jaeger trace; optional `docs/screenshots/demo.gif`).
- Behaviour: pitch; architecture diagram (from ARCHITECTURE §1); quickstart; demo walkthrough; publishing and verifying webhooks (curl + receiver verification snippet); SSRF design summary with the address table and the DNS-rebinding explanation; delivery semantics (at-least-once, unordered, retry schedule table); "why not Svix or Hookdeck?"; link to pinhttpx; "use with sarifdesk" recipe; limitations ("not production-hardened", key ring at rest); licence. If a GIF cannot be recorded, leave a TODO for the coordinator and report it.
- Acceptance: `A-NET`.

### [ ] M4-04 `docs/LEARNING.md` interview walkthrough
- Requirements: NFR-008.
- Files: `docs/LEARNING.md`.
- Behaviour: same format as sarifdesk's M4-04 (concept → where → why → one interview Q&A), covering at least: solution layout and central package management; nullable reference types; records and `readonly record struct`; `async`/`await`, `CancellationToken`, `Parallel.ForEachAsync`, `SemaphoreSlim` vs bounded parallelism; `BackgroundService` and hosted-service lifetime; DI lifetimes and why `DbContext` is scoped (and how the worker creates scopes with `IServiceScopeFactory`); `IHttpClientFactory`, `SocketsHttpHandler`, `ConnectCallback`, connection pooling, why `UseProxy=false`; DNS rebinding and TOCTOU; IPv4-mapped and NAT64 addresses; HMAC vs hashing vs encryption, Data Protection; constant-time comparison; the transactional outbox; `FOR UPDATE SKIP LOCKED`, leases and at-least-once delivery; idempotency keys; exponential backoff with jitter and why retries are persisted instead of Polly; EF Core migrations, raw SQL safety; problem details; rate limiting; OpenTelemetry and why HTTP client instrumentation is off; `TimeProvider`/`FakeTimeProvider`; xUnit theories, Testcontainers, in-test Kestrel receivers; Docker multi-stage and non-root. End with "Explain hookbastion in 60 seconds" and ten likely interview questions with answers.
- Acceptance: `A-NET`; every `src/` path named in LEARNING.md exists.

### [ ] M4-05 User-written feature: `GET /api/v1/endpoints/{id}/stats` (owner: **the user**, not Antigravity)
- Requirements: NFR-008.
- Files: `src/HookBastion.Web/Api/EndpointsApi.cs`, `src/HookBastion.Web/Application/DeliveryQueries.cs`, `tests/HookBastion.Web.Tests/Api/EndpointStatsTests.cs`, `docs/NOTES.md`.
- Behaviour: API_CONTRACTS `EndpointStats`; one `GroupBy` query; tests `Stats_CountsPerStatus`, `Stats_UnknownEndpoint_404`. Written by the user by hand; Claude may explain, not write.
- Acceptance: `A-NET`.

### [ ] M4-06 Final QA gate
- Files: `docs/progress/reviews/final-qa.md` (by Claude's `qa-reviewer`), `docs/progress/TASKS.md`.
- Behaviour: Antigravity updates TASKS.md Handoff and stops; the reviewer runs `A-DEMO`, checks every requirement ID against the coverage table, and re-tests SEC-001..013.
- Acceptance: `A-DEMO`; verdict PASS.

**M4 exit gate:** [ ] 6 tasks ticked · [ ] final QA PASS · [ ] user can explain the SSRF guard and the lease loop using LEARNING.md. **STOP.**

---

## Requirement coverage

| Requirement | Tasks |
|---|---|
| FR-001..003 | M2-01, M2-03 |
| FR-004, FR-005 | M2-01, M2-04 |
| FR-006 | M3-02, M3-03 |
| FR-007 | M1-03, M3-01 |
| FR-008 | M1-04, M3-02 |
| FR-009 | M2-01, M3-01, M3-02 |
| FR-010, FR-011 | M2-05, M3-02 |
| FR-012 | M2-02 |
| FR-013 | M3-03 |
| FR-014 | M3-04, M4-01 |
| FR-015 | M2-05 |
| NFR-001, NFR-002 | M0-01, M0-03 |
| NFR-003 | M0-03, M1 gate, M4-02 |
| NFR-004, NFR-005 | M3-02, M3-03 |
| NFR-006 | M0-02, M3-03 |
| NFR-007 | M0-03, M4-03 |
| NFR-008 | M4-04, M4-05 |
| NFR-009 | M2-04, M4-03 |
| NFR-010 | M0-02, M2-* |
| NFR-011 | M4-01 |
| SEC-001..005 | M1-01, M1-02, M2-03, M3-01 |
| SEC-006 | M1-03, M2-01, M2-03 |
| SEC-007 | M0-02, M3-01 |
| SEC-008, SEC-009 | M1-05, M2-02 |
| SEC-010 | M2-03, M2-04 |
| SEC-011 | M3-01 |
| SEC-012, SEC-013 | M0-03, M4-02 |
