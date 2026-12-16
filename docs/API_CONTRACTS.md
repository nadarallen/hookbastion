# API Contracts — hookbastion

_Owner: architect. Contracts change first, in their own task, and before any dependent work starts._
_Version: v1 (Proposed 2026-12-16, ADR 0001)._

## 1. Conventions
- Base path `/api/v1`; breaking change → `/api/v2`; additive fields do not bump the version.
- JSON UTF-8, `camelCase`, enums as strings, `null` fields omitted. Times ISO 8601 UTC with `Z`. IDs UUID v7 strings.
- Auth: `Authorization: Bearer hb_<keyId>_<secret>`. Scopes: `publish`, `admin`.
- Pagination: `page` (1-based), `pageSize` (default 50, max 200) → `{ items, page, pageSize, total }`.
- Rate limits per key: `POST /messages` 600/min; all other routes 120/min. 429 has `Retry-After`.
- Delivery semantics: **at-least-once, unordered**. Receivers must dedupe on `webhook-id`.

## 2. Errors (RFC 9457 `application/problem+json`, `type` = `https://hookbastion.dev/problems/<code>`)
| HTTP | `<code>` | When |
|---|---|---|
| 400 | `validation-failed` | field errors (with `errors` map) |
| 400 | `invalid-url` | not absolute, bad scheme, userinfo, fragment, disallowed port, > 2048 chars |
| 400 | `ssrf-blocked` | host is `localhost`-like, an ambiguous numeric host, a blocked IP literal, or resolves only/partly to blocked addresses; `detail` names the reason code (e.g. `metadata`), never the resolved IPs |
| 400 | `invalid-payload` | body not JSON, depth > 64, `payload` not an object |
| 401 | `unauthenticated` | missing/malformed/unknown/revoked key (identical body) |
| 403 | `forbidden` | missing scope |
| 404 | `not-found` | unknown or deleted endpoint, message or delivery |
| 409 | `invalid-state` | replay of a delivery that is not `DeadLettered` |
| 409 | `limit-reached` | 100 endpoints already registered |
| 413 | `payload-too-large` | body > 256 KiB |
| 415 | `unsupported-media-type` | not `application/json` |
| 422 | `idempotency-key-reused` | same `Idempotency-Key`, different request body |
| 429 | `rate-limited` | |
| 500 | `internal` | `traceId` only |

## 3. Endpoints
| Method | Path | Scope | Request | Success | Errors |
|---|---|---|---|---|---|
| GET | `/health/live`, `/health/ready` | none | — | 200 / 503 | — |
| GET | `/openapi/v1.json` | none | — | 200 | — |
| POST | `/api/v1/endpoints` | admin | `EndpointCreate` | 201 `EndpointCreated` (includes `secret`, **only here**) + `Location` | 400, 401, 403, 409 |
| GET | `/api/v1/endpoints` | admin | `page`, `pageSize`; order `createdAt` asc | 200 `Page<Endpoint>` | 401, 403 |
| GET | `/api/v1/endpoints/{id}` | admin | — | 200 `Endpoint` | 401, 403, 404 |
| PATCH | `/api/v1/endpoints/{id}` | admin | `EndpointUpdate` (all fields optional; explicit `null` rejected) | 200 `Endpoint` | 400, 401, 403, 404 |
| DELETE | `/api/v1/endpoints/{id}` | admin | — | 204; pending/in-flight deliveries → `Cancelled` | 401, 403, 404 |
| POST | `/api/v1/endpoints/{id}/test` | admin | — | 202 `PublishResult` (event `hookbastion.ping`, delivered to this endpoint only, even if it does not subscribe to it) | 401, 403, 404 |
| GET | `/api/v1/endpoints/{id}/stats` | admin | reserved: counts per delivery status + `lastSuccessAt`; written **by the user by hand** in M4-05 | 200 `EndpointStats` | 401, 403, 404 |
| POST | `/api/v1/messages` | publish | `PublishRequest`; header `Idempotency-Key` optional (1–255 printable ASCII) | 202 `PublishResult` (new) or 200 `PublishResult` (idempotent repeat) | 400, 401, 403, 413, 415, 422, 429 |
| GET | `/api/v1/messages/{id}` | admin | — | 200 `Message` | 401, 403, 404 |
| GET | `/api/v1/deliveries` | admin | `status?` (repeatable), `endpointId?`, `page`, `pageSize`; order `createdAt` desc | 200 `Page<Delivery>` | 400, 401, 403 |
| GET | `/api/v1/deliveries/{id}` | admin | — | 200 `DeliveryDetail` | 401, 403, 404 |
| POST | `/api/v1/deliveries/{id}/replay` | admin | — | 202 `Delivery` | 401, 403, 404, 409 |

