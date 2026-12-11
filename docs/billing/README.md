# Billing module (shared)

Decision (Nut007, 2026-12-11): billing is one module shared by OMS and WMS, never duplicated.
A tenant on OMS only, WMS only, or both can have it; it is an add-on flag on the tenant's plan.

## Plan / entitlement

- `master.Tenants.ModuleBilling` (master migration `_014`, default 1 for new tenants). Existing tenants
  kept what they had: on where the tenant had both OMS and WMS (billing used to need both), off otherwise.
- `TenantModules.Billing` / `HasBilling` (Billing needs OMS or WMS to have anything to bill) and
  `ProductModule.Billing`. Controllers carry `[RequireModule(ProductModule.Billing)]`.
- SuperAdmin: "Billing (3PL invoices)" checkbox on create and on the tenant page (audited with the other modules).
- Turning it on or off is configuration only.

## One set of data

Schema `billing.*` (tenant migrations `_011`, `_027`, `_033`): rate cards (+ lines, tiers, surcharges),
billable activities, billing runs, charge lines, invoices, credit notes. Our company header for invoices is
`taxdoc` issuer profile (shared with OMS buyer tax documents), edited at `/Billing/Issuer`.

## Feeds (who sends charge lines)

`BillingService.CollectAsync` reads the tenant's plan and passes `BillingSources` to the repository:

| Source | Plan needs | Activities |
|---|---|---|
| Warehouse | WMS | `Receiving` (posted receipts), `PickOrder` / `PickPiece` / `Pack` (shipped sales orders), `Storage` (daily count) |
| Orders | OMS | `OrderHandling` (one per fulfillment order that left; our WMS or an external WMS), `Shipping` (parcels, with COD / weight / province for surcharges), `ReturnHandling` (return receipts) |

`MonthlyFee` (flat) and manual lines work for any plan. The rate card editor only offers the activity types
the tenant's plan feeds. Collecting is idempotent (`IdempotencyKey`), so changing a plan never doubles rows.

Job: `billing-collect`, hourly at minute 7, tenants with `ModuleBilling = 1`. The old `oms-billing-collect`
recurring job is removed at startup.

## Code

- BLL: `WMS.BLL.Services.Billing` (`BillingService`, `BillingCalculator`, `BillingLabels`, `InvoiceGrouping`).
- DAL: `WMS.DAL.Repositories.Billing` (`IBillingRepositoryFactory`, `BillingRepository*`, `BillingSources`).
- Web: `BillingController` (`/Billing`, runs, invoices, credit notes, issuer), `RateCardsController`
  (`/Billing/RateCards`), `BillingCollectJob`, `OwnerContextController` (`POST /Owner/Select`, owner switch
  for shared pages), `LegacyBillingRedirectController` (`/Oms/Billing/*` → `/Billing/*`).
- Menus: WMS sidebar "Billing" opens `/Billing`; the OMS shell shows a "ค่าบริการ" group (ค่าบริการ 3PL,
  เรทการ์ด) when the plan has Billing. A WMS-only tenant sees only that group in the shell.
