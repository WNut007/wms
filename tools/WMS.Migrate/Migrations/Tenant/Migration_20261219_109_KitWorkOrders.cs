using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// BOM / Kitting step 4: kitting work orders (ประกอบชุด). Assembled kit = components consumed -> kit stock.
//   KitWorkOrders            header, Draft -> Released (components reserved) -> InProgress (first batch) -> Completed | Cancelled
//   KitWorkOrderLines        components snapshot from the Active BOM (a Virtual sub-kit is exploded to its parts)
//   KitWorkOrderAllocations  reservation of component stock (bumps Stock.QuantityAllocated like SO allocation)
//   KitWorkOrderOutputs      each recorded batch (kit qty, lot, location)
//   KitGenealogy             append-only trace: kit lot <- component lots
// WoType keeps 'Disassemble' for step 5 (de-kit). Status 'Picking' is reserved for the pick-to-station step.
// Index use:
//   list + KPI tiles  IX_KitWorkOrders_Wh_Status; kit pane "in production" IX_KitWorkOrders_Kit_Open
//   allocation        IX_KitWoAlloc_Line (per line), IX_KitWoAlloc_Stock_Active (stock row lock / available checks)
//   recall            IX_KitGenealogy_OutputLot (kit -> parts), IX_KitGenealogy_ComponentLot (part -> kits)
[Migration(20261219109L)]
[Tags("Tenant")]
public sealed class Migration_20261219_109_KitWorkOrders : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [inventory].[KitWorkOrders] (
    [Id]                UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_KitWorkOrders] PRIMARY KEY,
    [WoNumber]          VARCHAR(20)      NOT NULL,
    [WoType]            VARCHAR(12)      NOT NULL CONSTRAINT [DF_KitWorkOrders_Type] DEFAULT ('Assemble')
                                         CONSTRAINT [CK_KitWorkOrders_Type] CHECK ([WoType] IN ('Assemble','Disassemble')),
    [Status]            VARCHAR(12)      NOT NULL CONSTRAINT [DF_KitWorkOrders_Status] DEFAULT ('Draft')
                                         CONSTRAINT [CK_KitWorkOrders_Status] CHECK ([Status] IN ('Draft','Released','Picking','InProgress','Completed','Cancelled')),
    [OwnerId]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrders_Owner] REFERENCES [master].[Owners] ([Id]),
    [WarehouseId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrders_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [KitProductId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrders_Kit] REFERENCES [master].[Products] ([Id]),
    [BomId]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrders_Bom] REFERENCES [master].[ProductBoms] ([Id]),
    [UomId]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrders_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [PlannedQty]        DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_KitWorkOrders_Planned] CHECK ([PlannedQty] > 0),
    [ProducedQty]       DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_KitWorkOrders_Produced] DEFAULT (0)
                                         CONSTRAINT [CK_KitWorkOrders_Produced] CHECK ([ProducedQty] >= 0),
    [StationLocationId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_Station] REFERENCES [master].[Locations] ([Id]),
    [OutputLocationId]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_Output] REFERENCES [master].[Locations] ([Id]),
    [OutputLotNo]       NVARCHAR(50)     NULL,
    [OutputExpiry]      DATE             NULL,
    [DueAt]             DATETIME2        NULL,
    [Priority]          TINYINT          NOT NULL CONSTRAINT [DF_KitWorkOrders_Priority] DEFAULT (2)
                                         CONSTRAINT [CK_KitWorkOrders_Priority] CHECK ([Priority] BETWEEN 1 AND 3),
    [Notes]             NVARCHAR(500)    NULL,
    [ReleasedAt]        DATETIME2        NULL,
    [ReleasedBy]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_ReleasedBy] REFERENCES [security].[Users] ([Id]),
    [StartedAt]         DATETIME2        NULL,
    [CompletedAt]       DATETIME2        NULL,
    [CompletedBy]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_CompletedBy] REFERENCES [security].[Users] ([Id]),
    [CloseNote]         NVARCHAR(200)    NULL,
    [CancelledAt]       DATETIME2        NULL,
    [CancelledBy]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_CancelledBy] REFERENCES [security].[Users] ([Id]),
    [CancelReason]      NVARCHAR(200)    NULL,
    [CreatedAt]         DATETIME2        NOT NULL CONSTRAINT [DF_KitWorkOrders_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]         DATETIME2        NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrders_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_KitWorkOrders_AuditMatchesStatus] CHECK (
        ([Status] = 'Draft' AND [ReleasedAt] IS NULL AND [CompletedAt] IS NULL AND [CancelledAt] IS NULL)
     OR ([Status] IN ('Released','Picking','InProgress') AND [ReleasedAt] IS NOT NULL AND [CompletedAt] IS NULL AND [CancelledAt] IS NULL)
     OR ([Status] = 'Completed' AND [CompletedAt] IS NOT NULL AND [CancelledAt] IS NULL)
     OR ([Status] = 'Cancelled' AND [CancelledAt] IS NOT NULL AND [CancelReason] IS NOT NULL AND [CompletedAt] IS NULL))
);
CREATE UNIQUE INDEX [UX_KitWorkOrders_No] ON [inventory].[KitWorkOrders] ([WoNumber]);
CREATE INDEX [IX_KitWorkOrders_Wh_Status] ON [inventory].[KitWorkOrders] ([WarehouseId], [Status], [DueAt])
    INCLUDE ([WoNumber], [WoType], [OwnerId], [KitProductId], [PlannedQty], [ProducedQty], [Priority], [CreatedAt]);
