# hookbastion

> **Where the code is:** this page describes the newest version, on the [`t3/hookbastion-m1`](https://github.com/nadarallen/hookbastion/tree/t3/hookbastion-m1) branch. The `main` branch still has an earlier version, so check out that branch to run what you see here.

SSRF-safe, signed, retrying webhook delivery service on ASP.NET Core 10 and PostgreSQL.

It accepts events over HTTP, stores them in a PostgreSQL transactional outbox, and delivers them to subscriber endpoints with Standard Webhooks v1 signatures, exponential backoff, and connect-time IP pinning.

## Screenshots

The demo script: blocked internal addresses, a delivery that succeeds on the third try, and one that is given up and then replayed.

![Terminal output of scripts/demo.sh showing SSRF blocks, retry recovery, dead-lettering, and replay](docs/screenshots/demo.png)

One delivery as a trace in Jaeger:

![Jaeger trace timeline showing a single webhook.deliver span with target host and port, attempt, outcome, and status code attributes](docs/screenshots/trace.png)

## Features

- **Endpoints**: register, list, change, disable and delete up to 100 subscriber URLs, each with its own signing secret (shown once) and event types (`*` for all).
- **Publishing**: one call stores the event and one delivery per subscriber in a single transaction. An `Idempotency-Key` makes retries safe.
- **Delivery**: Standard Webhooks signatures, retries with exponential backoff and jitter, `Retry-After`, leases for several workers, dead-lettering and replay.
- **SSRF protection**: URL rules, blocked address ranges, pinning at connect time and checked redirects. See [SSRF design](#ssrf-design).
- **Test events**: `POST /api/v1/endpoints/{id}/test` sends a `hookbastion.ping` to one endpoint.
- **Delivery history**: every attempt with status, duration, resolved address and a sanitised response snippet.
- **Access**: API keys stored as hashes, scopes `publish` and `admin`, rate limits per key.
- **Operations**: `/health/live`, `/health/ready`, OpenAPI at `/openapi/v1.json`, optional OpenTelemetry traces and metrics, clean-up of finished deliveries after 7 days.

There is no web UI: management is by HTTP API and command line.

## How it works

A webhook is an HTTP call that tells another system "this just happened". Sending one is easy. Sending it reliably, provably from you, and without letting a customer's URL reach your internal network is harder. hookbastion does that part.

```mermaid
sequenceDiagram
    participant App as Your application
    participant API as hookbastion API
    participant DB as PostgreSQL
    participant W as Delivery worker
    participant R as Subscriber
    App->>API: POST /api/v1/messages
    API->>DB: save the event and one delivery per subscriber
    API-->>App: 202 Accepted
    W->>DB: take the deliveries that are due
    W->>W: sign, check the URL and the address
    W->>R: POST the event
    alt accepted (2xx)
        W->>DB: mark as succeeded
    else timeout, network error, 408, 429 or 5xx
        W->>DB: try again later
    else other error status, blocked address or out of tries
        W->>DB: dead-letter (can be replayed)
    end
```

1. **Register.** An admin adds a subscriber's URL. Addresses that resolve into your network are refused at once. The signing secret is shown one time.
2. **Publish.** Your application posts an event. The event and its deliveries are saved in one transaction, so nothing is lost if the process stops right after.
3. **Claim.** A background worker takes the deliveries that are due. Each is locked for 60 seconds, so several workers can run together. If one crashes, another takes over.
4. **Guard.** The worker resolves the host name, checks every address it gets, and connects to exactly the address it checked. A DNS answer that changes in between can't redirect it. Every redirect is checked again.
5. **Sign and send.** The body is signed with HMAC-SHA256 as described by Standard Webhooks, so the subscriber can prove that it came from you.
6. **Finish or retry.** Failures that may pass are tried again after 5 to 10 seconds, and the wait about doubles each time, up to 8 attempts in all. If the subscriber sends `Retry-After`, that is respected for up to an hour. After the last attempt the delivery is kept as a dead letter for 7 days, and an admin can replay it.

| Part | What it does | Code |
|---|---|---|
| Core | URL and address rules, signing, retry times, key format | `src/HookBastion.Core` |
| Data | EF Core model and migrations | `src/HookBastion.Data` |
| Web | API, delivery worker, pinned connections, admin commands | `src/HookBastion.Web` |

### Architecture

One ASP.NET Core process hosts the API and the delivery worker. PostgreSQL is both the store and the queue.

```text
 producer ──POST /api/v1/messages──▶ ┌─────────────────── HookBastion.Web ─────────────────────┐
 (curl, sarifdesk)   Bearer hb_…     │ API ─▶ PublishService ──one tx──▶ messages + deliveries │──▶ PostgreSQL 17
 admin ──/api/v1/endpoints…────────▶ │                                                         │      ▲
                                     │ DeliveryWorker (BackgroundService)                      │      │ claim (SKIP LOCKED), lease
                                     │   └▶ DeliveryProcessor ─▶ DeliveryClient ───────────────┼──────┘ record attempt, reschedule
                                     │          sign (Standard Webhooks)                       │
                                     │          SsrfGuard: URL policy + pinned                 │
                                     │          ConnectCallback + redirect loop                │──HTTPS──▶ subscriber endpoint
                                     └──────────────────── OTel (OTLP, optional) ──────────────┘
```

## Quickstart

Requirements: Docker with Docker Compose; `bash`, `curl` and `jq` for the demo script. For work on the code: .NET SDK 10.0.405+.

1. Clone the repository and create `.env`:

   ```sh
   git clone https://github.com/nadarallen/hookbastion.git
   cd hookbastion
   cp .env.example .env
   ```

2. Set `POSTGRES_PASSWORD` in `.env` (for example with `openssl rand -hex 24`).

3. Start the stack and run the end-to-end demo:

   ```sh
   docker compose up -d --build --wait
   bash scripts/demo.sh
   ```

4. Stop and delete all containers, volumes, and local config when finished:

   ```sh
   docker compose down -v
   rm -f .env
   ```

### Local .NET commands

```sh
dotnet restore && dotnet tool restore
dotnet build -warnaserror
dotnet test                                     # needs Docker: the tests start PostgreSQL 17 in a container
dotnet test tests/HookBastion.Core.Tests        # unit tests only, no Docker
```

To run the service without Compose, give it a PostgreSQL 17 database and a folder for its keys:

```sh
export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
docker run -d --name hookbastion-dev-db -p 127.0.0.1:5433:5432 \
  -e POSTGRES_USER=hookbastion -e POSTGRES_DB=hookbastion -e POSTGRES_PASSWORD postgres:17-alpine
export ConnectionStrings__HookBastion="Host=127.0.0.1;Port=5433;Database=hookbastion;Username=hookbastion;Password=$POSTGRES_PASSWORD"
export DataProtection__KeysPath="$HOME/.local/share/hookbastion/keys"
dotnet run --project src/HookBastion.Web -- migrate
dotnet run --project src/HookBastion.Web -- keys create --name dev --scope publish,admin
dotnet run --project src/HookBastion.Web -- --urls http://127.0.0.1:8081
```

Remove the database afterwards with `docker rm -f hookbastion-dev-db`.

### Tests

`dotnet test` runs unit tests (address ranges, URL rules, signatures, backoff) and integration tests against a real PostgreSQL and real local HTTP receivers. No test uses the internet. The full gate is:

```sh
dotnet build -warnaserror && dotnet test && dotnet format --verify-no-changes
```

### Admin CLI

The `HookBastion.Web` binary also runs database migrations and API key management:

```sh
docker compose run --rm -T app migrate
docker compose run --rm -T app keys create --name my-producer --scope publish
docker compose run --rm -T app keys list
docker compose run --rm -T app keys revoke <keyId>
```

Available scopes are `publish` and `admin` (comma-separated for both).

## Demo walkthrough

`scripts/demo.sh` exercises the full delivery pipeline against a local receiver container:

1. Creates temporary `admin` and `publish` API keys (and revokes them on exit).
2. Verifies SSRF rejection: `169.254.169.254` and `[::ffff:127.0.0.1]` both return `400 ssrf-blocked`.
3. Registers the demo receiver, passes its signing secret via tmpfs, and publishes a `demo.ping` event.
4. Waits for the receiver to fail twice with `503` and succeed on the third attempt.
5. Publishes to a rejecting endpoint (`400`), confirms the delivery is dead-lettered, and replays it (`202`).

The [first picture](#screenshots) shows the output.

To inspect traces in Jaeger, start the optional `observability` profile with `OTEL_EXPORTER_OTLP_ENDPOINT=http://jaeger:4317` in `.env`:

```sh
docker compose --profile observability up -d --build --wait
```

Jaeger UI is available at `http://127.0.0.1:16686`. The [second picture](#screenshots) shows a single `webhook.deliver` span with only safe attributes (`server.address`, `server.port`, `hookbastion.attempt`, `hookbastion.outcome`, and `http.response.status_code`); URL paths, request bodies, and secrets are omitted on purpose (SEC-007).

## Registering an endpoint

Create a key with both scopes. It is printed once:

```sh
HOOKBASTION_KEY="$(docker compose run --rm -T app keys create --name my-producer --scope publish,admin)"
```

Register the subscriber (use a URL you own):

```sh
curl -fsS -X POST http://127.0.0.1:8081/api/v1/endpoints \
  -H "Authorization: Bearer $HOOKBASTION_KEY" \
  -H "Content-Type: application/json" \
  -d '{"url":"https://hooks.example.com/orders","eventTypes":["order.created"]}'
```

The answer holds the endpoint's `id` and its `secret` (`whsec_…`). The secret is shown only here: store it at the receiver. Then send a test event with `POST /api/v1/endpoints/<id>/test` and look at the result under `GET /api/v1/deliveries?endpointId=<id>`. All routes are in [docs/API_CONTRACTS.md](docs/API_CONTRACTS.md).

## Publishing and verifying webhooks

Publish an event using a `publish`-scoped API key:

```sh
curl -fsS -X POST http://127.0.0.1:8081/api/v1/messages \
  -H "Authorization: Bearer $HOOKBASTION_KEY" \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: evt-001" \
  -d '{"eventType":"order.created","payload":{"orderId":"123"}}'
```

Every delivery attempt is signed per Standard Webhooks v1 using `webhook-id`, `webhook-timestamp`, and `webhook-signature` (`v1,<base64>`). Receivers should verify the signature against the **raw request body bytes**, enforce a 5-minute timestamp tolerance, use constant-time comparison, and deduplicate on `webhook-id`:

```python
import base64
import hashlib
import hmac
import time

TOLERANCE_SECONDS = 300


def verify_webhook(secret: str, headers: dict[str, str], raw_body: bytes) -> bool:
    if not secret.startswith("whsec_"):
        return False
    key = base64.b64decode(secret[len("whsec_"):])

    norm = {k.lower(): v for k, v in headers.items()}
    msg_id = norm.get("webhook-id", "")
    ts_str = norm.get("webhook-timestamp", "")
    sig_header = norm.get("webhook-signature", "")
    if not msg_id or not ts_str or not sig_header or "." in msg_id or not (ts_str.isascii() and ts_str.isdigit()):
        return False

    timestamp = int(ts_str)
    if abs(int(time.time()) - timestamp) > TOLERANCE_SECONDS:
        return False

    signed_content = f"{msg_id}.{timestamp}.".encode("utf-8") + raw_body
    expected = hmac.new(key, signed_content, hashlib.sha256).digest()

    for token in sig_header.split():
        if not token.startswith("v1,"):
            continue
        try:
            candidate = base64.b64decode(token[3:], validate=True)
        except Exception:
            continue
        if len(candidate) == len(expected) and hmac.compare_digest(expected, candidate):
            return True

    return False


seen_ids: set[str] = set()


def handle_webhook(secret: str, headers: dict[str, str], raw_body: bytes) -> int:
    if not verify_webhook(secret, headers, raw_body):
        return 401

    msg_id = {k.lower(): v for k, v in headers.items()}["webhook-id"]
    if msg_id in seen_ids:
        return 204

    process_event(raw_body)
    # In a real service, insert msg_id under a unique constraint in the same transaction as the work,
    # so that two copies arriving together cannot both run it.
    seen_ids.add(msg_id)
    return 204
```

## SSRF design

HookBastion treats all subscriber URLs as untrusted and enforces three layers:

1. **Registration**: `UrlPolicy` and `IpPolicy` reject non-`https` URLs (unless `Ssrf:AllowHttp` is enabled for tests/demo), userinfo, fragments, disallowed ports, `localhost`, ambiguous numeric hosts, and IP literals in blocked ranges.
2. **Connect-time IP pinning**: `PinnedConnectionFactory` (`SocketsHttpHandler.ConnectCallback`) resolves the hostname via `IDnsResolver`, blocks if the result is empty or **any** returned address is in a blocked range, and opens the `Socket` directly to the first vetted IP. `HttpClient` still sends the original hostname for `Host` and TLS SNI/certificate validation. Because the IP is checked inside the callback that opens the socket, there is no TOCTOU window for DNS rebinding.
3. **Manual redirect loop**: `AllowAutoRedirect` and `UseProxy` are both `false`. Only `307` and `308` redirects are followed (up to `Ssrf:MaxRedirects`, default `3`), and each hop re-runs `UrlPolicy` and connect-time IP pinning.

| IPv4 blocked | IPv6 blocked |
|---|---|
| `0.0.0.0/8` this-network | `::/128` unspecified, `::1/128` loopback |
| `10.0.0.0/8` private | `::/96` IPv4-compatible (deprecated) |
| `100.64.0.0/10` CGNAT | `64:ff9b:1::/48` local-use NAT64 |
| `127.0.0.0/8` loopback | `100::/64` discard |
| `169.254.0.0/16` link-local incl. `169.254.169.254` metadata | `2001::/32` Teredo, `2001::/23` IETF protocol assignments |
| `172.16.0.0/12` private | `2001:db8::/32`, `3fff::/20` documentation |
| `192.0.0.0/24` IETF protocol assignments | `2002::/16` 6to4 |
| `192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24` documentation | `fc00::/7` unique local incl. `fd00:ec2::254` metadata |
| `192.88.99.0/24` 6to4 relay | `fe80::/10` link-local, `fec0::/10` site-local |
| `192.168.0.0/16` private | `ff00::/8` multicast |
| `198.18.0.0/15` benchmarking | anything outside `2000::/3` |
| `224.0.0.0/4` multicast, `240.0.0.0/4` reserved, `255.255.255.255/32` | |

IPv4-mapped (`::ffff:a.b.c.d`) and NAT64 (`64:ff9b::/96`) addresses are evaluated against their embedded IPv4 address. `169.254.169.254` and `fd00:ec2::254` remain blocked even when `Ssrf:AllowedCidrs` is configured.

## Delivery semantics

Delivery is **at-least-once** and **unordered**. A delivery can be attempted more than once if a worker lease expires before the attempt is recorded, so receivers must deduplicate on `webhook-id`.

Retryable failures (`5xx`, `408`, `429`, timeouts, network errors) are rescheduled with exponential backoff and equal jitter (`d = min(Cap, Base * 2^(attempt - 1))`, then `d/2 + random * d/2`), honouring `Retry-After` when present. With the default `DeliveryOptions` (`Base = 10s`, `Cap = 1h`, `MaxAttempts = 8`):

| Failed attempt | Nominal delay | Actual delay (with equal jitter) |
|---|---|---|
| 1 | 10s | 5s – 10s |
| 2 | 20s | 10s – 20s |
| 3 | 40s | 20s – 40s |
| 4 | 80s | 40s – 80s |
| 5 | 2m 40s | 1m 20s – 2m 40s |
| 6 | 5m 20s | 2m 40s – 5m 20s |
| 7 | 10m 40s | 5m 20s – 10m 40s |
| 8 | — | Dead-lettered |

Non-retryable failures (such as `400` or SSRF blocks) dead-letter immediately. Dead-lettered deliveries can be replayed via `POST /api/v1/deliveries/{id}/replay`.

## Configuration

Settings come from environment variables (or `dotnet user-secrets` in development).

| Variable | Default | Meaning |
|---|---|---|
| `ConnectionStrings__HookBastion` | required | PostgreSQL connection string |
| `DataProtection__KeysPath` | required outside `Development` | Folder of the key ring that encrypts signing secrets; shared by all instances |
| `Delivery__Base`, `Delivery__Cap` | `00:00:10`, `01:00:00` | First and longest retry delay |
| `Delivery__MaxAttempts` | `8` | Attempts before dead-lettering |
| `Delivery__AttemptTimeout` | `00:00:10` | Time limit of one attempt, redirects included |
| `Delivery__Lease` | `00:01:00` | How long a worker owns a claimed delivery; must be long enough for a full batch |
| `Delivery__BatchSize`, `Delivery__MaxConcurrency` | `20`, `8` | Deliveries per claim, and sent at the same time |
| `Delivery__PollInterval` | `00:00:01` | Pause when nothing is due |
| `Worker__Enabled` | `true` | `false` runs the API without the worker |
| `Retention__Days` | `7` | Age at which finished deliveries and their messages are deleted |
| `RateLimits__PublishPerMinute`, `RateLimits__AdminPerMinute` | `600`, `120` | Requests per key |
| `RateLimits__AuthFailuresPerMinute` | `20` | Failed sign-ins per client address |
| `Ssrf__AllowedPorts__0` … | `80, 443, 8080, 8443` | Ports a webhook may use |
| `Ssrf__MaxRedirects` | `3` | Redirects followed per attempt |
| `Ssrf__AllowHttp`, `Ssrf__AllowedCidrs__0` … | `false`, empty | **Tests and the demo only**: plain HTTP and private ranges |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | empty | Where traces and metrics go; nothing is exported without it |

## Why not Svix or Hookdeck?

Svix and Hookdeck do far more: hosted control planes, customer-facing portals, payload transformations, and multi-region routing. HookBastion is a small, self-hosted .NET and PostgreSQL service focused on SSRF-safe delivery, transactional outbox leases, and Standard Webhooks signing.

For the same connect-time address-pinning pattern in Python, see [pinhttpx](https://github.com/nadarallen/pinhttpx).

## Use with sarifdesk

[sarifdesk](https://github.com/nadarallen/sarifdesk) can notify downstream tools when scan findings change by publishing `sarifdesk.findings.changed` events to HookBastion:

```sh
curl -fsS -X POST http://127.0.0.1:8081/api/v1/messages \
  -H "Authorization: Bearer $HOOKBASTION_KEY" \
  -H "Content-Type: application/json" \
  -d '{"eventType":"sarifdesk.findings.changed","payload":{"repo":"example/app","added":2,"fixed":1}}'
```

The publishing integration inside sarifdesk itself is optional and not built yet.

## Limitations

HookBastion is **not production-hardened**:

- **Key ring at rest**: endpoint signing secrets are encrypted with ASP.NET Core Data Protection (`DataProtection__KeysPath`). All instances sharing a database must share this folder; there is no KMS/HSM envelope encryption.
- **One address, one sign-in limit**: 20 failed requests in a minute block their client address for the rest of that minute, valid keys included. Behind a reverse proxy or NAT all callers share one address, so raise `RateLimits__AuthFailuresPerMinute` there and limit failures at the proxy.
- **Single-region**: relies on a single PostgreSQL primary for the transactional outbox.
- **No dashboard**: management is via the HTTP API and CLI only.

## Documentation

- [Learning Guide](https://github.com/nadarallen/hookbastion/blob/t3/hookbastion-m1/docs/LEARNING.md)
- [Architecture](docs/ARCHITECTURE.md)
- [API Contracts](docs/API_CONTRACTS.md)
- [Implementation Plan](docs/plans/IMPLEMENTATION_PLAN.md)
- [Architecture Decision Records](docs/decisions)

## License

[MIT](LICENSE)
