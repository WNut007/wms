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

Not yet: non-OMS sales orders counted in free stock. Split decision, two-step cancel and automatic allocation: see below.

## Stock holds, two-step cancel, automatic allocation (built 2026-12-10, migration _031)

- **Stock holds** (`InsufficientStock`, `AwaitingSplitDecision`, `SplitNotAllowed`): the order panel loads
  `/Oms/Orders/Routing/{id}`, a matrix of lines × warehouses with free stock, and the split plan when one exists.
  "แยกส่ง N พัสดุ" resolves the hold as `Split` and releases with AutoSplit; "ลองส่งอีกครั้ง" re-plans. The order
  goes OnHold → Routed in one step (no stop at Received) inside one transaction scope.
- **Retry job**: the minutely `oms-wms-status-sync` job re-plans orders whose only open holds are stock holds and
  that have not been checked for 10 minutes; it releases them when stock is there, otherwise refreshes the hold.
- **Settings** `/Oms/Orders/Dispatch` (OMS.ORDERS, Edit to change): per Owner the mode when no single warehouse
  has everything (hold / auto split) and `AutoAllocate` (default on); per shop the mode override and "shop
  accepts split shipments".
- **Automatic allocation**: after a release commits, each sales order is allocated (FIFO strategy via
  `IAllocationService`). Best effort: a failure leaves the SO `Open`/`Allocating` and the job retries.
- **Two-step cancel**: cancelling an order in the warehouse marks every part `CancelRequested`, then per part:
  not picked → the SO is cancelled (`Stopped`); shipped → `AlreadyShipped`; picked/packed → waits for a person
  on the panel: "คืนของเข้าที่แล้วยกเลิก" (`ReturnedToStock`: goods back to the original stock rows with a
  `Return` movement, reference `SalesOrderCancel`) or "ยกเลิกไม่ทัน ส่งต่อ" (`Refused`). When nothing waits the
  order becomes `Cancelled` (all stopped) or goes back to `InFulfillment`.
- WMS fix found by these tests: `outbound.OrderAllocations` has no `Version` column but the repository selected
  and updated it, so pick generation and SO cancel after allocation failed on a real database.
- Not yet: picking up shipped-part results into a refund flow; the panel only offers return/refuse to OMS users
  with OMS.ORDERS Approve.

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

Not yet: full platform catalogue sync (items now arrive with orders; a catalogue pull would fill the "รอจับคู่" queue from Shopee / Lazada / TikTok), suggestions by name, mapping by Excel,
Owner-side mapping (`MappedBySide = Owner`), pack configs (`PackConfigId`), and an Excel import row with an unknown SKU still
fails the row instead of creating an unmapped item.

## Marketplace connectors: Shopee, Lazada, TikTok Shop (built 2026-12-10, no live keys yet)

Sold to 3PLs and brands as an OMS↔WMS interface, so **each tenant brings its own developer app** per platform. Nothing
uses a shared key. Built and tested against fake platforms only; the first real run needs sandbox keys (see the list below).

Screens (migration `_023`):
- `/Oms/Apps` "ตั้งค่า key แพลตฟอร์ม" (`OMS.PLATFORM_APPS`, ADMIN only): Partner ID / App Key, secret, optional webhook
  secret, TikTok Service ID, Sandbox or Production, advanced base URL and rate limit. Shows the Redirect URL and Push URL to
  paste into the platform console. Secrets are encrypted with ASP.NET Data Protection (`ISecretProtector`), never shown back
  and never logged.
- `/Oms/Shops` "ร้านค้า" (`OMS.SHOPS`; MANAGER view/add/edit): connect a shop for the Owner in the top bar (OAuth, state
  signed for 15 minutes and tied to tenant + Owner + user), list with sync status, sync now, pause / resume, disconnect
  (wipes tokens). One shop can belong to one Owner only.
- Order panel: parcels with tracking, status and the platform label PDF (`/Oms/Shops/Label/{parcelId}`).

How orders flow:
- Push: `POST /hooks/oms/{shopee|lazada|tiktok}/{tenantCode}` (anonymous; signature checked with the tenant's own secret;
  401 on a bad signature). Store fast in `integration.InboundMessages` (dedup key), process later.
- Job `oms-platform-sync` every minute per tenant: refresh tokens 30 min before expiry, poll each shop every 5 minutes
  (10-minute overlap, 3-day lookback on the first poll), process the inbox, queue and run label / ship-confirm jobs.
  Job `oms-platform-tracking` every 30 minutes.
