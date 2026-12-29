# Learning Guide — HookBastion

This guide walks through every major .NET, PostgreSQL, and security concept in **HookBastion** so you can explain how the system works and why it was built this way. It is written for someone comfortable with Python and JavaScript who is newer to C# and ASP.NET Core.

Each concept follows the same pattern: **what it is**, **where it lives**, **why HookBastion uses it (and the trade-off)**, and **one interview Q&A**.

---

## 1. C# and .NET Fundamentals

### Solution Layout and Central Package Management

- **What it is:** A `.slnx` solution file groups multiple `.csproj` projects (`HookBastion.Core`, `HookBastion.Data`, `HookBastion.Web`, plus test and sample projects). `Directory.Build.props` sets compiler rules for all projects at once, and `Directory.Packages.props` pins every NuGet package version in one place (Central Package Management, similar to a single `pyproject.toml` or `package-lock.json` at the root of a monorepo).
- **Where:** `HookBastion.slnx`, `Directory.Build.props`, `Directory.Packages.props`.
- **Why:** Putting pure domain logic in `src/HookBastion.Core/HookBastion.Core.csproj` with zero external dependencies means unit tests run in milliseconds without PostgreSQL or ASP.NET Core. Central Package Management prevents two projects from accidentally pulling different versions of EF Core or OpenTelemetry. The cost is a slightly more verbose project layout than a single-file app.
- **Interview Q&A:**
  - *Q: Why split a small service into Core, Data, and Web projects?*
  - *A:* Separating `HookBastion.Core` keeps pure logic like SSRF IP evaluation, HMAC signing, and backoff math free of database or HTTP framework dependencies. That lets us run hundreds of unit tests in memory in under a second, while `HookBastion.Data` and `HookBastion.Web` handle EF Core and ASP.NET Core wiring.

### Nullable Reference Types

- **What it is:** C# enables `<Nullable>enable</Nullable>` project-wide in `Directory.Build.props`. Reference types like `string` cannot be `null` unless explicitly marked `string?`, and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` turns any unhandled nullability warning into a compile error—similar to TypeScript's `strictNullChecks`.
- **Where:** `Directory.Build.props`, `src/HookBastion.Web/Delivery/DeliveryClient.cs`.
- **Why:** Webhook delivery handles many optional fields (`HttpStatus`, `ResponseSnippet`, `RetryAfterHeader`). Making nullability part of the type system catches `NullReferenceException` bugs at compile time rather than in production. The cost is occasional null-forgiving operators (`!`) when the compiler cannot prove a navigation property was loaded.
- **Interview Q&A:**
  - *Q: How does C# nullable reference types differ from Python type hints?*
  - *A:* Python type hints are erased at runtime and checked only if you run `mypy` or `pyright`. In HookBastion, nullable reference types are enforced by the C# compiler itself with warnings treated as errors, so code that dereferences a `string?` without a null check simply will not compile.

### Records and `readonly record struct`