## 4. Schemas
```text
EndpointCreate  { url: string ≤2048, eventTypes: string[] 1..20 (each EventType or "*"), description?: string ≤200, enabled?: bool = true }
EndpointUpdate  { url?, eventTypes?, description?, enabled? }        // url change re-runs the SSRF checks; secret unchanged
Endpoint        { id, url, eventTypes, description?, enabled, createdAt, updatedAt }
EndpointCreated Endpoint + { secret: "whsec_<base64 of 32 bytes>" }
EndpointStats   { endpointId, pending, inFlight, succeeded, deadLettered, cancelled, lastSuccessAt? }   // M4-05
EventType       string /^[a-z0-9]+([._-][a-z0-9]+)*$/, ≤100 chars
PublishRequest  { eventType: EventType, payload: object }            // payload: any JSON object, depth ≤ 64
PublishResult   { messageId, deliveries: [{ id, endpointId }] }      // empty list if no subscriber
Message         { id, eventType, createdAt, idempotencyKey?, deliveries: Delivery[] }   // body not returned
DeliveryStatus  "Pending" | "InFlight" | "Succeeded" | "DeadLettered" | "Cancelled"
AttemptOutcome  "Success" | "HttpError" | "Timeout" | "NetworkError" | "SsrfBlocked" | "RedirectRejected"
Delivery        { id, messageId, endpointId, eventType, status, attemptCount, nextAttemptAt?, lastOutcome?, lastError?,
                  replayCount, createdAt, completedAt? }
DeliveryDetail  Delivery + { attempts: [{ attemptNo, startedAt, durationMs, outcome, httpStatus?, targetHost, targetPort,
                  resolvedIp?, redirectHops, responseSnippet?, error? }] }   // oldest first
```

## 5. Outgoing webhook (what subscribers receive)
```
POST <endpoint url>
Content-Type: application/json
User-Agent: hookbastion/<version>
webhook-id: <messageId>                 # same for every attempt and replay → dedupe key
webhook-timestamp: <unix seconds of this attempt>
webhook-signature: v1,<base64 HMAC-SHA256(secret_bytes, "<webhook-id>.<webhook-timestamp>.<raw body>")>

{"type":"<eventType>","timestamp":"<publishedAt ISO>","data":{...payload...}}
```
- Follows the Standard Webhooks v1 symmetric scheme; `secret_bytes` = base64-decode of the part after `whsec_`.
- Receivers should reject timestamps more than 5 minutes from their clock and compare signatures in constant time (DemoReceiver does both).
- Success = any 2xx within 10 s. Redirects: only 307/308, ≤ 3 hops, each re-checked (ARCHITECTURE §6).
- Event types published by hookbastion itself: `hookbastion.ping` (`data: { "endpointId": "…" }`).

## 6. Admin commands (`dotnet HookBastion.Web.dll <command>`)
| Command | Effect |
|---|---|
| `migrate` | apply migrations |
| `keys create --name <n> --scope publish\|admin[,…]` | prints the full key once |
| `keys list` | key IDs, names, scopes, dates; never secrets |
| `keys revoke <keyId>` | revoke |
Exit codes: 0 ok, 1 failure, 2 usage.

## 7. Known producers
| Producer | Event types | Schema owner |
|---|---|---|
| sarifdesk (optional) | `sarifdesk.findings.changed` | `~/Projects/DotNet/sarifdesk/docs/API_CONTRACTS.md` §6 |
