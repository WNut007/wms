# ADR-022: Public Integration API (api.shipcodehub.com)

**Status**: Accepted
**Date**: 2026-12-16
**Decided by**: Nut007 (product owner)
**Design doc**: https://claude.ai/artifact/J3RJbosg9YXosRtGhY9JTj (Thai, full endpoint/event/table detail)
**Mockups**: project files `mockups/public-api/` (API clients & keys, webhooks, delivery log)

> Numbering note: the design discussion called this "ADR-015", but ADR-015 is already
> `ADR-015_Land_Expand_GTM_Strategy.md` and ADR-021 is reserved by the Control Room
> branch, so this record is ADR-022.

---

## Context

Customers (3PL storers), their ERPs and external OMS platforms need to push work into
the warehouse and get confirmations back without a person keying it:

- In: products + barcodes + Pack Keys, ASNs (many POs per ASN), outbound orders,
  cancels/holds, stock adjustments, inter-warehouse transfers, stock queries.
- Out: received, allocated, short, picked, packed, shipped, cancel result, adjustment
  applied, transfer dispatched/received, balance changed.
- "Custom": per-Storer custom fields and per-customer payload mapping.

Today the only machine interface is the OMS-side External WMS API
(`/api/oms/v1/{tenantCode}`, `oms.ExternalWmsOutbox`), which is the reverse
direction (our OMS → someone else's WMS). There is no WMS-side public API, and
`integration.OutboxEvents` (OMS schema Part C3e) was planned but never built.

The owner also wants the same host to serve every Ship Code product
(WMS, OMS, QMS, TMS, later ones), not one domain per product.

## Decision

### 1. One host, product prefix, versioned paths

| Purpose | URL |
|---|---|
| WMS API | `https://api.shipcodehub.com/wms/v1/...` |
| Other products | `/oms/v1`, `/qms/v1`, `/tms/v1` on the same host |
| Docs (OpenAPI + guides) | `https://api.shipcodehub.com/docs` |
| Sandbox | `https://sandbox-api.shipcodehub.com/{product}/v1/...` |
| Staff UI | `https://app.shipcodehub.com` |

- Breaking changes ship as `/v2` beside `/v1`; `/v1` is supported 12 months after
  v2 GA, announced with `Deprecation` + `Sunset` headers. Additive changes (new
  optional fields, new event types) stay in v1. Clients must ignore unknown fields.
- Webhook payload version is pinned per subscription, independent of the URL version.

### 2. Separate host process, shared business rules

New projects:

- **WMS.Api** — ASP.NET Core minimal/controller API. Auth, scopes, rate limit,
  idempotency, request inbox, OpenAPI. No cookies, no Razor. Own IIS site + app pool.
- **WMS.Contracts** — v1 request/response/event DTOs only (no logic). Shared by
  WMS.Api, our OMS client and future SDKs.
- **WMS.Integration** — inbox processor, transactional outbox, webhook sender,
  HMAC signing, URL safety, custom fields, payload mapping.
- **WMS.Worker** (later phase) — moves the Hangfire server out of WMS.Web.

WMS.Api and the Hangfire jobs call the existing WMS.BLL services (SalesOrder,
ASN, Adjustment, Transfer, Allocation...). Business rules live in one place; the
API never writes tables the screens don't also write through the same services.

The product router on the shared host is path-based; when OMS/QMS/TMS get their own
API projects, a reverse proxy (IIS ARR / YARP) maps `/{product}/` to each process.
Until then WMS.Api serves `/wms/v1` only.

### 3. Auth: one key, many products

- Key format `sk_live_<keyId 12>_<secret 32>` / `sk_test_` for sandbox, sent only as
  `Authorization: Bearer`. (Design doc draft said `wk_`; renamed to `sk_` = Ship Code
  key, since one key spans products.)
- Stored as SHA-256(secret) + last 4 chars; shown once. `master.ApiKeys(KeyId)` →
  TenantId, cached 60 s. Two live keys per client for zero-downtime rotation.
- An **API client** belongs to one tenant, is limited to a list of Storers
  (`master.Owners`), and holds product-prefixed scopes:
  `wms:products:read|write`, `wms:inbound:read|write`, `wms:outbound:read|write`,
  `wms:inventory:read|adjust|transfer`, `wms:events:read`; later `oms:*`, `qms:*`, `tms:*`.
- A product's endpoints also require the tenant to own that module
  (`Tenants.ModuleWms` etc., existing licensing gate).
- Every query is filtered by the client's OwnerIds; another Storer's ref returns 404.
- Optional IP allowlist and key expiry. OAuth2 client-credentials later, same scopes.
- Default limits: 600 requests/min per client, 500 items per batch, 5 MB body → `429` + `Retry-After`.

### 4. Request semantics

- Documents are addressed by the customer's `ref`, unique per (Owner, EntityType).
  Unique index `integration.ExternalRefs (OwnerId, EntityType, Ref)` → `409 duplicate_ref`.
- `Idempotency-Key` header kept 24 h per client; same key + different body → `409`.
- Batches (≤500) are stored in the inbox and processed by Hangfire → `202` with a
  request id; per-item results at `GET /wms/v1/requests/{id}` and via webhook.
- A single-item write may send `Prefer: wait=10`: the API waits up to 10 s for the
  job and answers `201` with the result, else falls back to `202`.
- Errors are RFC 9457 `application/problem+json` with stable `code` values.
- JSON camelCase, UTC ISO-8601, cursor paging (`limit` ≤ 500).
- Adjustments arriving by API go through the ADR-013 approval workflow; never auto-applied.
- Transfers keep OwnerId on every line (ADR-012).

### 5. Inbox, transactional outbox, webhooks (Hangfire)

- Inbox: `integration.ApiRequests` + `ApiRequestItems`; job `ProcessApiRequest`
  on queue `api-in`, ≤100 items per transaction, ≤2 concurrent requests per client.
- Outbox: services raise events through `IIntegrationEvents.Raise(...)`, which inserts
  `integration.OutboxEvents` **inside the same TransactionScope** as the business
  write — for screen actions too, so API clients see work done by staff. After commit
  a `FanOutOutbox` job is enqueued; a 1-minute recurring sweep catches misses.
- Delivery: `integration.WebhookDeliveries` per subscription; job `DeliverWebhooks`
  on queue `webhook-out`. Envelope `{id, type, version, occurredAt, owner, resource
  {type, ref, wmsNumber, seq}, data, custom}`. Headers `Shipcode-Event`,
  `Shipcode-Delivery`, `Shipcode-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, "{t}.{body}")>`
  (same scheme as the OMS external-WMS webhook). 2xx within 10 s = success.
  At-least-once, ordered per document via `seq`. Retries 1, 5, 15, 30 min, then
  1, 2, 4, 8 h, then `GaveUp` (manual resend in UI). Destination failing 3 days →
  paused + email. HTTPS only, no redirects, no private/loopback IPs.
- Pull alternative: `GET /wms/v1/events?after=<cursor>`.
- Hangfire queues: `api-in` (4 workers), `webhook-out` (8), `api-export` (2), `default`.

### 6. Logs and retention

- `integration.PublicApiCallLog` and request/response payloads: 30 days in the tenant DB
  (compressed), then archived to file storage (see file-storage design); retention
  can be set per Storer. PII fields masked in the UI unless the user holds
  `INTEGRATION.PAYLOAD_VIEW`.

### 7. Sandbox (phase 1)

`sk_test_` keys resolve to a separate sandbox tenant DB per real tenant
(`WMS_Tenant_<code>_Sandbox`), served at `sandbox-api.shipcodehub.com`. Same code,
same migrations; webhooks fire to the client's test URLs. Sandbox data can be reset
from the UI.

Phase 1 as built: the sandbox DB is `<tenant DB>_Sandbox`, created by
`WMS.Migrate create-sandbox --tenant=CODE [--reset]` (runs the tenant migrations, then on a new DB
copies the master + security schemas with the same Ids); `up tenants` also migrates any existing
sandbox DB. The control plane (API clients, Storer grants, call log) always lives in the live tenant
DB, so one clients screen covers both environments. API writes in either DB are audited with source
`Api`, user name `API:<client code>`, CreatedBy NULL.

Table names: the `integration` schema already held the OMS-side `ApiClients` / `ApiCallLog`
(external WMS direction), so the public API uses `integration.PublicApiClients`,
`integration.PublicApiClientOwners` and `integration.PublicApiCallLog`; keys are in
`master.ApiKeys` (one lookup by KeyId resolves the tenant).

### 8. Custom fields and mapping (phase 4)

- `integration.CustomFieldDefs (OwnerId, EntityType, Code)` + values stored as JSON
  per entity; exposed as `custom: {}` on payloads and events.
- `integration.PayloadMappings (OwnerId, Code, Version)`: declarative field map +
  transforms, used inbound at `POST /wms/v1/x/{mappingCode}/...` and outbound per
  webhook subscription. No customer-supplied code is executed.

### 9. Tables and indexes

Listed with their query-driven indexes in the design doc section
"ตารางฐานข้อมูล + index ที่จูนตาม query จริง". Each migration that creates them must
carry those indexes (filtered indexes for Pending/Queued work, INCLUDE columns for
list screens).

### 10. Phases

1. Foundation: projects, `master.ApiKeys`, integration tables for clients/keys/log,
   API clients & keys screen, `GET /ping`, reference data, products upsert/read,
   inventory balances read, OpenAPI docs, sandbox.
2. Inbound ASN + outbound orders, inbox/outbox/webhooks, delivery log screen, `/events`.
3. Inventory adjustments, transfers, movements, snapshots.
4. Custom fields + payload mapping.
5. Our OMS talks to WMS through the same contracts (`IWarehouseClient`: in-process for
   same tenant, HTTP otherwise); migrate `oms.ExternalWmsOutbox` onto `integration.*`.
6. WMS.Worker, OAuth2, SDKs.

## Alternatives considered

- **Endpoints inside WMS.Web** (`/api/v1`): rejected. Couples API scaling, deploys and
  outages to the staff UI, and mixes cookie and key auth in one pipeline.
- **One domain per product** (`api-wms.`, `api-oms.`): rejected by owner; one host with
  a product prefix lets one customer key and one docs site cover everything.
- **Tenant code in the URL** (`/{tenantCode}/v1`, as the OMS external API does):
  rejected; the key already identifies the tenant and the URL stays stable.
- **Synchronous processing of every call**: rejected for batches (timeouts, partial
  failure); kept as an opt-in for single items via `Prefer: wait`.
- **Raising webhooks directly from services**: rejected; a crash between commit and
  send loses events. The outbox row commits with the business change.
- **Message broker (RabbitMQ/Azure Service Bus)**: deferred; Hangfire is already in the
  stack and SQL-backed, enough for 5,000+ orders/day. Revisit with WMS.Worker scale-out.

## Consequences

- Two new deployables per environment (api + sandbox-api sites); WMS.Web and WMS.Api
  must share the DataProtection key ring to decrypt webhook secrets.
- Every BLL write that should notify integrations must call `IIntegrationEvents.Raise`
  inside its transaction; services touched in phase 2/3 get this added.
- Sandbox doubles tenant DB count; provisioning and the migration fan-out must
  include sandbox DBs.
- CLAUDE.md "public-API writes pass CreatedBy = NULL" rule applies: API actions are
  audited as `API:<client code>` with the call in `integration.PublicApiCallLog`, not a fabricated user Guid.
