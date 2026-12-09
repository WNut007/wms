# Prompt for Claude Code: verify the OMS foundation, then build the first slice

Paste everything below into Claude Code at the repo root, on branch `feat/oms-foundation`.

---

Read `CLAUDE.md`, then `docs/oms/README.md`, `docs/oms/UI_STANDARDS.md` and `docs/oms/OMS_Schema_v1.2.sql`.

## Part 1: verify what is on the branch (do this before anything else)

The 18 migrations `Migration_20261210_001` to `_018` were generated without a compiler and without SQL Server.

1. `dotnet build WMS.sln`. Fix any compile error in those files without changing the SQL they carry.
2. Create a scratch tenant database from the current `main` migrations, then run the tenant migrations up.
   For every failure: fix the SQL in the migration **and** the same statement in `docs/oms/OMS_Schema_v1.2.sql`
   so the two never drift. Typical suspects: FK targets or column types that differ from the real WMS tables,
   filtered-index predicates, name collisions with existing objects.
3. Run all 18 `Down()` in reverse on the scratch database, then `Up()` again. Both passes must be clean.
4. Run the existing unit and integration tests. They must still pass; this branch must not change WMS behaviour.
5. Report: what you fixed, with file and line, and anything you could not resolve. Stop and wait for review.

Do not touch any existing table. The items under "Not done, and needs a decision first" in the README stay undone
until the owner decides each one.

## Part 2: first vertical slice (only after Part 1 is reviewed)

Goal: off-platform orders end to end, because it needs no platform credentials.

1. Domain + DAL (Dapper) for `oms.Shops`, `oms.ChannelOrders`, `oms.ChannelOrderLines`, `oms.ChannelOrderHolds`,
   `oms.ChannelOrderStatusHistory`, and the four `master.Geo*` tables. Every query filters by tenant and by Owner.
2. Geo seed: provinces, districts, sub-districts, postal codes for Thailand as a seed migration from a public dataset
   (state the source and licence in the migration header).
3. Order list page per `UI_STANDARDS.md`: server paging (keyset), server filters and sort, status tabs with cached counts,
   frozen and resizable columns, loading and empty states, floating detail panel loaded by htmx with a skeleton.
4. Create order: wide slide-over panel plus a full-page route sharing one partial. Postal code first address cascade.
   Inline item grid: pinned entry row, multi-column server-side product search limited to the Owner's products,
   UOM cascade, drag to reorder, own scroll with pinned header and totals.
5. Excel import and Excel update for orders on `integration.BulkJobs` / `BulkJobRows`: upload (drag and drop), validate
   the whole file, show per-row problems, error-file download, apply on confirm, as a Hangfire job.
6. Tests: unit tests for validation and status transitions, integration tests for the repositories and the list query plan
   (assert the covering index is used).

Before writing views, ask the owner how the OMS theme should coexist with `docs/UI_DESIGN_REFERENCE.md`
(LOCKED v1.0, Tabler purple). Do not restyle existing WMS pages.

Work in small commits. After each numbered step: build, run tests, report, and wait.
