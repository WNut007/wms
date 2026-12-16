# ADR-021: Control Room 3D — phase 1 (rack-run layout + read-only 3D view)

- **Status**: Accepted (2026-12-16, Nut007)
- **Supersedes in part**: ADR-011 (3D Warehouse Monitor deferred to Phase 4) and the CLAUDE.md rule
  "DO NOT install Three.js or 3D libraries (Phase 4 only)".

## Context

ADR-011 put the schema for 3D (Locations.PositionX/Y/Z, Rotation, Show3D, Aisle/Bay/Level) in Phase 1 and
deferred the viewer. In practice almost no location has coordinates, because typing X/Y/Z per bin is not
realistic. Nut007 asked for the Control Room (3D warehouse, search a location or SKU and fly there, bins
coloured by fill) and approved starting phase 1 on 2026-12-16.

## Decision

1. **Rack runs generate locations.** A rack run (`master.RackRuns`) is one straight row of racks:
   start point, direction (0/90/180/270), rack count/width/depth, levels/level height, positions per level,
   rack numbering (from, step 1 or 2 for odd/even sides). The pure generator
   `WMS.BLL.Services.Layout.RackRunGenerator` turns it into one location per slot with code + XYZ + size.
   Location code format agreed with Nut007: `{AA}-{RR}-{LL}-{PP}` (aisle-rack-level-position, numeric,
   2 digits, level 01 = floor), padding/pattern configurable per warehouse (`master.WarehouseLayouts`),
   3-part `{RR}-{LL}-{PP}` allowed. Generation is an upsert (MERGE) by code: existing locations with the same
   code are adopted (they get coordinates), slots that disappear are deactivated when empty and kept
   (reported) when they hold stock. Codes owned by another run are a conflict and block the run.
   `Locations.PickSequence` is refilled in layout order (aisle, rack, position, level).
2. **Three.js is allowed** for the Control Room only, vendored (not CDN) at `wwwroot/lib/three`
   (three 0.160.0 `three.module.min.js` + `addons/OrbitControls.js`, MIT, LICENSE kept), loaded with an
   import map from the Control Room and layout pages only. One `InstancedMesh` for all bins keeps 10k+
   locations at one draw call.
3. **Read-only.** Phase 1 shows layout + fill; it never moves stock. Cameras (zone -> camera id) and
   live tag tracking (UWB/BLE) wait for hardware.
4. **Fill colour** = stock / capacity per location: `MaxQuantity` when set, else on hand / the SKU's
   Pack Key Pallet level; unknown capacity shows "has stock". Thresholds per warehouse
   (`FillMidPct` 50, `FillHighPct` 90 by default).

## Consequences

- MPA rule unchanged: server-rendered pages + Alpine; the 3D canvas is one ES module (`js/wms-3d.js`).
- Scene query uses `IX_Locations_3D` (filtered on Show3D + coordinates) and the widened `IX_Stock_Location`.
- Free-form shapes (walls, mezzanines, conveyors) and drag-to-edit layout are out of scope.
