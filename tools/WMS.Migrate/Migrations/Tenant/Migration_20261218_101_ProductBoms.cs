using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// BOM / kit products, step 1 of the BOM-Kitting build (Nut007 approved 2026-12-18, design mockups/kitting/DESIGN.md).
// - master.Products.KitType: None (normal) | Virtual (ชุดเสมือน: no own stock, exploded into its parts on orders and
//   receipts) | Assembled (ชุดประกอบจริง: own stock, made by a kitting work order).
// - master.ProductBoms: one row per BOM version of a kit; exactly one Active per kit. VersionNo (not "Version",
//   which the audit guard treats as a row-version column).
// - master.ProductBomLines: components in base units (QtyBase); EntryUomId / EntryQty keep what was typed.
//   KitProductId is copied onto the line so the audit trail groups it under the SKU (SKU history tab) and the
//   explode lookup reads one index.
// - master.ProductBomSubstitutes: substitute parts per BOM line, in priority order.
// Indexes (real queries):
// - IX_Products_Owner_Kit (OwnerId, KitType) INCLUDE (Code, Name, Status) WHERE KitType <> 'None': kits of a Storer
//   (SKU list filter, order entry "is this SKU a kit?").
// - UX_ProductBoms_Kit_Version: next version number + version dropdown on the SKU tab.
// - UX_ProductBoms_Active (KitProductId) WHERE Status = 'Active': one active BOM per kit, and the explode lookup.
// - IX_ProductBoms_Owner (OwnerId, Status): BOM list per Storer.
// - UX_ProductBomLines_Bom_Line (BomId, LineNumber) INCLUDE (ComponentProductId, QtyBase, IsGift): read a BOM's lines in order.
// - IX_ProductBomLines_Component (ComponentProductId) INCLUDE (BomId, KitProductId, QtyBase, IsGift): where-used
//   (SKU tab) + "kits touched when a part's stock moves" (OMS stock sync).
// - UX_ProductBomSubstitutes_Line_Prio (BomLineId, Priority).
// - IX_Stock_Product gains QuantityAllocated in INCLUDE: "available per part" (on hand - allocated) on the BOM tab,
//   kits buildable / sellable and the OMS stock sync of virtual kits read it without key lookups.
[Migration(20261218101L)]
[Tags("Tenant")]
public sealed class Migration_20261218_101_ProductBoms : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.Products', 'KitType') IS NULL
    ALTER TABLE [master].[Products] ADD [KitType] VARCHAR(10) NOT NULL
        CONSTRAINT [DF_Products_KitType] DEFAULT ('None')
        CONSTRAINT [CK_Products_KitType] CHECK ([KitType] IN ('None','Virtual','Assembled'));");

        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Products_Owner_Kit')
    CREATE INDEX [IX_Products_Owner_Kit] ON [master].[Products] ([OwnerId], [KitType])
        INCLUDE ([Code], [Name], [Status]) WHERE [KitType] <> 'None';

CREATE TABLE [master].[ProductBoms] (
    [Id]                  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_ProductBoms] PRIMARY KEY,
    [OwnerId]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBoms_Owner] REFERENCES [master].[Owners] ([Id]),
    [KitProductId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBoms_Kit] REFERENCES [master].[Products] ([Id]),
    [VersionNo]           INT              NOT NULL,
    [Status]              VARCHAR(10)      NOT NULL CONSTRAINT [DF_ProductBoms_Status] DEFAULT ('Active')
        CONSTRAINT [CK_ProductBoms_Status] CHECK ([Status] IN ('Draft','Active','Retired')),
    [YieldQtyBase]        DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_ProductBoms_Yield] DEFAULT (1)
        CONSTRAINT [CK_ProductBoms_Yield] CHECK ([YieldQtyBase] > 0),
    -- Virtual kit
    [AllowPartialKit]     BIT              NOT NULL CONSTRAINT [DF_ProductBoms_Partial] DEFAULT (0),
    [InboundMode]         VARCHAR(10)      NOT NULL CONSTRAINT [DF_ProductBoms_Inbound] DEFAULT ('Partial')
        CONSTRAINT [CK_ProductBoms_Inbound] CHECK ([InboundMode] IN ('Partial','WholeKit')),
    [PriceSplit]          VARCHAR(10)      NOT NULL CONSTRAINT [DF_ProductBoms_PriceSplit] DEFAULT ('ByCost')
        CONSTRAINT [CK_ProductBoms_PriceSplit] CHECK ([PriceSplit] IN ('ByCost','ByPrice','Equal','Manual')),
    [SameLotPerComponent] BIT              NOT NULL CONSTRAINT [DF_ProductBoms_SameLot] DEFAULT (0),
    -- Assembled kit
    [OutputLotRule]       VARCHAR(12)      NOT NULL CONSTRAINT [DF_ProductBoms_OutLot] DEFAULT ('NewLot')
        CONSTRAINT [CK_ProductBoms_OutLot] CHECK ([OutputLotRule] IN ('NewLot','MainComponent','Manual')),
    [ExpiryRule]          VARCHAR(12)      NOT NULL CONSTRAINT [DF_ProductBoms_Expiry] DEFAULT ('MinComponent')
        CONSTRAINT [CK_ProductBoms_Expiry] CHECK ([ExpiryRule] IN ('MinComponent','ShelfLife','Manual')),
    [OnShortage]          VARCHAR(14)      NOT NULL CONSTRAINT [DF_ProductBoms_Short] DEFAULT ('None')
        CONSTRAINT [CK_ProductBoms_Short] CHECK ([OnShortage] IN ('None','AutoWorkOrder','ShipComponents')),
    [DefaultStationLocationId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBoms_Station] REFERENCES [master].[Locations] ([Id]),
    [EffectiveFrom]       DATETIME2        NULL,
    [Notes]               NVARCHAR(500)    NULL,
    [CreatedAt]           DATETIME2        NOT NULL CONSTRAINT [DF_ProductBoms_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]           UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBoms_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]           DATETIME2        NULL,
    [UpdatedBy]           UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBoms_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_ProductBoms_Kit_Version] ON [master].[ProductBoms] ([KitProductId], [VersionNo]) INCLUDE ([Status]);
