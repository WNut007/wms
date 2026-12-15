using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Pack Key (Nut007, 2026-12-15, decision card "Pack Key + stock in base unit"):
//
//   1. master.PackKeys + master.PackKeyLevels — Infor-style multi-level unit set
//      (Piece / Inner / Carton / Layer / Pallet / Other). Level 1 is the base unit (= 1).
//      A Pack Key is shared (OwnerId NULL) or belongs to one Storer. Replaces
//      master.UomConversions for every reader (the table stays, unused, until a later drop).
//   2. master.Products gets OwnerId (the Storer = master.Owners, required) + PackKeyId
//      (required) + SellPrice / CostPrice / ShelfLifeDays. master.ProductOwners is dropped:
//      its OwnerSku / OwnerBarcode become rows in master.ProductBarcodes, its prices move to
//      the product.
//   3. master.ProductBarcodes is no longer tied to a unit: UomId dropped, BarcodeType + Note
//      added. One product has many barcodes; Barcode stays globally unique.
//   4. Stock is always kept in the product's base unit. Existing non-base rows (and the
//      open documents that point at them) are converted with the Pack Key factor.
//      outbound.SalesOrderLines keeps what the customer ordered in OrderUomId / OrderQuantity;
//      OrderedQuantity / UomId become base.
//   5. master.tvf_UomFactor(product, uom) — one inline lookup of "how many base units in one
//      of this unit" for set-based SQL (OMS demand, reports).
//
// Index notes (real queries):
//   UX_PackKeys_Code                    lookup / uniqueness by code (list search, import).
//   IX_PackKeys_Owner                   Pack Key picker on the SKU form: shared + this Storer's, active only.
//   UX_PackKeyLevels_Key_Uom (INCLUDE)  every unit conversion: (pack key, unit) -> factor / weight / volume; index-only.
//   UX_PackKeyLevels_Key_Level          level order on the Pack Key grid, one row per level no.
//   IX_Products_Owner                   SKU list filtered by Storer + status; OMS owner catalogue (Code/Name covered).
//   IX_Products_PackKey                 "SKU using this Pack Key" count / list and the guard on level edits.
//   IX_ProductBarcodes_Product (kept)   barcodes of a product, primary first.
[Migration(20261216040L)]
[Tags("Tenant")]
public class Migration_20261216_040_PackKeys : MigrationBase
{
    public override void Up()
    {
        // ---------------- 1. Pack Keys ----------------
        Execute.Sql(@"
CREATE TABLE [master].[PackKeys] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_PackKeys] PRIMARY KEY CONSTRAINT [DF_PackKeys_Id] DEFAULT (NEWID()),
    [Code] VARCHAR(30) NOT NULL,
    [Name] NVARCHAR(100) NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackKeys_Owner] REFERENCES [master].[Owners] ([Id]),
    [BaseUomId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PackKeys_BaseUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [Status] VARCHAR(12) NOT NULL CONSTRAINT [DF_PackKeys_Status] DEFAULT ('Active'),
    [Notes] NVARCHAR(500) NULL,
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_PackKeys_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackKeys_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackKeys_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PackKeys_Status] CHECK ([Status] IN ('Active','Inactive'))
);
CREATE UNIQUE INDEX [UX_PackKeys_Code] ON [master].[PackKeys] ([Code]);
CREATE INDEX [IX_PackKeys_Owner] ON [master].[PackKeys] ([Status], [OwnerId]) INCLUDE ([Code], [Name], [BaseUomId]);

