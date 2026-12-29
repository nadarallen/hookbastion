First look (before commit cbad96c): passed with one minor finding.

## Findings

### Minor
- `docs/LEARNING.md:251`: States `DeliveryClient` follows `301`/`302`/`303`/`307`/`308` redirects. In `src/HookBastion.Web/Delivery/DeliveryClient.cs:132`, only `307` and `308` are followed (`if (status is 307 or 308)`).
  - Scenario: A reader consulting `docs/LEARNING.md` expects `301`/`302`/`303` redirects to be followed.
  - Fix: Update `docs/LEARNING.md:251` to say `307`/`308` (matching `README.md:163`).

## Checks & Verification

Verified by inspection:
- `Dockerfile` and `samples/HookBastion.DemoReceiver/Dockerfile`: multi-stage builds, non-root `USER $APP_UID`, no secrets in image layers.
- `docker-compose.yml` and `.env.example`: `127.0.0.1` port bindings only, `Ssrf__AllowHttp` and `Ssrf__AllowedCidrs__0` marked `# DEMO ONLY`, receiver secret passed via `tmpfs` (`/run/hookbastion`, `mode=0700`), `.env.example` has names only.
- `scripts/demo.sh`: all `ok - ...` lines gated on HTTP status and JSON assertions, keys revoked and temp dir removed in `trap cleanup EXIT`, idempotent endpoint cleanup across runs.
- `.github/workflows/ci.yml`: format check, `-warnaserror`, `HookBastion.Core` coverage >= 85% check, `dotnet list package --vulnerable --include-transitive`, Docker builds, and `scripts/demo.sh` run.
- `README.md`: quickstart commands, receiver verification snippet, SSRF ranges, retry backoff table, and M4-05 not leaked.
- `docs/LEARNING.md`: 20+ statements spot-checked against `src/HookBastion.Core`, `src/HookBastion.Data`, `src/HookBastion.Web`, and `tests/`; M4-05 scope described without giving away the solution.

UNVERIFIED (sandbox has no network, no Docker, read-only `.git` and `~/.nuget`):
- `git diff 32bf81b..HEAD` (gitfile points outside sandbox)
- `dotnet build -warnaserror`, `dotnet test`, `dotnet format --verify-no-changes`
- `docker compose up -d --build --wait && bash scripts/demo.sh`

## Second look

Verdict: PASS

Checked: commit cbad96c, then the uncommitted fixes on top of it.

### Closed
- Redirect codes in the learning guide (`docs/LEARNING.md`, walk-through 1): fixed in cbad96c.
- README diagram and receiver example (records an ID only after the work succeeds, duplicate gives 204): fixed in cbad96c.
- `UrlPolicy.Validate` renamed to `UrlPolicy.Check` in the guide: fixed.
- README example: timestamp must be ASCII digits; the comment now asks for a unique constraint: fixed.

- Walk-through 2 of the guide (soft delete with `Cancelled` deliveries; claim conditions per state): fixed and checked against the code.

Nothing left to fix.

### Checked
- README example was run at cbad96c (failed work retried, duplicate 204 with one run, stale or changed request 401).
- Samples, `scripts/demo.sh` and CI are unchanged. The demo was not run here; CI has not run on GitHub.