CREATE UNIQUE INDEX [UX_ProductBoms_Active] ON [master].[ProductBoms] ([KitProductId])
    INCLUDE ([Id], [VersionNo], [YieldQtyBase], [AllowPartialKit], [InboundMode]) WHERE [Status] = 'Active';
CREATE INDEX [IX_ProductBoms_Owner] ON [master].[ProductBoms] ([OwnerId], [Status]) INCLUDE ([KitProductId], [VersionNo]);

CREATE TABLE [master].[ProductBomLines] (
    [Id]                 UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_ProductBomLines] PRIMARY KEY,
    [BomId]              UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomLines_Bom] REFERENCES [master].[ProductBoms] ([Id]) ON DELETE CASCADE,
    [KitProductId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomLines_Kit] REFERENCES [master].[Products] ([Id]),
    [LineNumber]             INT              NOT NULL,
    [ComponentProductId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomLines_Component] REFERENCES [master].[Products] ([Id]),
    [QtyBase]            DECIMAL(18,6)    NOT NULL CONSTRAINT [CK_ProductBomLines_Qty] CHECK ([QtyBase] > 0),
    [EntryUomId]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBomLines_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [EntryQty]           DECIMAL(18,6)    NULL,
    [IsGift]             BIT              NOT NULL CONSTRAINT [DF_ProductBomLines_Gift] DEFAULT (0),
    [IsPackaging]        BIT              NOT NULL CONSTRAINT [DF_ProductBomLines_Pkg] DEFAULT (0),
    [ScrapPct]           DECIMAL(5,2)     NOT NULL CONSTRAINT [DF_ProductBomLines_Scrap] DEFAULT (0)
        CONSTRAINT [CK_ProductBomLines_Scrap] CHECK ([ScrapPct] BETWEEN 0 AND 100),
    [PricePct]           DECIMAL(7,4)     NULL CONSTRAINT [CK_ProductBomLines_Price] CHECK ([PricePct] IS NULL OR [PricePct] BETWEEN 0 AND 100),
    [Notes]              NVARCHAR(200)    NULL,
    [CreatedAt]          DATETIME2        NOT NULL CONSTRAINT [DF_ProductBomLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]          UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBomLines_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]          DATETIME2        NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBomLines_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ProductBomLines_NotSelf] CHECK ([ComponentProductId] <> [KitProductId])
);
CREATE UNIQUE INDEX [UX_ProductBomLines_Bom_Line] ON [master].[ProductBomLines] ([BomId], [LineNumber])
    INCLUDE ([ComponentProductId], [QtyBase], [IsGift]);
CREATE INDEX [IX_ProductBomLines_Component] ON [master].[ProductBomLines] ([ComponentProductId])
    INCLUDE ([BomId], [KitProductId], [QtyBase], [IsGift]);

CREATE TABLE [master].[ProductBomSubstitutes] (
    [Id]                  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_ProductBomSubstitutes] PRIMARY KEY,
    [BomLineId]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomSubstitutes_Line] REFERENCES [master].[ProductBomLines] ([Id]) ON DELETE CASCADE,
    [KitProductId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomSubstitutes_Kit] REFERENCES [master].[Products] ([Id]),
    [SubstituteProductId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ProductBomSubstitutes_Product] REFERENCES [master].[Products] ([Id]),
    [Priority]            TINYINT          NOT NULL,
    [QtyBase]             DECIMAL(18,6)    NOT NULL CONSTRAINT [CK_ProductBomSubstitutes_Qty] CHECK ([QtyBase] > 0),
    [CreatedAt]           DATETIME2        NOT NULL CONSTRAINT [DF_ProductBomSubstitutes_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]           UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ProductBomSubstitutes_CreatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_ProductBomSubstitutes_Line_Prio] ON [master].[ProductBomSubstitutes] ([BomLineId], [Priority])
    INCLUDE ([SubstituteProductId], [QtyBase]);");

        Execute.Sql(@"
CREATE INDEX [IX_Stock_Product] ON [inventory].[Stock] ([ProductId])
    INCLUDE ([LocationId], [OwnerId], [QuantityOnHand], [QuantityAllocated]) WITH (DROP_EXISTING = ON);");

        // Audit: new KitType column on Products + the 3 BOM tables, all grouped under the kit SKU's history.
        Execute.Sql(@"
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, 'KitProductId', 'master.Products' FROM (VALUES
    ('master.ProductBoms', 'VersionNo'), ('master.ProductBomLines', 'LineNumber'), ('master.ProductBomSubstitutes', 'Priority')) v (t, l)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('master.Products') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBoms';
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBomLines';
EXEC [audit].[usp_EnableAudit] @Table = 'master.ProductBomSubstitutes';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('master.ProductBoms','master.ProductBomLines','master.ProductBomSubstitutes');
DROP TABLE [master].[ProductBomSubstitutes];
DROP TABLE [master].[ProductBomLines];
DROP TABLE [master].[ProductBoms];
DROP INDEX IF EXISTS [IX_Products_Owner_Kit] ON [master].[Products];
ALTER TABLE [master].[Products] DROP CONSTRAINT [CK_Products_KitType], [DF_Products_KitType];
ALTER TABLE [master].[Products] DROP COLUMN [KitType];
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('master.Products') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';");
    }
}