- **What it is:** A `record` is an immutable reference type with value-based equality (like Python's `@dataclass(frozen=True)`). A `readonly record struct` is the value-type equivalent: it lives on the stack or inline in arrays rather than allocating on the heap.
- **Where:** `src/HookBastion.Core/Ssrf/SsrfDecision.cs`, `src/HookBastion.Web/Delivery/DeliveryClient.cs`.

```csharp
public readonly record struct SsrfDecision(bool Allowed, string Reason);
```

- **Why:** `IpPolicy.Evaluate` runs on every IP address of every DNS lookup. Returning a `readonly record struct` avoids heap allocations on the hot path, while `DeliveryAttemptResult` uses a `sealed record` because it carries larger strings and is passed across async boundaries.
- **Interview Q&A:**
  - *Q: When would you choose a `readonly record struct` over a `record` class?*
  - *A:* Use a `readonly record struct` for small, short-lived value objects like `SsrfDecision` (a `bool` and a `string` reference) that are created frequently on a hot path, because it avoids heap allocation and GC pressure. For larger objects or types that need inheritance or reference semantics, a `record` class is better.

---

## 2. Concurrency, Lifetimes, and Dependency Injection

### `async`/`await`, `CancellationToken`, and `Parallel.ForEachAsync`

- **What it is:** `async`/`await` in C# works much like JavaScript's `async`/`await` or Python's `asyncio`, except it runs on a multi-threaded thread pool by default rather than a single event loop. `CancellationToken` is a cooperative cancellation signal passed down the call stack, and `Parallel.ForEachAsync` runs an async delegate over a collection with a `MaxDegreeOfParallelism` cap.
- **Where:** `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`.

```csharp
ParallelOptions parallelOptions = new()
{
    MaxDegreeOfParallelism = _deliveryOptions.MaxConcurrency,
    CancellationToken = CancellationToken.None,
};
```

- **Why:** A batch of claimed deliveries can be sent concurrently, but unbounded `Task.WhenAll` could open thousands of sockets at once. `Parallel.ForEachAsync` gives bounded concurrency out of the box—simpler and less error-prone than manually acquiring and releasing a `SemaphoreSlim` around every task. Notice that `CancellationToken.None` is passed to `ParallelOptions` and `ProcessOneAsync` so an in-flight HTTP attempt isn't aborted mid-write during shutdown.
- **Interview Q&A:**
  - *Q: Why use `Parallel.ForEachAsync` instead of `Task.WhenAll` or `SemaphoreSlim`?*
  - *A:* `Task.WhenAll` has no built-in concurrency limit, which can exhaust sockets or database connections under load. `Parallel.ForEachAsync` enforces `MaxDegreeOfParallelism` cleanly without the boilerplate of managing a `SemaphoreSlim` and `try`/`finally` release blocks.

### `BackgroundService` and Hosted-Service Lifetime

- **What it is:** `BackgroundService` is ASP.NET Core's base class for long-running background tasks that start when the web host boots and stop gracefully when the host receives `SIGTERM`.
- **Where:** `src/HookBastion.Web/Delivery/DeliveryWorker.cs`, `src/HookBastion.Web/Delivery/RetentionJob.cs`.
- **Why:** Running the delivery loop inside the same process as the API keeps deployment simple (one container, one binary) while still reacting to graceful shutdown via `stoppingToken`. The cost is that API traffic and background delivery share CPU and memory, though `DeliveryProcessor` bounds concurrency.
- **Interview Q&A:**
  - *Q: What happens to `DeliveryWorker` when the container receives `SIGTERM`?*
  - *A:* ASP.NET Core cancels the `stoppingToken` passed to `ExecuteAsync`. The worker stops claiming new batches and exits its loop cleanly, while any in-flight `ProcessOneAsync` call finishes recording its outcome within its own `PersistTimeout`.

### DI Lifetimes and Why `DbContext` Is Scoped

- **What it is:** ASP.NET Core's built-in dependency injection container has three lifetimes: `Singleton` (one instance for the app's lifetime), `Scoped` (one instance per HTTP request or manual scope), and `Transient` (new instance every time). EF Core's `HookBastionDbContext` is registered as `Scoped` because it is not thread-safe and tracks entity changes per unit of work.
- **Where:** `src/HookBastion.Data/DataServiceCollectionExtensions.cs`, `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`.

```csharp
using IServiceScope scope = _scopeFactory.CreateScope();
HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
```

- **Why:** `DeliveryWorker` and `DeliveryProcessor` are singletons, so they cannot inject `HookBastionDbContext` directly (doing so would cause a captive-dependency error or concurrent-access crash). Instead, `DeliveryProcessor` injects `IServiceScopeFactory` and creates a fresh `IServiceScope` for claiming a batch and another for persisting each delivery's outcome.
- **Interview Q&A:**
  - *Q: Why can't a `BackgroundService` inject `DbContext` directly in its constructor?*
  - *A:* `BackgroundService` is a singleton, whereas `DbContext` is scoped and not thread-safe. Injecting `DbContext` into a singleton would either fail DI scope validation at startup or share one change tracker across concurrent tasks; using `IServiceScopeFactory` gives each unit of work its own isolated `DbContext`.

---

## 3. Networking and SSRF Defense

### `IHttpClientFactory`, `SocketsHttpHandler`, `ConnectCallback`, and `UseProxy = false`

- **What it is:** In .NET, creating a `new HttpClient()` per request exhausts OS sockets (`TIME_WAIT`), while a single static `HttpClient` ignores DNS changes. `IHttpClientFactory` manages handler lifetimes and connection pooling. `SocketsHttpHandler` is the underlying HTTP transport, and its `ConnectCallback` hook lets us intercept TCP connection creation.
- **Where:** `src/HookBastion.Web/Delivery/DeliveryServiceCollectionExtensions.cs`, `src/HookBastion.Web/Delivery/PinnedConnectionFactory.cs`.

```csharp
AllowAutoRedirect = false,
UseProxy = false,
UseCookies = false,
AutomaticDecompression = DecompressionMethods.None,
ConnectTimeout = TimeSpan.FromSeconds(5),
MaxResponseHeadersLength = 16,
```

- **Why:** Setting `AllowAutoRedirect = false` prevents `HttpClient` from silently following a `302` redirect to `http://169.254.169.254/`. Setting `UseProxy = false` ensures an `HTTP_PROXY` environment variable cannot bypass our `ConnectCallback`. `PooledConnectionLifetime = TimeSpan.FromMinutes(2)` rotates pooled connections so DNS updates are picked up without leaking sockets.
- **Interview Q&A:**
  - *Q: Why disable `AllowAutoRedirect` and `UseProxy` on the delivery `HttpClient`?*
  - *A:* Automatic redirects would let a malicious subscriber return a `302` to an internal IP after passing the initial URL check, and a system proxy would route traffic through the proxy instead of our `ConnectCallback`. Disabling both forces every hop through our SSRF validation and pinned socket connection.

