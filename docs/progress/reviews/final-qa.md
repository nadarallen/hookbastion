# Final QA (M4-06): hookbastion

First look was at cbad96c; the second look below is at the uncommitted fixes on top of it.

Verdict: PASS

No blocker. No way past the address check was found. Nothing is left to fix (second look).

## Findings (first look, at cbad96c)

### Major
1. **The "no proxy" test cannot fail** (`tests/HookBastion.Web.Tests/Delivery/DeliveryClientTests.cs:433-465`; protects `DeliveryServiceCollectionExtensions.cs:22`).
   It sets `HTTPS_PROXY` but sends to an `http://` URL, which never uses that variable. Reproduced outside the repo: a handler with
   `UseProxy = true` and `HTTPS_PROXY` set still connected straight to the target. So `UseProxy = false` can be removed with this test green,
   and then an operator's proxy variables would route deliveries around the pinned address (SEC-002, AGENTS.md hard rule).
   Fix (failing test if the setting is removed): build the named handler through `IHttpMessageHandlerFactory`, unwrap `DelegatingHandler.InnerHandler`
   to the `SocketsHttpHandler`, assert `UseProxy == false` (and `AllowAutoRedirect == false`). Setting `HTTP_PROXY` in-process is not reliable
   because the default proxy is cached.

### Minor
2. **Ping races with delete and leaves a delivery Pending for ever** (`src/HookBastion.Web/Application/PublishService.cs:135-185`).
   `AnyAsync` then insert, no transaction or row lock. A DELETE committing between them (its cancel step cannot see the uncommitted row) leaves a
   Pending delivery on a deleted endpoint: never claimed, never cancelled, never purged, and it inflates `oldest_pending_age`.
   Fix: transaction plus `SELECT ... FOR SHARE` on the endpoint, as `PublishAsync` does at `:57`.
   Test `Ping_EndpointDeletedConcurrently_404AndNoPendingDelivery`: hold the row `FOR UPDATE`, set `deleted_at`, call ping, commit, expect 404 and no Pending row
   (same shape as `Replay_LockedEndpointDeletedConcurrently_409AndStillDeadLettered`).
3. **Redirect hops skip the ambiguous-numeric-host rule** (`src/HookBastion.Web/Delivery/DeliveryClient.cs:171-172`).
   `AbsoluteUri` rewrites the host before `UrlPolicy.Check`: `Location: https://0x5db8d822/x` becomes `https://93.184.216.34/x` (reproduced) and is followed,
   while registration rejects it (SEC-001, SEC-004). Private targets stay blocked by the address check, so this is not an SSRF bypass.
   Fix: pass `location.OriginalString` to the check when it is absolute. Test `Send_307ToNumericHost_SsrfBlocked`.
4. **Latency test does not test the target** (`tests/HookBastion.Web.Tests/Delivery/WorkerTests.cs:73-105`): named `Under2s`, asserts under 5 s; NFR-004 says under 2 s.
   A 3 s regression passes. Fix: assert `< 2 s`.
5. **Two spans in ARCHITECTURE §9 are missing**: `message.publish` and `delivery.claim`. Only `webhook.deliver` exists (`DeliveryProcessor.cs:253`), NFR-006.
   Fix: start both activities. Test: an `ActivityListener` sees both names after publish plus `RunOnceAsync`.
6. **Stated limits with no test**: 21 event types, 101 character event type (SEC-010; `EndpointService.cs:417`, `MessagesApi.cs`), 16 KiB response headers and
   5 s connect timeout (SEC-011; `DeliveryServiceCollectionExtensions.cs:25-26`), admin default 120/min (SEC-009; `RateLimiting.cs:36`),
   `keys revoke` and `migrate` commands (FR-012), purge of DeadLettered deliveries (FR-013; `WorkerTests.cs:155` seeds none).
7. **Lease can be overrun** (`DeliveryProcessor.cs:133`): the check only asks whether the lease has expired, not whether an attempt still fits.
   With e.g. `BatchSize` above about 5 x `MaxConcurrency` and slow receivers, a send starts just before expiry and a second worker sends it again (FR-006).
   Defaults are safe; `DeliveryOptions.Validate` accepts the unsafe values. Fix: skip when `now + AttemptTimeout >= LockedUntil`.
   Test: fake clock at `LockedUntil - 1 s` for a queued item, expect no request.
