# OMS module: foundation branch

Status on 2026-12-10: **schema migrations and design documents only. No application code yet.**

Verified on 2026-12-10 (CC_PROMPT Part 1), with no change needed to any migration or to the SQL:

- `dotnet build WMS.sln` succeeds with .NET SDK 10.0.405. With SDK 8.0.x, `WMS.Web` fails on `@@change` /
  `@@submit` attributes in existing views (RZ1030); that is the same on `main` and unrelated to OMS.
- On SQL Server 2022 (container), a scratch tenant DB built from `main` migrations, then all 18 OMS migrations
  up, all 18 `Down()` in reverse, then up again: clean every time. After the down pass, columns, indexes, FKs and
  CHECKs match a DB built from `main` only, object for object.
- `OMS_Schema_v1.2.sql` Part A+B run with `sqlcmd -I` on a `main`-only scratch DB produces exactly the same
  columns, defaults, indexes (keys, INCLUDEs, filters, compression), FKs, CHECKs and channel seed as the
  migrations. Part C also runs clean on a scratch DB (not part of the migrations, still needs a decision).
- Tests: 378 unit tests pass. Integration tests target `net8.0-windows` and need the WindowsDesktop runtime,
  so they cannot run on Linux; run them on Windows. The branch adds no code they exercise.

## What is here

| Path | What |
|---|---|
| `tools/WMS.Migrate/Migrations/Tenant/Migration_20261210_001..018_*.cs` | 18 tenant migrations: 7 schemas, 86 tables, channel seed |
| `docs/oms/OMS_Schema_v1.2.sql` | The reviewed T-SQL the migrations were generated from (plus section 13, bulk Excel jobs) |
| `docs/oms/UI_STANDARDS.md` | UI rules agreed on the mockups |
| `docs/oms/CC_PROMPT.md` | Prompt for Claude Code to verify this branch and build the first vertical slice |

The migrations use `Execute.Sql` with the script text instead of the fluent builder. That is deliberate: the script is
the reviewed artefact, and most of it (CHECKs, filtered and INCLUDE indexes, named defaults) has no fluent form.
The SQL was first parse-checked with sqlglot, then run on SQL Server 2022 (see Status above).

## Design decisions (agreed)

- **Shape**: modular monolith. OMS lives in this solution and the tenant database. OMS creates sales orders through the
  WMS service only; WMS reports back through `integration.OutboxEvents` written in the same transaction.
- **Tenancy**: tenant database = 3PL operator. `master.Owners` = the 3PL's client. A shop belongs to one Owner.
  Every OMS table carries `OwnerId`.
- **Orders**: `oms.ChannelOrders` -> `oms.FulfillmentOrders` (one per warehouse) -> `outbound.SalesOrders` (1:1).
  Two-step cancel. Incomplete stock: `AutoSplit` or `HoldForDecision` per Owner, shop can override.
  Platform, manual, file import and Owner API are all channel adapters.
- **SKU mapping**: by platform item id + variation id, effective-dated, bundles exploded to components.
- **Stock sync**: outbound only. sellable = on-hand(sellable) - allocated - unallocated orders - buffer.
  Modes Shared / Percentage / Fixed. Buffers at Owner -> Shop -> Product. Lazada blackout windows block
  price / stock / listing calls only, not order calls.
- **Shipping**: platform orders take label and tracking from the platform; off-platform orders go through a carrier
  adapter. COD in phase 1, with remittance preferably direct to the Owner.
- **Returns**: RTS, buyer return, cancel after ship, refund only. Unmatched receipts allowed. Grades and original lot kept.
- **3PL billing**: activities are facts, rate cards price them. Tiered per order as a flat band. Per-parcel surcharges.
- **Buyer tax documents**: Owner is the legal issuer; per-Owner sequences; QR request for a full tax invoice.
- **Integration**: receive fast and process later (`InboundMessages` with a dedup key), `OutboundJobs` with retry and
  backoff, per-shop rate limiting. Hangfire (already in the repo) as scheduler and worker, in a process separate from IIS.
- **AI**: slip and order verification by rules; chat core tables in schema `ai`, meant to be reused by later projects.

## Not done, and needs a decision first

These touch tables that are already shipped, so they are **not** in the migrations:

1. ~~`outbound.SalesOrders.ShipByDeadline` and `outbound.Shipments.CarrierId`~~ decided 2026-12-10: migrated in `Migration_20261210_019` (additive, nullable, nothing reads them yet).
2. `outbound.SalesOrders.CustomerId` is NOT NULL. Marketplace buyers should not become `master.Customers` rows.
   Proposal: one placeholder customer per shop (`oms.Shops.DefaultCustomerId`).
3. `outbound.Cartons` allows one carton per pack task. Multi-parcel orders need many.
4. Sales orders need a cancel path after `Open`, releasing allocations.
5. Staging vs storage locations must be distinguishable to compute sellable stock "after received" vs "after putaway".
6. WMS services must write `integration.OutboxEvents` and `billing.BillableActivities` at receive / pick / pack / ship / return.
7. `master.Carriers.LogoUrl` for carrier logos in the UI (additive, not scripted).

## Still to verify outside the code

- Platform terms for third-party apps; multi-parcel support per platform; Lazada and TikTok buyer-invoice APIs in Thailand.
- Field-by-field check of Lazada and TikTok Shop order payloads (only Shopee was checked; `PlatformDataJson` is the net).
- Which Thai carriers can remit COD directly to the Owner; tax and accounting review of buyer documents and COD holding.