### DNS Rebinding and TOCTOU

- **What it is:** Time-of-Check to Time-of-Use (TOCTOU) happens when you resolve a hostname to an IP, verify the IP is public, and then let `HttpClient` resolve the hostname *again* when connecting. An attacker's DNS server can return a public IP on the first lookup (TTL 0) and `127.0.0.1` or `169.254.169.254` on the second lookup.
- **Where:** `src/HookBastion.Web/Delivery/PinnedConnectionFactory.cs`, `src/HookBastion.Web/Delivery/DeliveryClient.cs`.
- **Why:** `PinnedConnectionFactory.ConnectAsync` resolves DNS *once* inside `ConnectCallback`, evaluates **every** returned IP against `IpPolicy`, and then opens the `Socket` directly to the vetted `IPAddress` (`await socket.ConnectAsync(target, context.DnsEndPoint.Port, ct)`). There is no second DNS lookup between check and connect.
- **Interview Q&A:**
  - *Q: How does HookBastion prevent DNS rebinding?*
  - *A:* Instead of checking DNS before calling `HttpClient`, we perform DNS resolution inside `SocketsHttpHandler.ConnectCallback`, validate every returned IP against `IpPolicy`, and connect the TCP socket directly to the validated `IPAddress`. Because the socket connects to the pinned IP, a second DNS lookup never happens.

### IPv4-Mapped and NAT64 Addresses (and the Two Reserved IPv6 Blocks Story)

- **What it is:** IPv6 has transition mechanisms that embed IPv4 addresses inside IPv6: IPv4-mapped (`::ffff:127.0.0.1`), 6to4 (`2002::/16`), Teredo (`2001::/32`), and NAT64 (`64:ff9b::/96` and `64:ff9b:1::/48`). If an SSRF filter only checks IPv4 CIDR ranges, an attacker can wrap `127.0.0.1` or `169.254.169.254` in one of these IPv6 formats and bypass the filter.
- **Where:** `src/HookBastion.Core/Ssrf/IpPolicy.cs`, `src/HookBastion.Core/Ssrf/BlockedRanges.cs`.
- **Why:** `IpPolicy.Evaluate` normalizes IPv4-mapped addresses (`address.IsIPv4MappedToIPv6`) back to IPv4 and checks them against IPv4 blocked ranges, while `BlockedRanges` explicitly blocks NAT64, 6to4, Teredo, ULA (`fc00::/7`), link-local (`fe80::/10`), and AWS EC2 metadata (`fd00:ec2::254`).
- **Story — Comparing 30,155 addresses with Python's `ipaddress`:** During M1, we cross-checked HookBastion's `IpPolicy` against Python's standard-library `ipaddress` module across 30,155 test addresses. That comparison surfaced two reserved IPv6 blocks (`100::/64` discard-only and `2001:2::/48` benchmarking) that were missing from our initial list and were immediately added to `BlockedRanges`.
- **Interview Q&A:**
  - *Q: Why isn't checking `IPAddress.IsLoopback` and RFC 1918 ranges enough for SSRF protection?*
  - *A:* Attackers can bypass naive checks using IPv4-mapped IPv6 addresses like `::ffff:127.0.0.1`, NAT64 prefixes (`64:ff9b::/96`), or cloud metadata endpoints like `169.254.169.254` and `fd00:ec2::254`. HookBastion unwraps IPv4-mapped addresses and checks an explicit deny-list of all special-purpose IPv4 and IPv6 ranges.

---

## 4. Cryptography, Secrets, and Auth

### HMAC vs Hashing vs Encryption, and Data Protection

- **What it is:**
  - **Hashing** (SHA-256) is one-way: used to store API keys (`hb_...`) so a database leak does not expose usable tokens.
  - **HMAC** (HMAC-SHA256) is a keyed hash: used to sign outbound webhook payloads (`WebhookSigner`) so receivers can verify authenticity and integrity.
  - **Symmetric Encryption** (ASP.NET Core Data Protection) is two-way: used to encrypt endpoint signing secrets (`SecretProtected`) at rest because the worker needs the plaintext secret to compute HMAC signatures.