- Ingest: only paid / to-ship orders are created (unpaid is skipped until it is paid). Items are upserted into
  `oms.ChannelItems`; an item whose seller SKU matches an Owner product code / SKU / barcode is auto-mapped, anything else
  holds the order on `UnmappedSku` (the SKU page frees it). Fully mapped orders are sent to WMS automatically. Platform
  cancel → Cancelled, or CancelRequested once the warehouse has it. Older snapshots never overwrite newer ones.
- Labels: once the order has a WMS sales order, a `RequestLabel` job arranges platform logistics (pickup, else drop-off),
  stores the parcel + tracking, then the label PDF (`documents.Files`, category `Label`). After WMS ships, `ConfirmShipment`
  (Lazada ready-to-ship; Shopee / TikTok need nothing) and tracking polling take over.
- Failures: transient → retry with backoff; auth → slow retry and the shop shows "ต้องเชื่อมต่อใหม่"; permanent → dead letter
  and the parcel shows the label failure. Every call is written to `integration.ApiCallLog` (no payloads, no tokens).

Deployment settings:
- `DataProtection:KeysPath` — **required in production**: a folder kept across restarts and shared by all web servers.
  Losing it means every tenant must re-enter keys and reconnect shops.
- `Oms:PublicBaseUrl` — the public https address (e.g. `https://wms.example.com`) when running behind a proxy, so the
  Redirect / Push URLs and Shopee's signed URL match.

To check with the sandbox when keys arrive (marked "to verify" in the adapters):
- Lazada push signature (we use HMAC-SHA256(app secret, app key + body)) and the `/order/fulfill/pack` request shape.
- TikTok webhook types besides 1 and 11, and the package / ship flow for drop-off.
- Shopee `ship_order` pickup vs drop-off parameters and the shipping document polling time.
- Real payloads for address fields (province / district / sub-district) on all three.

## Stock push to Shopee, Lazada, TikTok Shop (built 2026-12-10, no live keys yet)

Screen `/Oms/Stock` "สต็อกบนแพลตฟอร์ม" (`OMS.STOCK_SYNC`, migration `_024`; MANAGER view/add/edit):
- Per shop: stock push on/off (**new shops start off**), Shared or Percentage split, pull listings, push now.
- Owner buffer: fixed qty, %, extra % in the 30 minutes before a platform blackout, minimum shelf life to sell.
- Grid of every listing: our quantity, what the platform last reported, last push result, per-item on/off, push log.

How the number is worked out (`StockSyncCalculator` / `StockSyncRepository.GetSellableAsync`):
- free = on hand − allocated in the shop's candidate warehouses (same rule as order routing), only zones allowed by the
  Owner's sellable stage, never Quarantine / Returns, lots with enough shelf life; minus warehouse demand not yet allocated
  and channel orders not yet sent to the warehouse.
- minus the most specific buffer rule (shop+product > product > shop > Owner default), then the shop split
  (a per-product `ShopStockAllocations` row overrides it). Bundles = the smallest component allowance.
- Pushed only when the value changed, the last push failed, or 24 hours passed. Failed / blocked items wait 5 minutes.
  During a platform blackout nothing is pushed; it catches up right after.
- Runs inside `oms-platform-sync` (every minute). Listings are pulled every 6 hours and auto-mapped by seller SKU.

Not built yet: screens for per-shop / per-product buffer rules and fixed allocations (the tables and engine support them).

To check with the sandbox: Shopee `update_stock` / `get_model_list`, Lazada `product/stock/sellable/update` payload,
TikTok `products/search` and inventory `warehouse_id` for multi-warehouse sellers.

## Carriers and COD for off-platform orders

Orders keyed in the OMS or imported from Excel with delivery method "Carrier" are booked with a
carrier once WMS has accepted them (job `RequestCarrierLabel`, inside the `oms-platform-sync` run).
Marketplace orders are not touched: they use `PlatformLogistics`.

