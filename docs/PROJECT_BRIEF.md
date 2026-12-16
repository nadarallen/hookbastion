# Project Brief — hookbastion

_Owner: coordinator. Written by the architect on 2026-12-16 from the approved project set._
_Sources: `job-agent repo (private) docs/research/mobile-dotnet-project-ideas.md` §3.4 and its critique (`…-critique.md`, binding where they differ: narrow scope, strict SSRF guard)._

- **Purpose:** a small, self-hosted webhook delivery service. Producers publish an event once;
  hookbastion stores it in a transactional outbox, signs it (Standard Webhooks, HMAC-SHA256), and
  delivers it to every subscribed endpoint with retries, exponential backoff with jitter, a dead-letter
  state, an attempt log and manual replay, while refusing to connect to private, loopback, link-local
  or cloud-metadata addresses (SSRF guard with DNS pinning). A learning and portfolio project.
- **Pitch (README first line):** "Send webhooks that are signed, retried, and can't be turned against
  your own network."
- **Users and stakeholders:**
  - The user (owner) who must explain the concurrency and SSRF design in interviews.
  - Reviewers who run the compose demo in under 2 minutes.
  - Producers: any service with an HTTP client; optionally sarifdesk (`~/Projects/DotNet/sarifdesk`, its stretch task M4-06).
  - Antigravity (writes code and tests), Claude (plans and reviews).
- **Deliverables:**
  1. ASP.NET Core 10 minimal API: endpoint registry, publish API with idempotency keys, delivery/attempt queries, replay.
  2. A `BackgroundService` delivery worker using Postgres `FOR UPDATE SKIP LOCKED` leases.
  3. SSRF-safe HTTP delivery (pinned IP per connection, redirect re-checks, IPv6 and IPv4-mapped coverage).
  4. A demo receiver sample that verifies signatures, and a scripted compose demo.
  5. Unit and integration tests (xUnit v3, WebApplicationFactory, Testcontainers), GitHub Actions CI.
  6. README with diagrams and a terminal GIF or screenshots, MIT licence, `docs/LEARNING.md`.
- **Stack:** .NET 10 LTS (C# 14), ASP.NET Core minimal APIs + hosted `BackgroundService`, EF Core 10 +
  Npgsql + PostgreSQL 17, ASP.NET Core Data Protection, xUnit v3, Testcontainers, OpenTelemetry, Docker.
  Details in `docs/ARCHITECTURE.md` and ADR `docs/decisions/0001-stack-and-scope.md`.
- **Out of scope (v1, per critique §5):** Prometheus endpoint, circuit breaker, load and chaos test
  scripts, a UI, multi-tenancy, secret rotation with overlap, ordered delivery, fan-in/transformations,
  Polly in-process retries (retries are persisted instead), cloud deployment.
- **Constraints:**
  - Effort: about 1.5–2.5 weeks of Antigravity time across M0–M4.
  - Free tier only; no cloud deploy that needs a card; the demo is docker compose plus a recorded GIF.
  - Never claim production readiness. Delivery is at-least-once and unordered; README says so.
  - The .NET 10 SDK is not installed on the development machine; installing it needs the user's approval.
- **Prior art (README must answer "why not these?"):** Svix (open-source webhook service, origin of the
  Standard Webhooks spec) and Hookdeck. hookbastion is a small learning implementation whose focus is the
  SSRF guard and the outbox/lease design.
- **Relation to other repos:** overlaps pinhttpx (SSRF-safe HTTP client) in idea; README links to it
  and explains the .NET-specific design (`SocketsHttpHandler.ConnectCallback`). Standalone: no code
  dependency on sarifdesk or pinhttpx.