CREATE INDEX [IX_KitWorkOrders_Kit_Open] ON [inventory].[KitWorkOrders] ([KitProductId])
    INCLUDE ([PlannedQty], [ProducedQty]) WHERE [Status] IN ('Draft','Released','Picking','InProgress');

CREATE TABLE [inventory].[KitWorkOrderLines] (
    [Id]               UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_KitWorkOrderLines] PRIMARY KEY,
    [WorkOrderId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrderLines_Wo] REFERENCES [inventory].[KitWorkOrders] ([Id]) ON DELETE CASCADE,
    [LineNo]           INT              NOT NULL,
    [ProductId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrderLines_Product] REFERENCES [master].[Products] ([Id]),
    [UomId]            UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWorkOrderLines_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [FromKitProductId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrderLines_SubKit] REFERENCES [master].[Products] ([Id]),
    [QtyPerKit]        DECIMAL(18,6)    NOT NULL CONSTRAINT [CK_KitWorkOrderLines_Per] CHECK ([QtyPerKit] > 0),
    [RequiredQty]      DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_KitWorkOrderLines_Req] CHECK ([RequiredQty] > 0),
    [AllocatedQty]     DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_KitWorkOrderLines_Alloc] DEFAULT (0) CONSTRAINT [CK_KitWorkOrderLines_Alloc] CHECK ([AllocatedQty] >= 0),
    [ConsumedQty]      DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_KitWorkOrderLines_Used] DEFAULT (0) CONSTRAINT [CK_KitWorkOrderLines_Used] CHECK ([ConsumedQty] >= 0),
    [ScrapQty]         DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_KitWorkOrderLines_Scrap] DEFAULT (0) CONSTRAINT [CK_KitWorkOrderLines_Scrap] CHECK ([ScrapQty] >= 0),
    [IsPackaging]      BIT              NOT NULL CONSTRAINT [DF_KitWorkOrderLines_Pkg] DEFAULT (0),
    [CreatedAt]        DATETIME2        NOT NULL CONSTRAINT [DF_KitWorkOrderLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrderLines_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]        DATETIME2        NULL,
    [UpdatedBy]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWorkOrderLines_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_KitWorkOrderLines_Wo_Line] ON [inventory].[KitWorkOrderLines] ([WorkOrderId], [LineNo])
    INCLUDE ([ProductId], [RequiredQty], [AllocatedQty], [ConsumedQty]);

CREATE TABLE [inventory].[KitWorkOrderAllocations] (
    [Id]              UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_KitWorkOrderAllocations] PRIMARY KEY,
    [WorkOrderLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWoAlloc_Line] REFERENCES [inventory].[KitWorkOrderLines] ([Id]),
    [StockId]         UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWoAlloc_Stock] REFERENCES [inventory].[Stock] ([Id]),
    [Qty]             DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_KitWoAlloc_Qty] CHECK ([Qty] > 0),
    [ConsumedQty]     DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_KitWoAlloc_Used] DEFAULT (0),
    [Status]          VARCHAR(10)      NOT NULL CONSTRAINT [DF_KitWoAlloc_Status] DEFAULT ('Active')
                                       CONSTRAINT [CK_KitWoAlloc_Status] CHECK ([Status] IN ('Active','Consumed','Released')),
    [AllocatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_KitWoAlloc_At] DEFAULT (SYSUTCDATETIME()),
    [AllocatedBy]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWoAlloc_By] REFERENCES [security].[Users] ([Id]),
    [ClosedAt]        DATETIME2        NULL,
    CONSTRAINT [CK_KitWoAlloc_UsedNotOver] CHECK ([ConsumedQty] >= 0 AND [ConsumedQty] <= [Qty])
);
CREATE INDEX [IX_KitWoAlloc_Line] ON [inventory].[KitWorkOrderAllocations] ([WorkOrderLineId]) INCLUDE ([StockId], [Qty], [ConsumedQty], [Status]);
CREATE INDEX [IX_KitWoAlloc_Stock_Active] ON [inventory].[KitWorkOrderAllocations] ([StockId]) INCLUDE ([Qty], [ConsumedQty]) WHERE [Status] = 'Active';