- **Accounts** (`/Oms/Carriers`, perm `OMS.CARRIERS`; MANAGER view, ADMIN edit). An account belongs
  to one Owner or is shared by all Owners of the tenant (e.g. the 3PL's own Flash account). API keys
  are typed as `name=value` lines and stored encrypted (ISecretProtector); they are never shown again.
  COD needs the account's COD switch and who the carrier pays (Owner directly, or the 3PL).
- **Selection** (`CarrierSelector`): the Owner's rules, then shared rules, by priority; conditions are
  province (prefix match), postal-code range, weight range (upper bound exclusive, needs a known
  weight) and COD / not COD. No match: the Owner's default account, then the shared default.
  A COD parcel only goes to a COD account. No usable account: the job retries slowly and the order waits.
- **Carriers without an API** (all of them today, including the seeded `OWN` "ส่งเอง / ขนส่งอื่น"):
  the parcel is ready at once, `/Oms/Parcels/{id}/Label` prints our own 100×150 mm label, and the
  operator keys the tracking number and the result (handed over / in transit / delivered / returned /
  lost) from the order panel or the COD page. Shipping in WMS moves the parcel to handed over.
  A real carrier API is an `ICarrierAdapter` (book + tracking); register it in DI and that carrier
  books and tracks by itself. Flash / Kerry / J&T / Thailand Post adapters come with their keys.
- **COD** (`/Oms/Cod`, perm `OMS.COD`): a COD parcel gets a `shipping.CodCollections` row:
  Pending → Collected (parcel delivered) → Remitted when the carrier statement is imported and the
  amount matches; Disputed when it differs; NotCollected when the parcel is returned, lost or
  cancelled. Statements are .xlsx or .csv with a tracking column and an amount column (found by
  header name, else columns A and B); one import per account + statement reference. Lines that
  match nothing are kept as `NotFound` for follow-up.
- **Owner COD payouts** (`/Oms/Cod/Payouts`, migration _034): COD that a carrier paid to the 3PL (account
  "carrier pays the 3PL", collection Remitted) is passed on to the Owner. Pick a cut-off date (the carrier's
  transfer date), optional deduction with a note, then a draft payout `CODP-yyyyMM-nnnn` claims those parcels in
  one transaction (a parcel sits on one live payout only). Draft → Approved → Paid (date + transfer reference);
  Draft / Approved → Void (reason) puts the parcels back for the next payout. Disputed amounts wait until fixed.
  Statement page (print with every line, lines paged on the server on screen) and Excel export.
  Rights: create = OMS.COD Edit; approve / paid / void = OMS.COD Approve (ADMIN by default).
- Not done yet: carrier pickup / manifest; offsetting a payout against open 3PL invoices automatically
  (today the deduction is typed by hand).

## Returns (built 2026-12-10)

Screen `/Oms/Returns` (permission `OMS.RETURNS`, migration `_026`). Two ways a return starts:

- **Parcel returned to sender (RTS).** When a parcel's status becomes `Returning` or `ReturnedToSender`
  (carrier update, platform tracking, or the operator), the `oms-platform-sync` job opens one return
  per parcel (`RT-<parcel number>`, InTransit) with the parcel's lines. A unique index stops a second
  open return for the same parcel.
- **Buyer return.** "รับคืนสินค้า" on the order panel opens a return for everything shipped on the
  order. The order moves to `ReturnRequested`; cancelling the return puts it back to Shipped/Delivered.

Receiving: scan the return tracking, parcel tracking, return number or order number. For each line the
receiver enters the quantity, the condition and the location:

| Condition | Disposition | Allowed zones |
|---|---|---|
| Sellable | Restock | Storage, Picking (sellable stock) |
| Repack | RepackArea | Returns, Quarantine, Packing |
| Damaged | DamagedHold | Returns, Quarantine |
| Mismatch | Quarantine | Returns, Quarantine |

The rule is enforced in `ReturnService`, so unsellable goods never land in a zone that stock push counts.
A warehouse with no Returns/Quarantine zone can only take back sellable goods (the page says so).

Stock: each received line is written to WMS stock with a `Return` movement (`ReferenceType =
ReturnReceiptLine`). If the write succeeds but marking the line fails, the next run finds the movement
and only marks the line, so stock is never written twice. One receipt closes the return: what did not
arrive shows as a shortfall (e.g. 2 / 3). RTS returns also set the fulfilment order to `Returned`.

Numbers: returns are unique per owner (`UQ_ReturnRequests_Owner_ReturnNumber`, order numbers repeat
between owners); receipts run per tenant per day (`RR-yymmdd-nnnn`).

Not done yet: platform return/refund APIs (waits for keys), receiving a box that matches no return
("Unmatched"), refund status, restoring the original lot (returns go back with no lot).

## 3PL billing (built 2026-12-10; shared module since 2026-12-11)

> Billing is now its own module, not part of OMS: see [../billing/README.md](../billing/README.md).
> Pages moved to `/Billing` and `/Billing/RateCards` (old `/Oms/Billing/*` links redirect).

`/Billing` (perm `BILLING.INVOICES`) and `/Billing/RateCards` (perm `BILLING.RATE_CARDS`). Migration `_027`.

- **Collecting work.** Hangfire job `billing-collect` (hourly, minute 7) turns WMS and OMS events into
  `billing.BillableActivities`, one row per source and owner, idempotent. WMS feeds (plan has WMS):
  receiving (posted receipts), pick per order + pick per piece + pack (shipped SOs), and a daily storage snapshot
  (locations or pallets in use per owner). OMS feeds (plan has OMS): order handling (one per fulfillment order
  that left, our WMS or an external one), shipping (parcels that left, with weight, cost, COD, province),
  returns (return receipts). Unbilled rows follow their source (a cancelled receipt drops its row); rows already in a run do not change.
- **Rate cards.** One Active card per owner per date. Bases: per unit, per order, tiered per order (pieces or lines,
  typed as `1-2=25` / `3+=20`), per parcel, per day (storage), flat monthly fee, pass-through cost + markup %.
  Surcharges by parcel weight (actual / volumetric / greater), longest side, COD amount (%), or province text.
  Optional monthly minimum adds a top-up line.
- **Month run.** "คิดค่าบริการ" collects, then prices every unbilled activity of the month into `ChargeLines`
  (pure `BillingCalculator`, unit tested). Activities with no price stay unpriced and are flagged. Manual lines
  can be added (negative = discount). Run states: Draft → Calculated → Confirmed (approve) → Invoiced; Void returns
  activities to the pool. Charge lines are paged on the server (htmx), Excel export per run.
- **Invoice.** From a confirmed run: lines grouped per activity type, VAT and withholding tax, number
  `INV-yyyyMM-nnnn`, printable A4. Draft → Issued (approve) → Paid. Only a draft can be voided.
- **Rights.** Author (calculate, manual lines, invoice, void) = INVOICES Add; confirm / issue / paid = INVOICES Approve;
  rate card edits = RATE_CARDS Edit.
- **Credit notes (migration _033).** On an Issued or Paid invoice: whole bill or one line, amount before VAT,
  reason required. VAT and withholding follow the invoice's rates. Number `CN-yyyyMM-nnnn`. The repository locks the
  invoice and refuses notes that would take the total over the invoice subtotal, or a line over its amount. A note
  can be voided (with a reason), which frees its room again. Printable A4 note: original / correct value / difference.
  Rights: issue and void = INVOICES Approve.
- **Not built yet:** storage by CBM, express / cold-chain surcharges.

## Order entry grid + delivery points (built 2026-12-10)

- Create order (`/Oms/Orders/Create` and the slide-over) now saves lines to a server-side draft as they are
  typed (`oms.OrderDrafts` / `oms.OrderDraftLines`, migration _028). The URL carries `?draft=` so a closed tab
  resumes; open drafts are offered at the top of an empty form.
- Grid follows mockup v4: sticky entry row (search product from the in-browser catalogue + server SKU search,
  qty, unit, price, delivery point ภาค › สาขา, Enter adds), newest-first / in-order toggle, real line numbers,
  server paging 50 a page with prefetch of the next page, search inside the draft, loading skeleton, empty states.
- Row hover bar: edit, duplicate, insert above, delete. Double-click a cell (qty, unit, price, discount, point)
  edits it with the value selected. Keys: Enter edit qty, Space select, Delete, Ctrl+D, Alt+Up/Down move.
- Bulk bar over the grid header for selected rows: change delivery point / unit / qty, duplicate, delete.
  Every change shows an undo toast (edits restore the old values, delete is a flag so undo is exact).
- Delivery points `/Oms/DeliveryPoints` (perm OMS.ORDERS): per Owner, region + branch + address. On confirm the
  draft becomes one order per delivery point (lines without a point go to the order's own recipient); the
  point's name is added to the note; a point without a phone uses the order's phone. Problems are checked on
  every group before anything is created.
- API: `OmsOrdersController.Drafts.cs`. Service: `OrderDraftService`. Tests: `OrderDraftTests` (SQL),
  `OrderDraftToRequestTests` (unit).

## Still to verify outside the code

- Platform terms for third-party apps; multi-parcel support per platform; Lazada and TikTok buyer-invoice APIs in Thailand.
- Field-by-field check of Lazada and TikTok Shop order payloads (only Shopee was checked; `PlatformDataJson` is the net).
- Which Thai carriers can remit COD directly to the Owner; tax and accounting review of buyer documents and COD holding.


## Buyer tax documents (item 8)

Documents are issued **in the Owner's name** (the Owner is the seller). Screens: `/Oms/TaxDocs`
(list, server-paged; requests tab), `/Oms/TaxDocs/Profile` (seller identity + box document),
`/Oms/TaxDocs/Order/{orderId}` (also linked from the order panel), `/Oms/TaxDocs/Docs/{id}` (A4 print).
Permission `OMS.TAX_DOCS`: View, Add = issue / enter buyer data, Edit = profile / reject request,
Approve = cancel / credit note. Migration `_029`.

- Types and running numbers: Receipt `RE`, abbreviated tax invoice `ABB`, full tax invoice `IV`,
  credit note `CN`; `{prefix}{yyMM}-{00000}`, one sequence per Owner, type and Bangkok month
  (`taxdoc.DocumentSequences`, locked with UPDLOCK/HOLDLOCK inside the issue transaction).
- Money: lines = qty × price − line discount; + buyer shipping − seller discount − seller voucher.
  VAT 7%: split out of the price (× 7/107) when "price includes VAT" (default, as on platforms),
  added on top otherwise. A seller not VAT-registered can only issue receipts (VAT 0).
- One live box document (receipt or abbreviated) per order. A full tax invoice needs a buyer
  request and **replaces** the live abbreviated one (status `Replaced`). Credit notes
  (`/Oms/TaxDocs/Docs/{id}/CreditNote`) may cover part of an invoice: chosen lines and quantities
  and part of the shipping fee; several notes may follow one invoice until it is fully credited.
  Amounts are pro rata (end-of-bill discount too) as a share of the invoice's grand total, VAT split out
  at its rate; the note that closes the invoice takes exactly what is left. The repository locks the
  invoice and refuses notes that would exceed its money or line quantities. The printed note shows
  invoice value, earlier credits, correct value and the difference (s.86/10). The original stays
  `Issued`; a document with a live credit note cannot be cancelled.
- Seller identity and lines are copied onto the document when issued; later profile edits do not
  change issued documents.
- QR on the box document (VAT-registered + "print QR"): `/tax/{tenantCode}/{token}`, anonymous,
  random 128-bit token. The buyer can re-send until the invoice is issued; optional rule "only
  after delivery". Buyer tax ID is checked (13-digit checksum), stored encrypted (Data
  Protection) with only the last 4 digits in clear; it is decrypted only to print a full
  invoice / credit note.
- Not done yet: e-Tax invoice submission, emailing the PDF, platform invoice-request APIs (needs keys),
  a credit note raised automatically from a received return.

### 3PL company header on billing invoices

`/Billing/Issuer` (BILLING.INVOICES Approve) holds our company name, tax ID, branch, address,
phone, email and bank details. Issuing an invoice freezes it into `billing.Invoices.IssuerJson`;
drafts (and invoices issued before the profile existed) show the current profile.

## Slip and order checks (item 9)

Built 2026-12-10 (migration `_030`, permission `OMS.VERIFY`; MANAGER gets view/add/edit/approve).

- **Transfer orders wait for a slip.** A new order paid by bank transfer gets the hold
  `PaymentUnverified` and stays `OnHold`. Staff attach the slip from the order panel; the slip page
  (`/Oms/Verify/Slip/{id}`) shows the image next to its values.
- **Slip rules** (per Owner, defaults written on first use): amount matches (underpaid = fail,
  overpaid = flag), transfer time within the window (72 h old at most, up to 24 h before the order,
  never in the future), paid into one of the shop's accounts (masked digits on the slip are matched
  from the right, at least 3 visible digits), not a slip used before (same image hash, or the same
  bank reference). When every slip rule passes and each has "release by itself" on, the order is
  marked paid and goes back to the queue with no click. Otherwise a person approves or rejects.