8. **One client address can lock out all others behind a proxy** (`src/HookBastion.Web/Auth/AuthFailureLimiter.cs`): 20 failed requests (401 or 403) block every
   request from that address, valid keys included. Behind a reverse proxy or NAT all callers share one address. Not in the README.
   Fix: document it under Limitations, or apply the block only to requests whose key does not validate.
9. **README is not enough for a newcomer** (`README.md`): no feature list (endpoint management, idempotency, replay, ping, scopes, rate limits, retention, health,
   OpenAPI); no example of creating an `admin` key and registering an endpoint and receiving its secret; no configuration table; `dotnet test` does not say
   Docker is required; `dotnet run` path omits database, migration and variables; `scripts/demo.sh` needs `curl` and `jq`, not listed.
10. `docs/LEARNING.md:288-289` names `UrlPolicy.Validate`; the method is `Check` (also in `m4-part1.md`).

### Nit
11. Defaults differ from ARCHITECTURE §10: `MaxConcurrency` 16 vs 8, `PollInterval` 500 ms vs 1 s (`DeliveryOptions.cs`).

## Second look

Working tree on top of cbad96c. "Test fails without fix" is judged by reading the test against the old code; nothing was mutated.

| Finding | Fix real | Test would fail without it |
|---|---|---|
| 1 no-proxy test | yes, `DeliveryClientTests.cs` DeliveryHandler_KeepsItsSafetySettings reads the built handler | yes |
| 2 ping vs delete | yes, transaction and `FOR SHARE`; delete takes the endpoint first, so no deadlock | yes: old code does not wait on an uncommitted `deleted_at` update |
| 3 redirect numeric host | yes, `DeliveryClient.ResolveRedirect` | yes, Send_307ToDisguisedHost (the `0x7f000001` and `2130706433` cases) |
| 4 latency 2 s | yes (poll set to 50 ms in that test; the 1 s default also fits) | yes, above 2 s |
| 5 spans | yes; empty claims lose the Recorded flag, so they are not exported | yes, Spans_PublishAndClaim_EmptyPollsNotRecorded |
| 6 untested limits | yes: event types, headers, connect timeout (as a setting), revoke, migrate, DeadLettered purge | yes, except the admin default, see S2 |
| 7 lease overrun | yes, processor check plus `DeliveryOptions.Validate` (defaults and boundary 40/41 correct) | yes, both tests |
| 8 shared address | documented under Limitations; behaviour kept as designed, accepted | not applicable |
| 9 README | yes; features, registering, variables, local run and limits agree with the code | not applicable |
| 10 `UrlPolicy.Check` | yes | not applicable |
| 11 defaults | yes, 8 and 1 s, also in `.env.example` | not applicable |

