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
2. ~~`outbound.SalesOrders.CustomerId` is NOT NULL~~ decided 2026-12-10: one placeholder B2C customer per shop
   (`oms.Shops.DefaultCustomerId`, code `OMS-` + 16 hex of the shop id), created on first use by
   `IShopRepository.EnsureDefaultCustomerAsync`. Real buyers stay on `oms.ChannelOrders`, never in `master.Customers`.
3. `outbound.Cartons` allows one carton per pack task. Decided 2026-12-10: **later**. Drop `UX_Cartons_PackTask`
   together with a multi-carton pack screen; dropping it alone would change nothing (pack still writes one carton).
4. ~~Cancel after `Open`~~ decided 2026-12-10: `SalesOrderService.CancelAsync` now also cancels from `Picking`
   (cancels the open pick task and releases allocations in one transaction; nothing has moved yet).
   From `Picked` / `PartiallyPicked` / `Packed` / `Shipped` it refuses with a clear error: that needs a
   return-to-stock flow, to be built with OMS cancellation handling.
5. ~~Staging vs storage~~ decided 2026-12-10: no schema change. `master.Zones.Type` already separates them
   (`Receiving` / `Staging` vs `Storage` / `Picking`), as the mobile putaway queue does. Sellable "after received"
   counts stock in all zones; "after putaway" excludes `Receiving` and `Staging` zones.
6. `integration.OutboxEvents` and `billing.BillableActivities` writes at receive / pick / pack / ship / return.
   Decided 2026-12-10: **later**, with the slice that sends OMS orders into WMS, since nothing reads the events yet.
7. `master.Carriers.LogoUrl` for carrier logos in the UI (additive, not scripted). Later, with the carrier UI.

Also decided 2026-12-10: users with the ADMIN role get every action on every active function
(`PermissionRepository`), as migration 043 already assumed. Before this, functions added after 042
(`REPORTS.VIEW`, `OMS.*`) were hidden from ADMIN.

## Sending orders to the warehouse (built 2026-12-10)

`IOrderReleaseService` moves a `Received` channel order into WMS ("ส่งเข้าคลัง" in the panel, or bulk on selected rows):

- Lines are resolved through their SKU mapping (bundles exploded). Any unmapped line → hold `UnmappedSku`.
- Candidate warehouses: `oms.ShopWarehouses` of the shop, else `oms.OwnerWarehouseSettings`, else every active warehouse.
- Free stock per warehouse = what WMS allocation could take (OnHand − Allocated, same rule as `GetAllocationCandidatesAsync`)
  minus OMS quantities already sent there and not yet allocated or picked. Routing for one Owner is serialised with an app lock.
- First warehouse in priority order that has everything → one fulfilment order. Otherwise: `AutoSplit` (shop setting,
  else `oms.OwnerSettings`, default `HoldForDecision`) splits by priority, COD on the first parcel; split not allowed →
  `SplitNotAllowed`; short everywhere → `InsufficientStock`; else `AwaitingSplitDecision`. Off-platform shops always accept splits.
- Each fulfilment order becomes one `Open` sales order through `ISalesOrderService` (header customer = the shop's placeholder,
  `ShipByDeadline` copied). Order status: `Received → Routed → InFulfillment`, all in one transaction.
- Back from WMS: recurring Hangfire job `oms-wms-status-sync` (every minute) copies sales order status to fulfilment orders and
  moves channel orders to `PartiallyShipped` / `Shipped`. It stands in for outbox events (C3e).

Not yet: OMS-side decision screen for split holds (today: change the setting and release again), two-step cancel with WMS,
allocation started automatically, non-OMS sales orders counted in free stock.

## SKU mapping (built 2026-12-10)

Screen `/Oms/Skus` ("จับคู่ SKU", permission `OMS.SKU_MAPPING`, migration `_022`; MANAGER gets view/add/edit):

- Lists the Owner's channel items (`oms.ChannelItems`) by mapping status, shop and search. Items that hold orders come first,
  with the count of waiting orders.
- **Single**: 1 unit sold = N of one product in one UOM (packs: "PACK-6" = 6 EA, or 1 BOX). **Bundle**: a list of
  components with quantity and a gift flag (at least one non-gift; no duplicate product + UOM; every product must be the Owner's).
- Saving never edits a mapping in place: the current one is closed (`Superseded`, `EffectiveTo`) and a new one inserted, so
  orders that already pinned the old `SkuMappingId` keep their meaning. The panel shows the history.
- After a save, orders that were `OnHold` only because of `UnmappedSku` and whose lines now all map have the mapping pinned on
  their lines, the hold closed (`Mapped`) and go back to `Received`. Other open holds stay.
- "ไม่ต้องจับคู่" (Ignored) turns the mapping off; refused while orders wait on the item.
- "จับคู่อัตโนมัติจาก SKU": unmapped items whose seller SKU is exactly one of the Owner's product codes / Owner SKUs / barcodes
  → Single, base UOM, qty 1, `MatchMethod = AutoSku`.
- **Owner-defined pack / bundle SKUs**: created on the Owner's MANUAL shop (`ExternalItemId = SKU`, variation `''`). The order
  form search lists them after products, and the order form and Excel import accept the SKU like a product code (a product code,
  Owner SKU or barcode always wins). The order line points at that item + its mapping; release to WMS explodes bundles.

Not yet: platform item sync (fills the "รอจับคู่" queue from Shopee / Lazada / TikTok), suggestions by name, mapping by Excel,
Owner-side mapping (`MappedBySide = Owner`), pack configs (`PackConfigId`), and an Excel import row with an unknown SKU still
fails the row instead of creating an unmapped item.

## Still to verify outside the code

- Platform terms for third-party apps; multi-parcel support per platform; Lazada and TikTok buyer-invoice APIs in Thailand.
- Field-by-field check of Lazada and TikTok Shop order payloads (only Shopee was checked; `PlatformDataJson` is the net).
- Which Thai carriers can remit COD directly to the Owner; tax and accounting review of buyer documents and COD holding.