- **Order rules** run on every order before it is sent to the warehouse: address complete, high
  value, unusual quantities, receiver who refused parcels before. Each rule either only flags or
  holds the order (`AiFlagged`). Flagged and held orders are listed under "ออเดอร์ควรตรวจ"; a person
  accepts them with a note.
- **Rule scope**: shop rule > Owner rule > tenant-wide rule, per rule type. Custom rules (plain-language
  conditions judged by AI) each stand alone and are skipped while AI is off.
- **Receiving accounts** are stored encrypted (`ISecretProtector`); only the last 4 digits are shown.
- **AI** (`Oms:Ai:AnthropicApiKey`, model `claude-opus-5-5`, effort low): reads slips into structured
  values and judges custom rules. Off by default: without a key, staff type the slip values and the
  same rules run. With a key, slip images and order lines/totals/address are sent to Anthropic.
  Sender names are stored masked. A transient AI error leaves the slip for the next run
  (job `oms-verify`, every minute); any other error marks it unreadable for a person.
- The key is one app-level key today (we pay). Moving it per tenant is a small change if needed.

Not done: reading slips that arrive through platform chat, bank-statement matching, PromptPay QR
payloads, partial payments across several slips (a person approves the last one).

## Plans: OMS only / WMS only / both (built 2026-12-10, master migration _013)

