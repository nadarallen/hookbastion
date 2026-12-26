# M1 Security Review (`HookBastion.Core`)

Verdict: PASS

## Findings

No blocker, major, or minor security findings in `src/HookBastion.Core`. All SEC-001, SEC-003, SEC-005, SEC-006, and SEC-008 requirements in scope for M1 are enforced.

## Attacks Tried

| Attack | Input | Handling Line | Result |
|---|---|---|---|
| IPv4 table boundaries (first/last) | `0.0.0.0`..`255.255.255.255` | `BlockedRanges.cs:25-43`, `IpPolicy.cs:145-161` | Blocked with table reason |
| IPv6 table boundaries (first/last) | `::`..`ff00::/8`, non-`2000::/3` | `BlockedRanges.cs:45-59`, `IpPolicy.cs:76-87` | Blocked with table reason / `ipv6-non-global` |
| IPv4-mapped loopback/metadata | `::ffff:127.0.0.1`, `::ffff:169.254.169.254` | `IpPolicy.cs:54-57` | Mapped to IPv4 → `ipv4-loopback` / `metadata` |
| IPv4-compatible loopback/metadata | `::127.0.0.1`, `::169.254.169.254` | `IpPolicy.cs:60-63` | Blocked (`ipv6-ipv4-compatible`, `allowOverride: false`) |
| NAT64 loopback/metadata | `64:ff9b::127.0.0.1`, `64:ff9b::169.254.169.254` | `IpPolicy.cs:65-70` | Embedded IPv4 checked → `ipv4-loopback` / `metadata` |
| 6to4 & Teredo | `2002:7f00:0001::`, `2001:0000::1` | `BlockedRanges.cs:52,54` | Blocked (`ipv6-6to4`, `ipv6-teredo`) |
| `AllowedCidrs` to metadata | `169.254.169.254/32`, `fd00:ec2::254/128` | `IpPolicy.cs:72-75,134-137` | Blocked (`metadata`) before override check |
| Decimal/hex/octal/short hosts | `2130706433`, `0x7f000001`, `0177.0.0.1`, `127.1` | `UrlPolicy.cs:347-385` | Blocked (`ambiguous-numeric-host`) |
| Full-width / ideographic dots | `１２７.０.０.１`, `127。0。0。1` | `UrlPolicy.cs:286-299` | Normalized via `Idn.GetAscii` → `ipv4-loopback` |
| `\`, `@`, `#`, `%`, control/whitespace | `https://a\@b/`, `https://a#b`, `https://a%2e/` | `UrlPolicy.cs:81-118,150-159` | Rejected (`invalid-url`) |
| Trailing dots & disallowed ports | `https://localhost./`, `https://example.com:22/` | `UrlPolicy.cs:274-277,219-247` | Blocked (`localhost-blocked`, `port-not-allowed`) |
| Signature list & bad base64 | `v1,bad v1,<valid>` | `WebhookVerifier.cs:72-91` | Skips invalid base64, accepts valid token |
| Timestamp overflow | `99999999999999999999` / `long.MaxValue` | `WebhookVerifier.cs:45-60` | Rejected (`bad-timestamp` / `timestamp-out-of-range`) |
| Timing side-channel | Signature & API key hash comparison | `WebhookVerifier.cs:86`, `ApiKeyFormat.cs:105` | `CryptographicOperations.FixedTimeEquals` |
| Second spelling of API key | Non-zero trailing bits in 43rd base64url char | `ApiKeyFormat.cs:82-85,111-127` | Rejected (`TryParse` returns `false`) |
| Secret/URL in exceptions | `SsrfBlockedException`, `EndpointSecret.Decode` | `SsrfBlockedException.cs:13`, `EndpointSecret.cs:40-54` | Only reason/generic message; no secret or URL |
| Backoff overflow | `attempt = int.MaxValue` | `Backoff.cs:40-47` | Clamped to `Cap` in `double` before `TimeSpan` |
| Wrapped `SsrfBlockedException` | `new HttpRequestException(..., new SsrfBlockedException(...))` | `AttemptClassifier.cs:50-64` | Walks `InnerException` → `(SsrfBlocked, false)` |

## Missing Tests

None identified in M1 scope; `dotnet test tests/HookBastion.Core.Tests --no-restore -m:1` passed all 236 tests.

## Unverified

- Delivery-time layers (SEC-002 `PinnedConnectionFactory`, `IDnsResolver`, SEC-004 redirect loop, SEC-005 startup warning for `AllowedCidrs`, SEC-006 Data Protection, SEC-007 log/telemetry capture) are outside M1 (`HookBastion.Core`) and will be implemented in later milestones.