`ResolveRedirect` was copied into a scratch program and run with 19064 `Location` values (whitespace, scheme, slash and backslash
prefixes; numeric, full-width, percent-encoded, loopback, metadata, userinfo and bad-port hosts) through the real `UrlPolicy`:
none was followed to another host. An absolute or backslash `Location` with a space or `\` is now refused instead of escaped; that is stricter and acceptable.
Tightened `Validate` refuses some configurations that started before; intended.

### Closed after the second look
- S1 (`docs/LEARNING.md` walk-through 2): fixed. Claim conditions match the query in `DeliveryProcessor.ClaimBatchAsync`; soft delete and
  `Cancelled` deliveries match `EndpointService.DeleteAsync` and the `InFlight` plus token condition of the outcome write.
- S2 (admin default limit): fixed, `EndpointsTests.List_DefaultLimit_Is120PerMinute` asserts exactly 120 (reported passing by the coordinator).

Nothing left to fix. Open owner work (M4-05) and CI on GitHub do not affect the verdict.

## Pictures
`docs/screenshots/demo.png` and `trace.png`: no secret, key, URL path or personal data (only service name `receiver`, port, random instance and trace IDs).

## Security probes with no finding
- IPv4-mapped, compatible, NAT64, 6to4, Teredo, scoped and SIIT forms (`IpPolicy.cs`); metadata stays blocked under overrides.
- DNS change between registration and send, and per connection (`ConnectionClose`, `PinnedConnectionFactory.cs:22`); any blocked answer blocks; port checked on every hop.
- Scopes on each route; publish idempotency under parallel requests; publish and replay against delete (row locks); stale worker writes (lock token);
  disable or delete during a send (claim filter, status and token condition); replay of a running delivery gives 409.
- A worker dying mid-send: lease expiry reclaims it and the claim already counted the attempt. No secret or URL path found in logs, spans or metrics.
- Note: the stored response snippet can contain whatever a receiver echoes back, including its own path (inherent in FR-009).

## Requirements
States: met, partly (no test would fail, or incomplete), open. Test names are in `tests/`. Web paths are under `src/HookBastion.Web/`.

| ID | State | Implemented | Proof |
|---|---|---|---|
| FR-001 | met | Application/EndpointService.cs:62 | EndpointsTests: Create_Valid_201WithSecretOnce, Patch_ParallelDifferentFields_BothSurvive, Delete_CancelsPendingDeliveries |
| FR-002 | met | Application/EndpointService.cs:95 | Create_Valid_201WithSecretOnce, Responses_NeverContainSecretAfterCreate |
| FR-003 | met | Application/PublishService.cs:57 | Publish_WildcardAndExactSubscribers_BothGetIt |
| FR-004 | met | Application/PublishService.cs:27 | Publish_TwoSubscribers_202TwoDeliveries |
| FR-005 | met | Application/PublishService.cs:41 | Publish_SameKeySameBody_200SameResult, Publish_SameKeyDifferentBody_422, Publish_SameKeyConcurrent_OneMessage |
| FR-006 | met | Delivery/DeliveryProcessor.cs (claim SQL, lease check) | TwoProcessorsConcurrently_EachDeliveryAttemptedOnce, RunOnce_StaleLockToken_WriteIgnored, RunOnce_AttemptNoLongerFitsIntoLease_NotSent |
| FR-007 | met | Delivery/DeliveryClient.cs:76 | Send_Success_SignatureVerifiesAtReceiver |
| FR-008 | met | Delivery/DeliveryProcessor.cs:375 | RunOnce_500_SchedulesRetryWithBackoff, RunOnce_429RetryAfter_Honoured, RunOnce_MaxAttemptsReached_DeadLetters |
| FR-009 | met | Delivery/DeliveryProcessor.cs:274 | RunOnce_Success_MarksSucceededWithOneAttempt |
| FR-010 | met | Application/DeliveryQueries.cs:181 | Replay_DeadLettered_202ResetsAttemptsKeepsHistory, Replay_ThenRunOnce_Delivers |
| FR-011 | met | Application/PublishService.cs (PingAsync) | Ping_CreatesDeliveryOnlyForThatEndpoint, Ping_EndpointDeletedConcurrently_404AndNoPendingDelivery |
| FR-012 | met | Cli/AdminCommands.cs:81 | KeysCreate_PrintsOnce_StoresHashOnly, KeysList_NoSecrets, KeysRevoke_MarksTheKeyOnce_UnknownKeyFails, Migrate_EmptyDatabase_CreatesTablesAndRunsTwice |
| FR-013 | met | Delivery/RetentionJob.cs:44 | Retention_DeletesOldCompleted_KeepsPending (now with DeadLettered) |
| FR-014 | met | samples/HookBastion.DemoReceiver/DemoReceiverApp.cs | DemoReceiverTests: Receiver_BadSignature_401, Receiver_OldTimestamp_401, Receiver_Duplicate_200NotReprocessed, Receiver_FailFirst2_ThirdSucceeds |
| FR-015 | met | Program.cs:166 | OpenApi_ListsAllV1Routes |
| NFR-001 | partly | global.json, Directory.Build.props | build only; no test of the pin |
| NFR-002 | met | .github/workflows/ci.yml (format, -warnaserror) | CI steps (not run on GitHub) |
| NFR-003 | partly | ci.yml coverage step | line gate only; nothing reports the 95 % branch figure |
| NFR-004 | met | Delivery/DeliveryWorker.cs:88 | PublishToReceipt_Under2s |
| NFR-005 | partly | Delivery/DeliveryWorker.cs:88 | Throughput_1000Deliveries_TwoWorkers asserts 180 s (indicative, not gated) |
| NFR-006 | partly | Observability/Telemetry.cs:73 | Metrics_*, Span_HasContractTagsOnly, Spans_PublishAndClaim_EmptyPollsNotRecorded, Ready_*; no OTLP-switch or age-gauge test |
| NFR-007 | partly | ci.yml, docker-compose.yml | by inspection; no test |
| NFR-008 | partly | docs/LEARNING.md | no test; M4-05 open |
| NFR-009 | partly | README.md, docs/API_CONTRACTS.md | documented; no test |
| NFR-010 | met | Api/Problems.cs:11 | RouteError_MatchesContract, Problem_HasTypeUriAndTraceId |
| NFR-011 | partly | scripts/demo.sh, docker-compose.yml | CI demo job; replay checked for 202 only, 2 minutes not asserted |
| SEC-001 | met | src/HookBastion.Core/Ssrf/UrlPolicy.cs:65 | UrlPolicyTests, Send_307ToDisguisedHost_SsrfBlocked |
| SEC-002 | met | Delivery/PinnedConnectionFactory.cs:22 | Send_DnsRebinding_SecondResolutionPrivate_Blocked, Send_MixedAnswer_Blocked, DeliveryHandler_KeepsItsSafetySettings |
| SEC-003 | met | src/HookBastion.Core/Ssrf/BlockedRanges.cs | IpPolicyTests: Evaluate_Blocked_ReturnsReason |
| SEC-004 | met | Delivery/DeliveryClient.cs (307/308 loop, ResolveRedirect) | Send_307ToMetadata_SsrfBlocked, Send_302_RedirectRejected, Send_FourRedirects_RedirectRejected, Send_307ToDisguisedHost_SsrfBlocked, Send_307RelativeLocation_Followed |
| SEC-005 | met | src/HookBastion.Core/Ssrf/IpPolicy.cs, Program.cs:121 | Evaluate_AllowedCidrs_NeverReallowsMetadata, Startup_AllowedCidrsWarning_LoggedOnlyWhenConfigured |
| SEC-006 | met | Application/SecretProtector.cs:11 | SecretProtector_StoredValueIsNotPlaintext, Generate_Is32BytesAndPrefixed, Worker_DeliversPublishedMessage |
| SEC-007 | met | Delivery/DeliveryServiceCollectionExtensions.cs | Logs_NeverContainPathQueryOrSecret, Span_HasContractTagsOnly, Telemetry_DoesNotListenToSystemNetHttp |
| SEC-008 | met | Application/KeyService.cs:79 | ApiKeyFormatTests, RevokedKey_401SameBody, KeysCreate_PrintsOnce_StoresHashOnly |
| SEC-009 | met | Api/RateLimiting.cs:36 | Publish_601stInWindow_429WithRetryAfter, List_RateLimitExceeded_429WithRetryAfter, List_DefaultLimit_Is120PerMinute |
| SEC-010 | met | Api/MessagesApi.cs:18, Application/EndpointService.cs | Publish_257KiB_413, Publish_Depth65_400, Create_101stEndpoint_409, Create_EventTypeLimits, Publish_EventTypeLength_Limit100 |
| SEC-011 | met | Delivery/DeliveryServiceCollectionExtensions.cs:26 | Send_HugeBody_SnippetCapped1KiB, Send_SlowReceiver_TimeoutAfter10s, Send_ResponseHeadersOver16KiB_FailsWithoutReadingThem, DeliveryHandler_KeepsItsSafetySettings |
| SEC-012 | partly | .gitignore, .env.example | review and pattern search of the tree; no secret scanner |
| SEC-013 | met | ci.yml vulnerable package step, Directory.Packages.props | CI step (not run on GitHub) |

## Not verified
- Reported by the coordinator at the fixed tree, not rerun here: `build -warnaserror`, format, 243 + 243 tests, the README local-run steps.
- The demo script after these fixes; CI on GitHub; git history for secrets; package vulnerability status.
- Run here: the redirect scratch program (second look) and, in the first look, the `Ssrf` unit tests (158 passed).
- Remaining "partly" rows have no test by nature or are owner work (M4-05); they are not findings.