- `master.Tenants.ModuleWms` / `ModuleOms` (both default 1, at least one on). A plan is just a combination,
  so a bundle-only offer is configuration. SuperAdmin sets them on create and on the tenant page
  (`POST /SuperAdmin/Tenants/{id}/Modules`, audited as `TenantModulesChanged`).
- `ITenantModuleReader` (5-minute cache, invalidated on change) + global `ModuleGateFilter`:
  `Oms*` controllers need OMS, warehouse controllers need WMS, account / users / roles / audit / master
  data (products, customers, warehouses) are shared. `[RequireModule(ProductModule.Both)]` marks the
  OMS ↔ WMS interface: send to warehouse, routing / split / dispatch settings, two-step cancel buttons,
  returns put back into stock, parcels / labels, carriers, platform stock push.
- Billing is a separate add-on flag `ModuleBilling` (master migration _014, 2026-12-11): any plan can have it,
  `[RequireModule(ProductModule.Billing)]`. Existing tenants kept what they had (on only where both).
  A refused page shows "not in your plan" (403); htmx calls get a 403 text.
- The rule (Nut007): warehouse work never runs inside OMS. OMS only = order capture, checks, routing and
  hand-off to the customer's own WMS over an API, otherwise nobody would need our WMS.
- Also enforced below the UI: `OrderReleaseService` sends to our WMS only with both modules (OMS only
  hands parts to an external WMS, below); jobs pick tenants by
  module (WMS sync needs both; billing needs the Billing add-on; platform sync needs OMS and skips stock push, carrier booking and
  restocking without WMS; verify needs OMS); marketplace webhooks need OMS.