CREATE TABLE [inventory].[KitWorkOrderOutputs] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_KitWorkOrderOutputs] PRIMARY KEY,
    [WorkOrderId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWoOut_Wo] REFERENCES [inventory].[KitWorkOrders] ([Id]),
    [BatchNo]     INT              NOT NULL,
    [Qty]         DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_KitWoOut_Qty] CHECK ([Qty] > 0),
    [LotId]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWoOut_Lot] REFERENCES [inventory].[Lots] ([Id]),
    [LocationId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWoOut_Loc] REFERENCES [master].[Locations] ([Id]),
    [StockId]     UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitWoOut_Stock] REFERENCES [inventory].[Stock] ([Id]),
    [Notes]       NVARCHAR(200)    NULL,
    [PerformedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWoOut_By] REFERENCES [security].[Users] ([Id]),
    [PerformedAt] DATETIME2        NOT NULL CONSTRAINT [DF_KitWoOut_At] DEFAULT (SYSUTCDATETIME())
);
CREATE UNIQUE INDEX [UX_KitWoOut_Wo_Batch] ON [inventory].[KitWorkOrderOutputs] ([WorkOrderId], [BatchNo]) INCLUDE ([Qty], [LotId], [LocationId]);

CREATE TABLE [inventory].[KitGenealogy] (
    [Id]                 UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_KitGenealogy] PRIMARY KEY,
    [WorkOrderId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitGen_Wo] REFERENCES [inventory].[KitWorkOrders] ([Id]),
    [OutputId]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitGen_Out] REFERENCES [inventory].[KitWorkOrderOutputs] ([Id]),
    [OutputLotId]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitGen_OutLot] REFERENCES [inventory].[Lots] ([Id]),
    [ComponentProductId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitGen_Product] REFERENCES [master].[Products] ([Id]),
    [ComponentLotId]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitGen_CompLot] REFERENCES [inventory].[Lots] ([Id]),
    [Qty]                DECIMAL(18,4)    NOT NULL
);
CREATE INDEX [IX_KitGenealogy_Output] ON [inventory].[KitGenealogy] ([OutputId]) INCLUDE ([ComponentProductId], [ComponentLotId], [Qty]);
CREATE INDEX [IX_KitGenealogy_OutputLot] ON [inventory].[KitGenealogy] ([OutputLotId]) INCLUDE ([ComponentProductId], [ComponentLotId], [Qty]) WHERE [OutputLotId] IS NOT NULL;
CREATE INDEX [IX_KitGenealogy_ComponentLot] ON [inventory].[KitGenealogy] ([ComponentLotId]) INCLUDE ([OutputLotId], [WorkOrderId]) WHERE [ComponentLotId] IS NOT NULL;

ALTER TABLE [inventory].[StockMovements] DROP CONSTRAINT [CK_StockMovements_MovementType];
ALTER TABLE [inventory].[StockMovements] ADD CONSTRAINT [CK_StockMovements_MovementType]
    CHECK ([MovementType] IN ('Receive','Putaway','Pick','Adjust','Transfer','Return','Cycle','LotSplit','Move','KitConsume','KitProduce'));");

        Execute.Sql(@"
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('inventory.KitWorkOrders', 'WoNumber', NULL, NULL),
    ('inventory.KitWorkOrderLines', 'LineNo', 'WorkOrderId', 'inventory.KitWorkOrders'),
    ('inbound.Asns', 'AsnNumber', NULL, NULL),
    ('inbound.AsnLines', NULL, 'AsnId', 'inbound.Asns')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.KitWorkOrders';
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.KitWorkOrderLines';
-- ASN header + lines were never audited (kit columns of step 3 included): audit them like PO / receipt
EXEC [audit].[usp_EnableAudit] @Table = 'inbound.Asns';
EXEC [audit].[usp_EnableAudit] @Table = 'inbound.AsnLines';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('inventory.KitWorkOrders', 'inventory.KitWorkOrderLines', 'inbound.Asns', 'inbound.AsnLines');
DECLARE @t SYSNAME, @sql NVARCHAR(400);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT QUOTENAME(OBJECT_SCHEMA_NAME(object_id)) + '.' + QUOTENAME(name) FROM sys.triggers
    WHERE parent_id IN (OBJECT_ID('inbound.Asns'), OBJECT_ID('inbound.AsnLines')) AND name LIKE 'TR[_]%[_]Audit';
OPEN c; FETCH NEXT FROM c INTO @t;
WHILE @@FETCH_STATUS = 0 BEGIN SET @sql = N'DROP TRIGGER ' + @t; EXEC (@sql); FETCH NEXT FROM c INTO @t; END
CLOSE c; DEALLOCATE c;
DROP TABLE [inventory].[KitGenealogy];
DROP TABLE [inventory].[KitWorkOrderOutputs];
DROP TABLE [inventory].[KitWorkOrderAllocations];
DROP TABLE [inventory].[KitWorkOrderLines];
DROP TABLE [inventory].[KitWorkOrders];
ALTER TABLE [inventory].[StockMovements] DROP CONSTRAINT [CK_StockMovements_MovementType];
ALTER TABLE [inventory].[StockMovements] ADD CONSTRAINT [CK_StockMovements_MovementType]
    CHECK ([MovementType] IN ('Receive','Putaway','Pick','Adjust','Transfer','Return','Cycle','LotSplit','Move'));");
    }
}