- **Where:** `src/HookBastion.Core/Signing/WebhookSigner.cs`, `src/HookBastion.Core/Keys/ApiKeyFormat.cs`, `src/HookBastion.Web/Application/SecretProtector.cs`.
- **Why:** Each primitive matches its threat model. We never store plaintext API keys, and we never log or expose endpoint secrets after creation. The trade-off of Data Protection is that all app instances sharing a database must share the `DataProtection__KeysPath` directory.
- **Interview Q&A:**
  - *Q: Why are API keys hashed in the database while endpoint signing secrets are encrypted?*
  - *A:* API keys only need to be verified when a client sends them, so a one-way SHA-256 hash is enough. Endpoint secrets must be used by the delivery worker to compute HMAC-SHA256 signatures on outbound payloads, so they must be reversibly encrypted with Data Protection.

### Constant-Time Comparison

- **What it is:** Standard string or byte-array equality (`==` or `SequenceEqual`) exits on the first mismatched byte, leaking timing information that attackers can use to guess secrets byte by byte. `CryptographicOperations.FixedTimeEquals` compares every byte in constant time.
- **Where:** `src/HookBastion.Core/Signing/WebhookVerifier.cs`, `src/HookBastion.Web/Auth/ApiKeyAuthenticationHandler.cs`.
- **Why:** Both webhook signature verification and API key hash comparison use `CryptographicOperations.FixedTimeEquals` so response times do not leak secret bytes.
- **Interview Q&A:**
  - *Q: Why use `CryptographicOperations.FixedTimeEquals` instead of `==` when comparing signatures?*
  - *A:* Normal equality short-circuits at the first differing byte, which can allow timing side-channel attacks. `FixedTimeEquals` always inspects the full length of both buffers in constant time.

---

## 5. Outbox, Leases, and Reliability

### The Transactional Outbox

- **What it is:** When a producer publishes an event (`POST /api/v1/messages`), `PublishService` inserts the `Message` row and one `Delivery` row per matching active `Endpoint` inside a **single PostgreSQL transaction**.
- **Where:** `src/HookBastion.Web/Application/PublishService.cs`.
- **Why:** If you wrote to PostgreSQL and then pushed to an external queue like RabbitMQ, a crash between the two writes would lose the webhook. With the transactional outbox, either both the message and its deliveries are committed, or neither is.
- **Interview Q&A:**
  - *Q: What problem does the transactional outbox solve?*
  - *A:* It eliminates the dual-write problem between the database and a message broker. Because the `messages` row and `deliveries` rows are committed in one PostgreSQL transaction, a published event can never be persisted without its corresponding delivery jobs.

### `FOR UPDATE SKIP LOCKED`, Leases, and At-Least-Once Delivery

- **What it is:** Multiple `DeliveryWorker` instances can poll PostgreSQL at the same time. `FOR UPDATE OF d SKIP LOCKED` locks up to `BatchSize` due rows for the claiming transaction and skips any rows currently locked by another worker. Once claimed, each row gets a `LockedUntil` lease timestamp and a unique `LockToken` (`Guid.CreateVersion7()`).
- **Where:** `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`.

```csharp
var candidates = await db.Deliveries
    .FromSqlRaw("""
        SELECT d.*
        FROM deliveries d
        INNER JOIN endpoints e ON e.id = d.endpoint_id
        WHERE d.status IN ('pending', 'in_flight')
          AND d.next_attempt_at <= {0}
          AND (d.locked_until IS NULL OR d.locked_until <= {0})
```

- **Why:** `SKIP LOCKED` turns PostgreSQL into a contention-free work queue without needing Redis or RabbitMQ. Leases guarantee **at-least-once** delivery: if a worker crashes mid-flight, its lease expires and another worker reclaims the row.
- **Interview Q&A:**
  - *Q: Why do we need both `FOR UPDATE SKIP LOCKED` and a `LockToken`?*
  - *A:* `SKIP LOCKED` prevents two workers from claiming the same row simultaneously. The `LockToken` protects against a slow worker whose lease expired: when it finally tries to write its outcome, the `WHERE lock_token = ...` check fails so it cannot overwrite the newer worker's state.

### Idempotency Keys

- **What it is:** Producers can pass an `Idempotency-Key` header on `POST /api/v1/messages`. HookBastion stores it with a SHA-256 hash of the request body (`IdempotencyKey` + `RequestHash`) and a unique index.
- **Where:** `src/HookBastion.Web/Application/PublishService.cs`.
- **Why:** If a network timeout causes a producer to retry `POST /api/v1/messages` with the same `Idempotency-Key` and same body, HookBastion returns the original `202` response without creating duplicate deliveries. If the same key is reused with a *different* body, it returns `422 idempotency-key-reused`.
- **Interview Q&A:**
  - *Q: What happens if a client reuses an `Idempotency-Key` with a different payload?*
  - *A:* `PublishService` compares the stored `RequestHash` against the new request's hash. If they match, it returns the original message; if they differ, it rejects the request with `422 idempotency-key-reused` to prevent silent data corruption.

### Exponential Backoff with Jitter (and Why Retries Are Persisted Instead of Polly)