- Menus: WMS sidebar groups and OMS nav links follow the plan; an OMS-only tenant lands on `/Oms/Orders`.

## External WMS over API (built 2026-12-10, migration _032)

For OMS-only tenants (and any warehouse our WMS does not run). Contract and examples:
[external-wms-api.md](external-wms-api.md).

- `/Oms/ExternalWms` (perm `OMS.EXTERNAL_WMS`, MANAGER view only): connections with a hashed API key,
  optional signed webhook (secret encrypted with DataProtection) and the warehouses each one runs.
- Release: a part whose warehouse is linked to an active connection gets `ExternalConnectionId` instead
  of a sales order (and an `order.created` outbox event when there is a webhook). OMS-only tenants can
  only route to such warehouses; without one, sending says to connect a warehouse first.
- Routing reads `oms.ExternalStock` (pushed by `PUT /stock`) for external warehouses.
- Cancel: a part not yet acknowledged stops at once; an acknowledged part waits for `cancel-result`
  (`order.cancel_requested` event). Our return-to-stock / refuse buttons don't apply to external parts.
- Job `oms-wms-status-sync` runs for every OMS tenant: pushes due webhooks (back-off, 15 tries); WMS
  sync and auto-allocation only where the tenant has WMS.
- Webhook sender refuses private / loopback / link-local addresses and redirects (SSRF).
- Not done: per-connection rate limits, a sandbox "send test event" button, stock reservations per channel.