CREATE TABLE [master].[PackKeyLevels] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_PackKeyLevels] PRIMARY KEY CONSTRAINT [DF_PackKeyLevels_Id] DEFAULT (NEWID()),
    [PackKeyId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PackKeyLevels_PackKey] REFERENCES [master].[PackKeys] ([Id]) ON DELETE CASCADE,
    [LevelNo] TINYINT NOT NULL,
    [LevelType] VARCHAR(10) NOT NULL,
    [UomId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PackKeyLevels_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [QtyPerBase] DECIMAL(18,4) NOT NULL,
    [Label] NVARCHAR(50) NULL,
    [LengthCm] DECIMAL(10,2) NULL,
    [WidthCm] DECIMAL(10,2) NULL,
    [HeightCm] DECIMAL(10,2) NULL,
    [WeightKg] DECIMAL(18,3) NULL,
    [Ti] SMALLINT NULL,
    [Hi] SMALLINT NULL,
    [UseReceive] BIT NOT NULL CONSTRAINT [DF_PackKeyLevels_UseReceive] DEFAULT (1),
    [UsePick] BIT NOT NULL CONSTRAINT [DF_PackKeyLevels_UsePick] DEFAULT (1),
    [UsePack] BIT NOT NULL CONSTRAINT [DF_PackKeyLevels_UsePack] DEFAULT (1),
    [IsActive] BIT NOT NULL CONSTRAINT [DF_PackKeyLevels_IsActive] DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_PackKeyLevels_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackKeyLevels_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackKeyLevels_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PackKeyLevels_Type] CHECK ([LevelType] IN ('Piece','Inner','Carton','Layer','Pallet','Other')),
    CONSTRAINT [CK_PackKeyLevels_Qty] CHECK ([QtyPerBase] > 0),
    CONSTRAINT [CK_PackKeyLevels_Base] CHECK ([LevelNo] <> 1 OR [QtyPerBase] = 1),
    CONSTRAINT [CK_PackKeyLevels_LevelNo] CHECK ([LevelNo] BETWEEN 1 AND 9),
    CONSTRAINT [CK_PackKeyLevels_TiHi] CHECK (([Ti] IS NULL OR [Ti] > 0) AND ([Hi] IS NULL OR [Hi] > 0))
);
CREATE UNIQUE INDEX [UX_PackKeyLevels_Key_Uom] ON [master].[PackKeyLevels] ([PackKeyId], [UomId])
    INCLUDE ([QtyPerBase], [LevelNo], [WeightKg], [LengthCm], [WidthCm], [HeightCm], [IsActive]);
CREATE UNIQUE INDEX [UX_PackKeyLevels_Key_Level] ON [master].[PackKeyLevels] ([PackKeyId], [LevelNo]);");

        // ---------------- 2. Product columns ----------------
        Execute.Sql(@"
ALTER TABLE [master].[Products] ADD
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Products_Owner] REFERENCES [master].[Owners] ([Id]),
    [PackKeyId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Products_PackKey] REFERENCES [master].[PackKeys] ([Id]),
    [SellPrice] DECIMAL(18,4) NULL,
    [CostPrice] DECIMAL(18,4) NULL,
    [Currency] CHAR(3) NULL,
    [ShelfLifeDays] INT NULL;
ALTER TABLE [master].[ProductBarcodes] ADD
    [BarcodeType] VARCHAR(12) NOT NULL CONSTRAINT [DF_ProductBarcodes_Type] DEFAULT ('EAN-13'),
    [Note] NVARCHAR(200) NULL;