- **What it is:** Failed retryable deliveries wait `base * 2^(attempt - 1)` plus random jitter, capped at `MaxDelay` (or honouring a `Retry-After` header when present). The next attempt time is saved to `deliveries.next_attempt_at` in PostgreSQL.
- **Where:** `src/HookBastion.Core/Delivery/Backoff.cs`, `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`.
- **Why:** In-memory retry libraries like Polly hold retries in RAM; if the container restarts during a 10-minute backoff, all pending retries are lost. Persisting `next_attempt_at` in PostgreSQL survives restarts and deployments, and jitter prevents thundering herds when a downstream receiver recovers.
- **Interview Q&A:**
  - *Q: Why persist retry schedules in PostgreSQL instead of using Polly?*
  - *A:* Polly retries live in process memory and are lost on a crash or deploy, and holding a thread or timer for minutes or hours wastes resources. Persisting `next_attempt_at` in the outbox makes retries durable across restarts.

---

## 6. Data, API, and Observability

### EF Core Migrations and Raw SQL Safety

- **What it is:** EF Core migrations version-control the PostgreSQL schema (`0001_Initial`). For the `SKIP LOCKED` query that LINQ cannot express directly, HookBastion uses `FromSqlRaw` with positional parameters (`{0}`, `{1}`), which EF Core turns into parameterized SQL (`$1`, `$2`)—never string interpolation.
- **Where:** `src/HookBastion.Data/Migrations/20261228061620_0001_Initial.cs`, `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`.
- **Why:** Parameterized `FromSqlRaw` gives us PostgreSQL-specific locking (`FOR UPDATE OF d SKIP LOCKED`) with zero SQL injection risk.
- **Interview Q&A:**
  - *Q: Is `FromSqlRaw` in `DeliveryProcessor` vulnerable to SQL injection?*
  - *A:* No, because it uses EF Core's `{0}` parameter placeholders rather than C# string interpolation. EF Core binds those values as PostgreSQL parameters.

### Problem Details (RFC 9457)

- **What it is:** Every API error returns `application/problem+json` with `type`, `title`, `status`, `detail`, and a stable `code` extension field.
- **Where:** `src/HookBastion.Web/Api/Problems.cs`.
- **Why:** Consistent, machine-readable error responses make it easy for callers and contract tests (`ContractCoverageTests`) to assert exact error codes like `ssrf-blocked` or `idempotency-key-reused`.
- **Interview Q&A:**
  - *Q: Why use Problem Details instead of ad-hoc `{ "error": "..." }` JSON?*
  - *A:* Problem Details (RFC 9457) is an HTTP standard supported natively by ASP.NET Core, giving every error a consistent shape (`status`, `title`, `detail`) plus our custom `code` field for programmatic handling.

### Rate Limiting

- **What it is:** ASP.NET Core's built-in rate limiter (`RateLimiting`) caps `POST /api/v1/messages` per API key using a fixed-window limiter, while `AuthFailureLimiter` throttles repeated invalid API key attempts per IP.
- **Where:** `src/HookBastion.Web/Api/RateLimiting.cs`, `src/HookBastion.Web/Auth/AuthFailureLimiter.cs`.
- **Why:** Rate limiting protects the outbox from a runaway producer and slows down brute-force API key guessing, returning `429 Too Many Requests` with `Retry-After`.
- **Interview Q&A:**
  - *Q: Why have a separate `AuthFailureLimiter` in addition to endpoint rate limiting?*
  - *A:* Endpoint rate limiting partitions by authenticated API key, which doesn't apply to unauthenticated or invalid-key requests. `AuthFailureLimiter` partitions by client IP on failed auth attempts to stop brute-force guessing.

### OpenTelemetry and Why HTTP Client Instrumentation Is Off

- **What it is:** OpenTelemetry exports traces (`webhook.deliver` spans) and metrics (attempt counters, duration histograms, oldest-pending-age gauge) via OTLP. Crucially, `OpenTelemetry.Instrumentation.Http` is **not** installed, and `ActivityHeadersPropagator` is set to `null` on `SocketsHttpHandler`.
- **Where:** `src/HookBastion.Web/Observability/Telemetry.cs`, `src/HookBastion.Web/Delivery/DeliveryServiceCollectionExtensions.cs`.
- **Why:** Standard HTTP client instrumentation automatically records `url.full` (including path and query string) and injects `traceparent` headers into outbound requests. Both violate our security requirements (SEC-007): we must never log or export endpoint paths/queries, and we shouldn't leak internal trace IDs to third-party subscribers.
- **Interview Q&A:**
  - *Q: Why did you turn off `OpenTelemetry.Instrumentation.Http`?*
  - *A:* Automatic HTTP instrumentation records full URLs—including paths and query parameters that may contain tokens—and injects `traceparent` headers into outbound requests. Instead, `DeliveryClient` emits a single manual `webhook.deliver` span with only safe attributes like `server.address`, `server.port`, and `http.response.status_code`.

