using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// WMS Phase 1b (Nut007 feedback on the lot/hold mockup, 2026-12-15):
//
//   1. LPN — inventory.Pallets becomes the License Plate (ID) table: type (Pallet / Carton /
//      Tote / Inner), nesting (ParentPalletId), current location, warehouse, owner, status
//      (Hold blocks allocation of everything on it), weight + dims, the document that made it.
//      Numbers come from per-type SQL sequences (PLT-000001, CTN-000001, ...).
//   2. Locations.MaxLpnCount — how many IDs a bin may hold (1 = single-ID bin), checked with
//      qty / weight / volume / single-SKU by StockRepository (error 50015).
//   3. Stock.StockNo — readable, never-reused stock record number (STK-000418) for screens,
//      labels and scanning a balance row.
//   4. Lots.ParentLotId — split lot: hold 8 of 100 -> new lot with the same attributes,
//      same location / LPN / owner, linked to its parent. Movement types 'LotSplit' + 'Move'.
//
// Index notes:
//   UX_Stock_StockNo             scan / search by STK number (unique).
//   IX_Stock_Pallet              LPN detail + move-whole-LPN: all rows on an LPN (filtered, only rows with an LPN).
//   IX_Stock_Location (rebuilt)  adds PalletId to INCLUDE so the bin LPN-count check stays an index-only read.
//   IX_Pallets_Location          LPNs in a bin / per status (filtered: LPNs with a location).
//   IX_Pallets_Parent            children of an LPN (filtered: nested only).
//   IX_Lots_Parent               split children of a lot (filtered: split lots only).
[Migration(20261215038L)]
[Tags("Tenant")]
public class Migration_20261215_038_LpnAndLotSplit : MigrationBase
{
    public override void Up()
    {
        // ---------------- 1. LPN ----------------
        Execute.Sql(@"
ALTER TABLE [inventory].[Pallets] ADD
    [LpnType] VARCHAR(10) NOT NULL CONSTRAINT [DF_Pallets_LpnType] DEFAULT ('Pallet'),
    [ParentPalletId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Pallets_Parent] REFERENCES [inventory].[Pallets] ([Id]),
    [LocationId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Pallets_Location] REFERENCES [master].[Locations] ([Id]),
    [WarehouseId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Pallets_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Pallets_Owner] REFERENCES [master].[Owners] ([Id]),
    [StatusReason] NVARCHAR(500) NULL,
    [WeightKg] DECIMAL(18,3) NULL,
    [LengthCm] DECIMAL(10,2) NULL,
    [WidthCm] DECIMAL(10,2) NULL,
    [HeightCm] DECIMAL(10,2) NULL,
    [SourceType] VARCHAR(30) NULL,
    [SourceId] UNIQUEIDENTIFIER NULL;");
        Execute.Sql(@"
ALTER TABLE [inventory].[Pallets] ADD CONSTRAINT [CK_Pallets_LpnType] CHECK ([LpnType] IN ('Pallet','Carton','Tote','Inner'));
ALTER TABLE [inventory].[Pallets] ADD CONSTRAINT [CK_Pallets_NotOwnParent] CHECK ([ParentPalletId] IS NULL OR [ParentPalletId] <> [Id]);
ALTER TABLE [inventory].[Pallets] DROP CONSTRAINT [CK_Pallets_Status];
ALTER TABLE [inventory].[Pallets] ADD CONSTRAINT [CK_Pallets_Status] CHECK ([Status] IN ('Active','Hold','Empty','Damaged','Retired','Shipped'));
CREATE INDEX [IX_Pallets_Location] ON [inventory].[Pallets] ([LocationId], [Status]) INCLUDE ([LpnType], [OwnerId], [ParentPalletId]) WHERE [LocationId] IS NOT NULL;
CREATE INDEX [IX_Pallets_Parent] ON [inventory].[Pallets] ([ParentPalletId]) WHERE [ParentPalletId] IS NOT NULL;
CREATE SEQUENCE [inventory].[LpnSeq_Pallet] AS BIGINT START WITH 1 INCREMENT BY 1 CACHE 50;
CREATE SEQUENCE [inventory].[LpnSeq_Carton] AS BIGINT START WITH 1 INCREMENT BY 1 CACHE 50;
CREATE SEQUENCE [inventory].[LpnSeq_Tote] AS BIGINT START WITH 1 INCREMENT BY 1 CACHE 50;
CREATE SEQUENCE [inventory].[LpnSeq_Inner] AS BIGINT START WITH 1 INCREMENT BY 1 CACHE 50;");

        // Back-fill location / owner / warehouse of existing pallets from their stock (single place only).
        Execute.Sql(@"
UPDATE p SET p.LocationId = x.LocationId, p.OwnerId = x.OwnerId, p.WarehouseId = l.WarehouseId
FROM [inventory].[Pallets] p
CROSS APPLY (SELECT MIN(CONVERT(CHAR(36), s.LocationId)) a, MAX(CONVERT(CHAR(36), s.LocationId)) b,
                    MIN(CONVERT(CHAR(36), s.OwnerId)) oa, MAX(CONVERT(CHAR(36), s.OwnerId)) ob
             FROM [inventory].[Stock] s WHERE s.PalletId = p.Id AND s.QuantityOnHand > 0) m
CROSS APPLY (SELECT CONVERT(UNIQUEIDENTIFIER, m.a) LocationId, CASE WHEN m.oa = m.ob THEN CONVERT(UNIQUEIDENTIFIER, m.oa) END OwnerId) x
JOIN [master].[Locations] l ON l.Id = x.LocationId
WHERE m.a IS NOT NULL AND m.a = m.b;");

        // ---------------- 2. bin ID limit ----------------
        Execute.Sql(@"ALTER TABLE [master].[Locations] ADD [MaxLpnCount] INT NULL;");
        Execute.Sql(@"ALTER TABLE [master].[Locations] ADD CONSTRAINT [CK_Locations_MaxLpnCount] CHECK ([MaxLpnCount] IS NULL OR [MaxLpnCount] > 0);");

        // ---------------- 3. StockNo ----------------
        Execute.Sql(@"ALTER TABLE [inventory].[Stock] ADD [StockNo] BIGINT IDENTITY(1,1) NOT NULL;");
        Execute.Sql(@"
CREATE UNIQUE INDEX [UX_Stock_StockNo] ON [inventory].[Stock] ([StockNo]);
CREATE INDEX [IX_Stock_Pallet] ON [inventory].[Stock] ([PalletId]) INCLUDE ([LocationId], [ProductId], [LotId], [OwnerId], [UomId], [QuantityOnHand], [QuantityAllocated]) WHERE [PalletId] IS NOT NULL;
DROP INDEX [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId]) INCLUDE ([ProductId], [UomId], [OwnerId], [PalletId], [QuantityOnHand], [QuantityAllocated]);");

        // ---------------- 4. split lot + movement types ----------------
        Execute.Sql(@"ALTER TABLE [inventory].[Lots] ADD [ParentLotId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Lots_Parent] REFERENCES [inventory].[Lots] ([Id]);");
        Execute.Sql(@"
CREATE INDEX [IX_Lots_Parent] ON [inventory].[Lots] ([ParentLotId]) WHERE [ParentLotId] IS NOT NULL;
ALTER TABLE [inventory].[StockMovements] DROP CONSTRAINT [CK_StockMovements_MovementType];
ALTER TABLE [inventory].[StockMovements] ADD CONSTRAINT [CK_StockMovements_MovementType]
    CHECK ([MovementType] IN ('Receive','Putaway','Pick','Adjust','Transfer','Return','Cycle','LotSplit','Move'));");
    }

    public override void Down()
    {
        Execute.Sql(@"
ALTER TABLE [inventory].[StockMovements] DROP CONSTRAINT [CK_StockMovements_MovementType];
ALTER TABLE [inventory].[StockMovements] ADD CONSTRAINT [CK_StockMovements_MovementType]
    CHECK ([MovementType] IN ('Receive','Putaway','Pick','Adjust','Transfer','Return','Cycle'));
DROP INDEX IF EXISTS [IX_Lots_Parent] ON [inventory].[Lots];
ALTER TABLE [inventory].[Lots] DROP CONSTRAINT [FK_Lots_Parent];
ALTER TABLE [inventory].[Lots] DROP COLUMN [ParentLotId];

DROP INDEX IF EXISTS [IX_Stock_Pallet] ON [inventory].[Stock];
DROP INDEX IF EXISTS [UX_Stock_StockNo] ON [inventory].[Stock];
DROP INDEX [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId]) INCLUDE ([ProductId], [UomId], [OwnerId], [QuantityOnHand], [QuantityAllocated]);
ALTER TABLE [inventory].[Stock] DROP COLUMN [StockNo];

ALTER TABLE [master].[Locations] DROP CONSTRAINT [CK_Locations_MaxLpnCount];
ALTER TABLE [master].[Locations] DROP COLUMN [MaxLpnCount];

DROP SEQUENCE IF EXISTS [inventory].[LpnSeq_Pallet];
DROP SEQUENCE IF EXISTS [inventory].[LpnSeq_Carton];
DROP SEQUENCE IF EXISTS [inventory].[LpnSeq_Tote];
DROP SEQUENCE IF EXISTS [inventory].[LpnSeq_Inner];
DROP INDEX IF EXISTS [IX_Pallets_Parent] ON [inventory].[Pallets];
DROP INDEX IF EXISTS [IX_Pallets_Location] ON [inventory].[Pallets];
ALTER TABLE [inventory].[Pallets] DROP CONSTRAINT [CK_Pallets_Status];
UPDATE [inventory].[Pallets] SET [Status] = 'Active' WHERE [Status] IN ('Hold','Shipped');
ALTER TABLE [inventory].[Pallets] ADD CONSTRAINT [CK_Pallets_Status] CHECK ([Status] IN ('Active','Empty','Damaged','Retired'));
ALTER TABLE [inventory].[Pallets] DROP CONSTRAINT [CK_Pallets_NotOwnParent];
ALTER TABLE [inventory].[Pallets] DROP CONSTRAINT [CK_Pallets_LpnType];
ALTER TABLE [inventory].[Pallets] DROP CONSTRAINT [FK_Pallets_Parent], [FK_Pallets_Location], [FK_Pallets_Warehouse], [FK_Pallets_Owner], [DF_Pallets_LpnType];
ALTER TABLE [inventory].[Pallets] DROP COLUMN [LpnType], [ParentPalletId], [LocationId], [WarehouseId], [OwnerId], [StatusReason],
    [WeightKg], [LengthCm], [WidthCm], [HeightCm], [SourceType], [SourceId];");
    }
}
