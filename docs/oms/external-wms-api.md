# External WMS API (OMS-only plans)

A tenant whose plan has OMS but not our WMS fulfils orders in its own warehouse system. OMS captures,
checks and routes the order, then hands each part (fulfilment order, `FO-…`) to that system over this API.
The tenant can also use it on an OMS + WMS plan for a warehouse that our WMS does not run.

Set up in OMS → **คลังภายนอก (API)** (`/Oms/ExternalWms`, permission `OMS.EXTERNAL_WMS`):
a connection = a name, an API key, an optional webhook URL, and the warehouses it runs with the code
each one has in the customer's system. A warehouse belongs to one connection only.

## Basics

- Base URL: `{Oms:PublicBaseUrl}/api/oms/v1/{tenantCode}` (shown on the connection page).
- Auth: `Authorization: Bearer oxw_…` or `X-Api-Key: oxw_…`. The key is shown once; we keep only a
  SHA-256 hash and its last 4 characters. "ออก API key ใหม่" replaces it at once.
- JSON, camelCase, times in UTC (ISO 8601). Null fields are left out.
- Errors: `{ "error": "<code>", "message": "…" }` with 400 (`invalid_body`, `invalid_status`,
  `invalid_result`, `unknown_warehouse`), 401 (`unauthorized`), 404 (`not_found`),
  409 (`cancelled`, `cancel_requested`, `no_cancel_request`, `conflict`).
- Every call is logged on the connection page (about the last 2000 calls are kept).

## Orders

| Call | What it does |
|---|---|
| `GET /ping` | Checks the key. `{ ok, connection }` |
| `GET /orders?limit=50` | Parts not yet acknowledged (max 100 per call) |
| `GET /orders/{FO-number}` | One part, any status |
| `POST /orders/{FO-number}/ack` | "We have it". Body optional: `{ "externalReference": "SO-123" }`. Safe to repeat. 409 `cancelled` if it was cancelled before you took it |
| `POST /orders/{FO-number}/status` | `{ "status": "Picking", "carrier": "Kerry", "trackingNumber": "KE1", "at": "…" }` |

An order: `fulfillmentNumber, status, warehouse { code, omsCode }, owner, channel, orderNumber,
orderedAt, shipBy, deliveryMethod, platformCarrier, cod { amount, currency }, recipient { name, phone,
address, subDistrict, district, province, postalCode, country }, note, lines [{ lineNumber, sku, name,
uom, quantity }], acknowledgedAt, externalReference, cancelRequestedAt`.

Statuses you can report, in order: `Allocated, Picking, Packed, ReadyToShip, Shipped, Delivered`.
They only move forward (a lower one is ignored, `changed: false`). Reporting the same status again with a
new carrier or tracking number updates them. Reporting a status acknowledges the part if you had not.
`Shipped` / `Delivered` move the channel order on, so the marketplace sees it shipped.

## Cancels

When a buyer cancels, a part you have **not** acknowledged is stopped at once (a later ack gets 409).
A part you have acknowledged waits for your answer:

- `GET /cancel-requests?limit=50` lists them (also sent as a webhook, below).
- `POST /orders/{FO-number}/cancel-result` with `{ "result": "Stopped" | "ReturnedToStock" | "Refused" | "AlreadyShipped" }`.
  `Stopped` / `ReturnedToStock` cancel the part; `Refused` keeps it going; `AlreadyShipped` marks it shipped.
- Reporting `Shipped` / `Delivered` on a waiting part counts as `AlreadyShipped`. Any other status gets 409
  `cancel_requested` until you answer.

## Stock

`PUT /stock` (max 5000 items, 2 MB):

```json
{ "warehouse": "BKK-1", "full": false,
  "items": [ { "owner": "OWN01", "sku": "TEST-001", "uom": "PCS", "available": 12 } ] }
```

`warehouse` is your code for the warehouse; `owner` is the OMS owner code; `uom` defaults to the
product's base unit. With `full: true` every item you did not send for that warehouse becomes 0.
Answer: `{ saved, zeroed, rejected: [{ index, reason }] }`; unknown warehouse is 400.

OMS routes orders on this number: available = what you last reported, minus our parts you have not
acknowledged yet, minus parts you acknowledged after that report.

## Webhooks (optional)

With a webhook URL, OMS POSTs each event instead of waiting for you to poll:

```
POST {your url}
X-Oms-Event: order.created | order.cancel_requested
X-Oms-Delivery: 123
X-Oms-Signature: t=1765360000,v1=<hex HMAC-SHA256(secret, "{t}.{raw body}")>

{ "id": 123, "type": "order.created", "occurredAt": "…", "order": { … } }
```

- Check the signature with the `whsec_…` secret (shown once) and reject old `t` values (e.g. > 5 minutes).
- Answer 2xx. Anything else is retried with back-off (1, 2, 4 … up to 60 minutes between tries, 15 tries), then given up;
  the connection page lists deliveries and can send one again. The same event may arrive twice: use `id`.
- Polling still works with a webhook, so missing a delivery loses nothing.
- URLs must be https, without user info; private, loopback and link-local addresses are refused and
  redirects are not followed (`Oms:ExternalWms:AllowHttpWebhooks` / `AllowPrivateWebhookAddresses`
  relax this for local testing only).

## Example

```bash
B=https://oms.example.com/api/oms/v1/demo; K=oxw_…
curl -H "Authorization: Bearer $K" "$B/orders?limit=20"
curl -X POST -H "Authorization: Bearer $K" -H "Content-Type: application/json" \
     -d '{"externalReference":"SO-998"}' "$B/orders/FO-20261210-0001/ack"
curl -X POST -H "Authorization: Bearer $K" -H "Content-Type: application/json" \
     -d '{"status":"Shipped","carrier":"Kerry","trackingNumber":"KE123"}' "$B/orders/FO-20261210-0001/status"
```