### `TimeProvider` and `FakeTimeProvider`

- **What it is:** .NET 8+ introduced `TimeProvider` as an injectable abstraction over `DateTimeOffset.UtcNow` and timers. Tests inject `FakeTimeProvider` to advance time deterministically without `Thread.Sleep`.
- **Where:** `src/HookBastion.Web/Delivery/DeliveryProcessor.cs`, `tests/HookBastion.Web.Tests/Delivery/DeliveryProcessorTests.cs`.
- **Why:** Testing lease expiration, exponential backoff, and retention cleanup with real wall-clock waits would be slow and flaky. `FakeTimeProvider.Advance(...)` makes time-dependent tests instant and deterministic.
- **Interview Q&A:**
  - *Q: How do you test lease expiration and backoff without `Thread.Sleep`?*
  - *A:* Production code reads time from an injected `TimeProvider`. In tests, we pass `FakeTimeProvider` and call `Advance()` to jump forward past `LockedUntil` or `NextAttemptAt` in zero milliseconds.

---

## 7. Testing and Deployment

### xUnit Theories, Testcontainers, and In-Test Kestrel Receivers

- **What it is:**
  - `[Theory]` with `[InlineData]` runs the same test method across dozens of inputs (e.g., `IpPolicyTests`).
  - `Testcontainers.PostgreSql` (`PostgresFixture`) spins up a real `postgres:17-alpine` container for integration tests so `FOR UPDATE SKIP LOCKED` and migrations are tested against real PostgreSQL, not SQLite.
  - `TestReceiver` starts an in-process Kestrel HTTP server on `127.0.0.1` with a dynamic port, paired with `FakeDnsResolver` so tests never touch the internet.
- **Where:** `tests/HookBastion.Core.Tests/Ssrf/IpPolicyTests.cs`, `tests/HookBastion.Web.Tests/Infrastructure/PostgresFixture.cs`, `tests/HookBastion.Web.Tests/Infrastructure/TestReceiver.cs`.
- **Why:** Mocking `DbContext` or `HttpClient` hides real SQL locking bugs and real socket/TLS behaviour. Testing against real PostgreSQL and real Kestrel on loopback catches issues that mocks miss.
- **Interview Q&A:**
  - *Q: Why use Testcontainers instead of an in-memory database for integration tests?*
  - *A:* In-memory providers do not support `FOR UPDATE SKIP LOCKED`, PostgreSQL-specific column types, or real migration scripts. Testcontainers runs the exact `postgres:17-alpine` image we use in Docker Compose.

### Docker Multi-Stage Builds and Non-Root Users

- **What it is:** `Dockerfile` uses a `mcr.microsoft.com/dotnet/sdk:10.0` stage to restore and publish, then copies only the compiled output into a minimal `mcr.microsoft.com/dotnet/aspnet:10.0` runtime image running as the non-root `app` user.
- **Where:** `Dockerfile`, `samples/HookBastion.DemoReceiver/Dockerfile`.
- **Why:** Multi-stage builds keep the SDK and source code out of the final image, shrinking image size and attack surface. Running as non-root limits damage if the process is ever compromised.
- **Interview Q&A:**
  - *Q: Why use a multi-stage Dockerfile with a non-root user?*
  - *A:* The SDK image is large and contains compilers we don't need at runtime. Copying only the published binaries into the `aspnet:10.0` runtime image and switching to a non-root user reduces both image size and blast radius.

---

## 8. Detailed Walk-Throughs

### Walk-Through 1: The SSRF Guard (from URL String to Connected Socket)

1. **URL validation at registration & send (`UrlPolicy`):** When an endpoint is created (`POST /api/v1/endpoints`), updated (`PATCH`), or about to be delivered to (`DeliveryClient`), `UrlPolicy.Check` parses the URI, rejects non-HTTP/HTTPS schemes (and rejects HTTP unless `Ssrf:AllowHttp` is enabled for tests and the demo), rejects embedded `userinfo` (`https://user:pass@host`), and rejects IP literals that `IpPolicy` blocks.
2. **Redirect loop (`DeliveryClient`):** `SocketsHttpHandler.AllowAutoRedirect` is `false`. If a subscriber responds with `307`/`308`, `DeliveryClient` reads the `Location` header, resolves relative URLs against the current URI, re-runs `UrlPolicy.Check`, and follows at most `MaxRedirects` (3) hops. Exceeding the limit or redirecting to a blocked target records `AttemptOutcome.RedirectRejected` or `SsrfBlocked`.
3. **DNS resolution & IP pinning (`PinnedConnectionFactory.ConnectAsync`):** When `SocketsHttpHandler` needs a TCP connection, it invokes `ConnectCallback`. `PinnedConnectionFactory` resolves the hostname once via `IDnsResolver` (or parses an IP literal), evaluates **every** returned `IPAddress` through `IpPolicy.Evaluate` (unwrapping IPv4-mapped IPv6, blocking loopback, RFC 1918, link-local, metadata `169.254.169.254` / `fd00:ec2::254`, NAT64, 6to4, Teredo, ULA, and reserved ranges unless explicitly in `Ssrf:AllowedCidrs`).
4. **Socket connect:** If any returned IP is blocked, `SsrfBlockedException` is thrown before any packet is sent. Otherwise, `PinnedConnectionFactory` opens a `Socket` directly to `addresses[0]` and records the vetted IP on `HttpRequestOptions` so `DeliveryAttempt.ResolvedIp` is accurate.