ALTER TABLE [outbound].[SalesOrderLines] ADD
    [OrderUomId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SalesOrderLines_OrderUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [OrderQuantity] DECIMAL(18,4) NULL;");

        // Back-fill Storer: preferred active ProductOwners link, else the owner holding most
        // stock, else the tenant's own (Self) owner, else any owner. Prices + Owner SKU /
        // barcode come from the chosen link.
        Execute.Sql(@"
UPDATE p SET p.OwnerId = COALESCE(po.OwnerId, st.OwnerId, sf.Id, an.Id),
             p.SellPrice = po.SettlementPrice, p.CostPrice = po.CostBasis, p.Currency = po.Currency
FROM master.Products p
OUTER APPLY (SELECT TOP (1) x.OwnerId, x.SettlementPrice, x.CostBasis, x.Currency FROM master.ProductOwners x
             WHERE x.ProductId = p.Id ORDER BY x.IsActive DESC, x.IsPreferred DESC, x.EffectiveFrom DESC) po
OUTER APPLY (SELECT TOP (1) s.OwnerId FROM inventory.Stock s WHERE s.ProductId = p.Id
             GROUP BY s.OwnerId ORDER BY SUM(s.QuantityOnHand) DESC) st
OUTER APPLY (SELECT TOP (1) o.Id FROM master.Owners o WHERE o.OwnerType = 'Self' ORDER BY o.IsActive DESC, o.Code) sf
OUTER APPLY (SELECT TOP (1) o.Id FROM master.Owners o ORDER BY o.IsActive DESC, o.Code) an;

-- Owner SKU + owner barcode -> product barcodes (skip values already used anywhere or shared by two SKUs).
WITH x AS (
    SELECT po.ProductId, LEFT(po.OwnerSku, 50) Code, N'รหัสสินค้าของเจ้าของ' Note FROM master.ProductOwners po
    JOIN master.Products p ON p.Id = po.ProductId AND p.OwnerId = po.OwnerId WHERE po.OwnerSku IS NOT NULL AND po.OwnerSku <> ''
    UNION
    SELECT po.ProductId, LEFT(po.OwnerBarcode, 50), N'บาร์โค้ดของเจ้าของ' FROM master.ProductOwners po
    JOIN master.Products p ON p.Id = po.ProductId AND p.OwnerId = po.OwnerId WHERE po.OwnerBarcode IS NOT NULL AND po.OwnerBarcode <> ''),
y AS (SELECT x.*, COUNT(*) OVER (PARTITION BY x.Code) AS Uses, ROW_NUMBER() OVER (PARTITION BY x.ProductId, x.Code ORDER BY x.Note) AS Rn FROM x)
INSERT master.ProductBarcodes (ProductId, Barcode, UomId, IsPrimary, IsActive, BarcodeType, Note, CreatedAt)
SELECT y.ProductId, y.Code, pp.BaseUomId, 0, 1, 'Customer', y.Note, SYSUTCDATETIME()
FROM y JOIN master.Products pp ON pp.Id = y.ProductId
WHERE y.Rn = 1 AND y.Uses = 1
  AND NOT EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.Barcode = y.Code);");

        // Pack Keys from the old conversions. Products with conversions get their own key
        // (PK-<SKU>); products with none share PK-<base unit>.
        Execute.Sql(@"
DECLARE @now DATETIME2 = SYSUTCDATETIME();
-- shared base-only keys, one per base unit in use
INSERT master.PackKeys (Code, Name, OwnerId, BaseUomId, CreatedAt)
SELECT LEFT('PK-' + u.Code, 30), u.Name + N' อย่างเดียว', NULL, u.Id, @now
FROM master.UnitsOfMeasure u
WHERE u.Id IN (SELECT p.BaseUomId FROM master.Products p
               WHERE NOT EXISTS (SELECT 1 FROM master.UomConversions c WHERE c.ProductId = p.Id AND c.IsActive = 1
                                 AND c.ToUomId = p.BaseUomId AND c.FromUomId <> p.BaseUomId))
   OR u.Code = 'EA';
-- per-product keys (code clashes get a numeric suffix)
SELECT p.Id AS ProductId, NEWID() AS KeyId,
       LEFT('PK-' + p.Code, 30) AS Code, ROW_NUMBER() OVER (ORDER BY p.Code) AS Rn
INTO #pk
FROM master.Products p
WHERE EXISTS (SELECT 1 FROM master.UomConversions c WHERE c.ProductId = p.Id AND c.IsActive = 1
              AND c.ToUomId = p.BaseUomId AND c.FromUomId <> p.BaseUomId);
UPDATE #pk SET Code = LEFT(Code, 25) + '-' + RIGHT('0000' + CAST(Rn AS VARCHAR(10)), 4)
WHERE Code IN (SELECT k.Code FROM master.PackKeys k) OR Code IN (SELECT Code FROM #pk GROUP BY Code HAVING COUNT(*) > 1);
INSERT master.PackKeys (Id, Code, Name, OwnerId, BaseUomId, CreatedAt)
SELECT x.KeyId, x.Code, LEFT(p.Name, 100), p.OwnerId, p.BaseUomId, @now
FROM #pk x JOIN master.Products p ON p.Id = x.ProductId;
UPDATE p SET p.PackKeyId = x.KeyId FROM master.Products p JOIN #pk x ON x.ProductId = p.Id;
DROP TABLE #pk;
UPDATE p SET p.PackKeyId = k.Id
FROM master.Products p
JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
JOIN master.PackKeys k ON k.Code = LEFT('PK-' + u.Code, 30) AND k.OwnerId IS NULL
WHERE p.PackKeyId IS NULL;

-- level 1 (base) for every key; per-product keys take the base row's size/weight if any
INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, Label, LengthCm, WidthCm, HeightCm, WeightKg, CreatedAt)
SELECT k.Id, 1, 'Piece', k.BaseUomId, 1, u.Name, b.LengthCm, b.WidthCm, b.HeightCm, COALESCE(b.WeightKg, d.WeightKg), @now
FROM master.PackKeys k
JOIN master.UnitsOfMeasure u ON u.Id = k.BaseUomId
OUTER APPLY (SELECT TOP (1) CAST(c.WeightKg / c.Factor AS DECIMAL(18,3)) AS WeightKg FROM master.Products p
             JOIN master.UomConversions c ON c.ProductId = p.Id AND c.ToUomId = p.BaseUomId AND c.FromUomId <> p.BaseUomId
             WHERE p.PackKeyId = k.Id AND k.OwnerId IS NOT NULL AND c.WeightKg IS NOT NULL AND c.Factor > 0
             ORDER BY c.Factor) d
OUTER APPLY (SELECT TOP (1) c.LengthCm, c.WidthCm, c.HeightCm, c.WeightKg FROM master.Products p
             JOIN master.UomConversions c ON c.ProductId = p.Id AND c.FromUomId = p.BaseUomId AND c.ToUomId = p.BaseUomId
             WHERE p.PackKeyId = k.Id AND k.OwnerId IS NOT NULL) b;
-- higher levels in factor order
INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, Label, LengthCm, WidthCm, HeightCm, WeightKg, CreatedAt)
SELECT p.PackKeyId,
       1 + ROW_NUMBER() OVER (PARTITION BY p.PackKeyId ORDER BY c.Factor),
       CASE WHEN u.Code IN ('PL','PLT','PALLET') THEN 'Pallet'
            WHEN u.Code IN ('CS','CTN','CT','BOX','CASE','CARTON') THEN 'Carton'
            WHEN u.Code IN ('IN','INR','PK','PACK','PCK') THEN 'Inner'
            WHEN u.Code IN ('LY','LAYER') THEN 'Layer' ELSE 'Other' END,
       c.FromUomId, c.Factor, u.Name, c.LengthCm, c.WidthCm, c.HeightCm, c.WeightKg, @now
FROM master.Products p
JOIN master.PackKeys k ON k.Id = p.PackKeyId AND k.OwnerId IS NOT NULL
JOIN master.UomConversions c ON c.ProductId = p.Id AND c.IsActive = 1 AND c.ToUomId = p.BaseUomId AND c.FromUomId <> p.BaseUomId
JOIN master.UnitsOfMeasure u ON u.Id = c.FromUomId;

ALTER TABLE [master].[Products] ALTER COLUMN [OwnerId] UNIQUEIDENTIFIER NOT NULL;
ALTER TABLE [master].[Products] ALTER COLUMN [PackKeyId] UNIQUEIDENTIFIER NOT NULL;
CREATE INDEX [IX_Products_Owner] ON [master].[Products] ([OwnerId], [Status]) INCLUDE ([Code], [Name], [PackKeyId], [BaseUomId]);
CREATE INDEX [IX_Products_PackKey] ON [master].[Products] ([PackKeyId]);");

        // Factor lookup used by set-based SQL. 1 for the base unit, NULL when the unit is not on the key.
        Execute.Sql(@"
CREATE OR ALTER FUNCTION [master].[tvf_UomFactor] (@productId UNIQUEIDENTIFIER, @uomId UNIQUEIDENTIFIER)
RETURNS TABLE
AS RETURN
    SELECT CAST(CASE WHEN p.BaseUomId = @uomId THEN 1 ELSE l.QtyPerBase END AS DECIMAL(18,4)) AS Factor, p.BaseUomId
    FROM master.Products p
    LEFT JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND l.UomId = @uomId
    WHERE p.Id = @productId;");

        // ---------------- 3. Barcodes no longer per unit ----------------
        Execute.Sql(@"
ALTER TABLE [master].[ProductBarcodes] DROP CONSTRAINT [FK_ProductBarcodes_Uom];
ALTER TABLE [master].[ProductBarcodes] DROP COLUMN [UomId];
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBarcodes';
ALTER TABLE [master].[ProductBarcodes] ADD CONSTRAINT [CK_ProductBarcodes_Type]
    CHECK ([BarcodeType] IN ('EAN-13','EAN-8','UPC-A','ITF-14','Code128','QR','Customer','Other'));
UPDATE master.ProductBarcodes SET BarcodeType = CASE
    WHEN Barcode NOT LIKE '%[^0-9]%' AND LEN(Barcode) = 13 THEN 'EAN-13'
    WHEN Barcode NOT LIKE '%[^0-9]%' AND LEN(Barcode) = 14 THEN 'ITF-14'
    WHEN Barcode NOT LIKE '%[^0-9]%' AND LEN(Barcode) = 8 THEN 'EAN-8'
    WHEN Barcode NOT LIKE '%[^0-9]%' AND LEN(Barcode) = 12 THEN 'UPC-A'
    ELSE BarcodeType END
WHERE BarcodeType <> 'Customer';");

        // ---------------- 4. Stock to base unit ----------------
        // Factor per non-base stock row; rows whose unit is not on the key are left alone.
        Execute.Sql(@"
SET XACT_ABORT ON;
SELECT s.Id AS StockId, f.Factor, p.BaseUomId
INTO #conv
FROM inventory.Stock s
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND l.UomId = s.UomId
CROSS APPLY (SELECT l.QtyPerBase AS Factor) f
WHERE s.UomId <> p.BaseUomId;

-- open documents that carry the stock quantity
UPDATE a SET a.AllocatedQuantity = a.AllocatedQuantity * c.Factor
FROM outbound.OrderAllocations a JOIN #conv c ON c.StockId = a.StockId WHERE a.Status = 'Active';
UPDATE t SET t.ExpectedQuantity = t.ExpectedQuantity * c.Factor,
             t.PickedQuantity = CASE WHEN t.PickedQuantity IS NULL THEN NULL ELSE t.PickedQuantity * c.Factor END,
             t.UomId = c.BaseUomId
FROM outbound.PickTaskLines t JOIN #conv c ON c.StockId = t.StockId;
UPDATE l SET l.ExpectedQuantity = l.ExpectedQuantity * c.Factor,
             l.CountedQuantity = CASE WHEN l.CountedQuantity IS NULL THEN NULL ELSE l.CountedQuantity * c.Factor END,
             l.UomId = c.BaseUomId
FROM counts.CycleCountLines l JOIN #conv c ON c.StockId = l.StockId;

-- SO lines: remember the order unit, then switch quantities to base
UPDATE outbound.SalesOrderLines SET OrderUomId = UomId, OrderQuantity = OrderedQuantity WHERE OrderUomId IS NULL;
UPDATE sol SET sol.OrderedQuantity = sol.OrderedQuantity * f.Factor,
               sol.AllocatedQuantity = sol.AllocatedQuantity * f.Factor,
               sol.PickedQuantity = sol.PickedQuantity * f.Factor,
               sol.UnitPrice = CASE WHEN sol.UnitPrice IS NULL THEN NULL ELSE ROUND(sol.UnitPrice / f.Factor, 4) END,
               sol.UomId = f.BaseUomId
FROM outbound.SalesOrderLines sol
CROSS APPLY master.tvf_UomFactor(sol.ProductId, sol.UomId) f
WHERE sol.UomId <> f.BaseUomId AND f.Factor IS NOT NULL;

UPDATE l SET l.QtyRequested = l.QtyRequested * f.Factor,
             l.QtyDispatched = CASE WHEN l.QtyDispatched IS NULL THEN NULL ELSE l.QtyDispatched * f.Factor END,
             l.QtyReceived = CASE WHEN l.QtyReceived IS NULL THEN NULL ELSE l.QtyReceived * f.Factor END,
             l.QtyWrittenOff = CASE WHEN l.QtyWrittenOff IS NULL THEN NULL ELSE l.QtyWrittenOff * f.Factor END,
             l.UomId = f.BaseUomId
FROM inventory.TransferOrderLines l
JOIN inventory.TransferOrders h ON h.Id = l.TransferId AND h.Status NOT IN ('Received','Cancelled','Lost')
CROSS APPLY master.tvf_UomFactor(l.ProductId, l.UomId) f
WHERE l.UomId <> f.BaseUomId AND f.Factor IS NOT NULL;
UPDATE a SET a.QuantityDelta = a.QuantityDelta * f.Factor, a.UomId = f.BaseUomId
FROM inventory.Adjustments a
CROSS APPLY master.tvf_UomFactor(a.ProductId, a.UomId) f
WHERE a.Status = 'Pending' AND a.UomId <> f.BaseUomId AND f.Factor IS NOT NULL;

-- stock rows: convert in place, or merge into an existing base row with the same key
UPDATE s SET s.QuantityOnHand = s.QuantityOnHand * c.Factor, s.QuantityAllocated = s.QuantityAllocated * c.Factor
FROM inventory.Stock s JOIN #conv c ON c.StockId = s.Id;

SELECT s.Id AS FromId, t.Id AS ToId
INTO #merge
FROM inventory.Stock s
JOIN #conv c ON c.StockId = s.Id
JOIN inventory.Stock t ON t.LocationId = s.LocationId AND t.ProductId = s.ProductId AND t.OwnerId = s.OwnerId
     AND t.UomId = c.BaseUomId AND ISNULL(t.LotId, '00000000-0000-0000-0000-000000000000') = ISNULL(s.LotId, '00000000-0000-0000-0000-000000000000')
     AND ISNULL(t.PalletId, '00000000-0000-0000-0000-000000000000') = ISNULL(s.PalletId, '00000000-0000-0000-0000-000000000000');

UPDATE t SET t.QuantityOnHand = t.QuantityOnHand + s.QuantityOnHand, t.QuantityAllocated = t.QuantityAllocated + s.QuantityAllocated
FROM #merge m JOIN inventory.Stock s ON s.Id = m.FromId JOIN inventory.Stock t ON t.Id = m.ToId;

-- re-point every table that references the merged-away stock rows
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'UPDATE x SET x.' + QUOTENAME(pc.name) + N' = m.ToId FROM ' + QUOTENAME(SCHEMA_NAME(pt.schema_id)) + N'.' + QUOTENAME(pt.name)
             + N' x JOIN #merge m ON m.FromId = x.' + QUOTENAME(pc.name) + N';' + CHAR(10)
FROM sys.foreign_key_columns fkc
JOIN sys.tables pt ON pt.object_id = fkc.parent_object_id
JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
WHERE fkc.referenced_object_id = OBJECT_ID('inventory.Stock');
EXEC sp_executesql @sql;

DELETE s FROM inventory.Stock s JOIN #merge m ON m.FromId = s.Id;
UPDATE s SET s.UomId = c.BaseUomId FROM inventory.Stock s JOIN #conv c ON c.StockId = s.Id;
DROP TABLE #merge; DROP TABLE #conv;");

        // ---------------- 5. Drop ProductOwners, audit ----------------
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('master.ProductOwners');
DROP TABLE [master].[ProductOwners];
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('master.PackKeys', 'Code', NULL, NULL),
    ('master.PackKeyLevels', 'LevelType', 'PackKeyId', 'master.PackKeys')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBarcodes';
EXEC [audit].[usp_EnableAudit] @Table = 'master.PackKeys';
EXEC [audit].[usp_EnableAudit] @Table = 'master.PackKeyLevels';
EXEC [audit].[usp_EnableAudit] @Table = 'outbound.SalesOrderLines';");
    }

    public override void Down()
    {
        // Structure only: converted stock quantities are not converted back.
        Execute.Sql(@"
CREATE TABLE [master].[ProductOwners] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_ProductOwners] PRIMARY KEY DEFAULT (NEWID()),
    [ProductId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductOwners_Product] REFERENCES [master].[Products] ([Id]),
    [OwnerId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductOwners_Owner] REFERENCES [master].[Owners] ([Id]),
    [OwnerSku] VARCHAR(50) NULL, [OwnerBarcode] VARCHAR(50) NULL,
    [CostBasis] DECIMAL(18,4) NULL, [SettlementPrice] DECIMAL(18,4) NULL, [Currency] CHAR(3) NULL,
    [IsPreferred] BIT NOT NULL DEFAULT (0), [IsActive] BIT NOT NULL DEFAULT (1),
    [EffectiveFrom] DATE NOT NULL DEFAULT (CAST(SYSUTCDATETIME() AS DATE)), [EffectiveTo] DATE NULL,
    [LeadTimeDays] INT NULL, [MinOrderQty] DECIMAL(18,4) NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()), [UpdatedAt] DATETIME2 NULL,
    [CreatedBy] UNIQUEIDENTIFIER NULL, [UpdatedBy] UNIQUEIDENTIFIER NULL);
INSERT master.ProductOwners (ProductId, OwnerId, SettlementPrice, CostBasis, Currency, IsPreferred, EffectiveFrom)
SELECT Id, OwnerId, SellPrice, CostPrice, Currency, 1, '2020-01-01' FROM master.Products;
DELETE FROM audit.AuditConfig WHERE TableName IN ('master.PackKeys','master.PackKeyLevels');
ALTER TABLE [master].[ProductBarcodes] DROP CONSTRAINT [CK_ProductBarcodes_Type];
ALTER TABLE [master].[ProductBarcodes] ADD [UomId] UNIQUEIDENTIFIER NULL;");
        Execute.Sql(@"
UPDATE b SET b.UomId = p.BaseUomId FROM master.ProductBarcodes b JOIN master.Products p ON p.Id = b.ProductId;
ALTER TABLE [master].[ProductBarcodes] ALTER COLUMN [UomId] UNIQUEIDENTIFIER NOT NULL;
ALTER TABLE [master].[ProductBarcodes] ADD CONSTRAINT [FK_ProductBarcodes_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]);
ALTER TABLE [master].[ProductBarcodes] DROP CONSTRAINT [DF_ProductBarcodes_Type];
ALTER TABLE [master].[ProductBarcodes] DROP COLUMN [BarcodeType], [Note];
ALTER TABLE [outbound].[SalesOrderLines] DROP CONSTRAINT [FK_SalesOrderLines_OrderUom];
ALTER TABLE [outbound].[SalesOrderLines] DROP COLUMN [OrderUomId], [OrderQuantity];
DROP FUNCTION [master].[tvf_UomFactor];
DROP INDEX [IX_Products_Owner] ON [master].[Products];
DROP INDEX [IX_Products_PackKey] ON [master].[Products];
ALTER TABLE [master].[Products] DROP CONSTRAINT [FK_Products_Owner];
ALTER TABLE [master].[Products] DROP CONSTRAINT [FK_Products_PackKey];
ALTER TABLE [master].[Products] DROP COLUMN [OwnerId], [PackKeyId], [SellPrice], [CostPrice], [Currency], [ShelfLifeDays];
DROP TABLE [master].[PackKeyLevels];
DROP TABLE [master].[PackKeys];
EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBarcodes';
EXEC [audit].[usp_EnableAudit] @Table = 'outbound.SalesOrderLines';");
    }
}