### Walk-Through 2: The Lease Loop (from Claim to Last Write)

1. **Claim (`DeliveryProcessor.ClaimBatchAsync`):** Inside a database transaction, `DeliveryProcessor` runs `SELECT d.* FROM deliveries d INNER JOIN endpoints e ON e.id = d.endpoint_id ... FOR UPDATE OF d SKIP LOCKED` for `Pending` rows whose `next_attempt_at <= now` and for `InFlight` rows whose lease has run out (`locked_until < now`). For each claimed row, it sets `Status = InFlight`, `LockedUntil = now + Lease`, `LockToken = Guid.CreateVersion7()`, and increments `AttemptCount`.
2. **Concurrent send (`Parallel.ForEachAsync`):** Outside the claim transaction, `DeliveryProcessor` dispatches up to `MaxConcurrency` deliveries in parallel. Before sending, it checks `_timeProvider.GetUtcNow() + AttemptTimeout >= item.LockedUntil`: if a whole attempt no longer fits into the lease, it skips sending and leaves the delivery to the next claim. `DeliveryOptions.Validate` refuses settings under which a full batch could not finish within the lease.
3. **Outcome write (`ProcessOneAsync`):** After `DeliveryClient.SendAsync` returns, `DeliveryProcessor` opens a new `IServiceScope`, begins a transaction, inserts a `DeliveryAttempt` row, and updates the `Delivery` row **only if `d.Id == item.DeliveryId && d.LockToken == item.LockToken`**. On success (`2xx`), `Status` becomes `Succeeded`. On retryable failure with attempts remaining, `Status` returns to `Pending` with `NextAttemptAt` computed by `Backoff` (or `Retry-After`). Otherwise, `Status` becomes `DeadLettered`.
4. **Edge cases:**
   - **Worker dies mid-flight:** `LockedUntil` expires after the lease duration; another worker's `ClaimBatchAsync` picks up the row and issues a new `LockToken`.
   - **Lease runs out while a slow subscriber is still responding:** Another worker claims the row and overwrites `LockToken`. When the slow worker finishes, its `LockToken` check matches 0 rows, logs `StaleLockToken`, and rolls back without corrupting state.
   - **Endpoint is deleted meanwhile:** Deleting is soft: the endpoint gets `deleted_at`, and its open deliveries become `Cancelled` in the same transaction. The outcome update requires the delivery to be still `InFlight` with the same `LockToken`, so it affects 0 rows and rolls back cleanly.

---

## 9. War Stories from Building HookBastion

1. **Two reserved IPv6 blocks found by comparing 30,155 addresses with Python:** Cross-checking `IpPolicy` against Python's `ipaddress` module across 30,155 addresses caught two reserved IPv6 ranges (`100::/64` and `2001:2::/48`) that were missing from `BlockedRanges`.
2. **Protections that no test noticed until switched off on purpose:** During M3 QA, five protections were deliberately disabled one by one. Disabling automatic redirect blocking (`AllowAutoRedirect = true`) and disabling connection reuse/pinning were caught immediately by targeted tests—proving why mutation-style verification matters.
3. **Cancelled deliveries that were never cleaned up:** If a worker is cancelled or crashes after claiming a batch, `in_flight` rows remain with an active `LockedUntil`. Because `ClaimBatchAsync` queries `status IN ('pending', 'in_flight')` when `locked_until <= now`, expired leases are automatically reclaimed without needing a separate sweeper job.

---

## 10. Your Task: M4-05 (`GET /api/v1/endpoints/{id}/stats`)

M4-05 is left for you to implement by hand:

- **What to build:** `GET /api/v1/endpoints/{id}/stats` returning `EndpointStats` (counts of deliveries per status for that endpoint, or `404 not-found` if the endpoint does not exist).
- **Files to read first:** `docs/API_CONTRACTS.md` (for the exact `EndpointStats` shape), `src/HookBastion.Web/Api/EndpointsApi.cs` (for route registration and auth scope), and `src/HookBastion.Web/Application/DeliveryQueries.cs` (for how delivery queries are structured).
- **Tests to write:** Add `Stats_CountsPerStatus` and `Stats_UnknownEndpoint_404` in a new `EndpointStatsTests.cs` file under `tests/HookBastion.Web.Tests/Api/`.

---

## 11. Explain hookbastion in 60 seconds

> HookBastion is a self-hosted, SSRF-safe webhook delivery service built on ASP.NET Core 10 and PostgreSQL. Producers publish events to `POST /api/v1/messages` with an idempotency key, and HookBastion writes the message and one delivery row per matching endpoint in a single PostgreSQL transaction—a transactional outbox. A background worker claims due deliveries using `FOR UPDATE SKIP LOCKED` and short-lived row leases, signs each payload with Standard Webhooks v1 HMAC-SHA256, and sends it through a hardened `SocketsHttpHandler` whose `ConnectCallback` resolves DNS once, validates every IP against an SSRF policy, and pins the TCP socket to the vetted IP. Failed attempts are persisted with exponential backoff and jitter, and exhausted deliveries move to dead-letter status where they can be replayed.

---

## 12. Ten Likely Interview Questions

1. **Why use PostgreSQL as both the store and the queue instead of RabbitMQ or SQS?**
   - *A:* Using PostgreSQL with `FOR UPDATE SKIP LOCKED` eliminates the dual-write problem between the database and an external broker. It also keeps local development and deployment simple—one database, no extra infrastructure—while still supporting multiple concurrent worker instances.

2. **How do you prevent SSRF via DNS rebinding?**
   - *A:* We resolve DNS inside `SocketsHttpHandler.ConnectCallback`, evaluate every returned IP against `IpPolicy`, and connect the `Socket` directly to the validated `IPAddress`. Because no second DNS lookup occurs between validation and `connect()`, a TTL-0 DNS rebinding attack cannot swap in `127.0.0.1`.

3. **What happens if a subscriber returns a `302` redirect to `http://169.254.169.254/`?**
   - *A:* `AllowAutoRedirect` is `false` on `SocketsHttpHandler`, so `DeliveryClient` handles redirects manually. It validates the `Location` URL through `UrlPolicy` and `IpPolicy` on every hop, blocks the redirect as `SsrfBlocked` or `RedirectRejected`, and caps total hops at 3.

4. **Why not use Polly for webhook retries?**
   - *A:* Polly retries live in process memory, so a container restart or deploy wipes out any pending backoff timers. Persisting `next_attempt_at` in PostgreSQL makes retries durable across restarts and lets any worker instance pick them up.

5. **How does HookBastion guarantee at-least-once delivery without duplicate concurrent sends?**
   - *A:* `FOR UPDATE SKIP LOCKED` ensures two workers cannot claim the same row at the same time, and each claim sets a `LockedUntil` lease and a unique `LockToken`. If a worker crashes, its lease expires and another worker reclaims the row; if a slow worker finishes after its lease expired, its `LockToken` check fails so it cannot overwrite the newer state.

6. **How are webhook payloads signed, and how do receivers verify them?**
   - *A:* Each attempt is signed per Standard Webhooks v1 using HMAC-SHA256 over `webhook-id.webhook-timestamp.body` with the endpoint's secret. Receivers verify the `v1,<base64>` signature against the raw body bytes using constant-time comparison, check a 5-minute timestamp tolerance, and deduplicate on `webhook-id`.

7. **Why are API keys hashed while endpoint secrets are encrypted?**
   - *A:* API keys only need to be verified on incoming requests, so a one-way SHA-256 hash is enough. Endpoint secrets must be read in plaintext by the delivery worker to compute HMAC signatures, so they are encrypted at rest with ASP.NET Core Data Protection.

8. **Why is `OpenTelemetry.Instrumentation.Http` excluded from the project?**
   - *A:* Automatic HTTP client instrumentation records full URLs—including paths and query strings that may contain secrets—and injects `traceparent` headers into outbound requests. Instead, `DeliveryClient` emits a single manual `webhook.deliver` span with only safe attributes like host, port, attempt number, and status code.

9. **How do you test time-dependent logic like leases and backoff without flaky sleeps?**
   - *A:* Production services inject .NET's `TimeProvider` instead of calling `DateTimeOffset.UtcNow` directly. Integration and unit tests inject `FakeTimeProvider` and call `Advance()` to move time forward deterministically.

10. **What is the biggest limitation of HookBastion as a single-region service?**
    - *A:* It relies on a single PostgreSQL primary for the transactional outbox and a shared `DataProtection__KeysPath` volume for endpoint secret decryption. Scaling workers horizontally works out of the box, but multi-region active-active would require a different queueing and key-management architecture.
