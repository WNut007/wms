using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Set 3 (approved mockups 3xx): stock move documents (ใบย้ายสต็อก).
//   inventory.MoveDocs      header: MV-YYMMDD-NNN, warehouse, type item / lpn / replen / consol,
//                           Open -> Doing -> Done | Cancelled, reason, priority, assigned person.
//   inventory.MoveDocLines  one line = a balance record (FromStockId) OR a whole LPN (PalletId)
//                           from a bin to a bin; DoneQty counts what was really moved.
// Confirming a line calls the existing IStockMoveService (MoveBalance / MoveLpn), so the
// ledger rows in inventory.StockMovements carry ReferenceType 'MoveDocLine' + the line id.
//
// Index notes (real queries):
//   UX_MoveDocs_Number        open by number / scan the doc barcode.
//   IX_MoveDocs_Wh_Status     list page: WHERE WarehouseId = @wh [AND Status IN ...] ORDER BY CreatedAt DESC,
//                             INCLUDE covers the list columns + tab counts (index-only read).
//   IX_MoveDocs_Assigned      "my moves" queue on the scanner: WHERE AssignedTo = @me AND Status IN ('Open','Doing').
//   UX_MoveDocLines_Doc_Line  lines of a doc in order.
//   IX_MoveDocLines_OpenStock qty already promised to other open move lines of a balance record (available =
//                             OnHand - Allocated - open moves - open transfers); filtered to open lines only.
//   IX_MoveDocLines_OpenLpn   "is this LPN already on an open move" check; filtered.
//   IX_Stock_Location (rebuilt) lot + LPN lists scan a warehouse's bins: INCLUDE adds PalletId + UomId so the
//                             per-lot / per-LPN aggregates stay index-only.
//   IX_Stock_Lot              lot pane: stock rows of one lot (filtered: rows with a lot).
//   IX_Pallets_Warehouse      LPN list of the signed-in warehouse (filtered: placed LPNs).
[Migration(20261218098L)]
[Tags("Tenant")]
public sealed class Migration_20261218_098_MoveDocs : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [inventory].[MoveDocs] (
    [Id]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_MoveDocs] PRIMARY KEY,
    [MoveNumber]   VARCHAR(20)      NOT NULL,
    [WarehouseId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_MoveDocs_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [MoveType]     VARCHAR(10)      NOT NULL CONSTRAINT [CK_MoveDocs_Type] CHECK ([MoveType] IN ('item','lpn','replen','consol')),
    [Status]       VARCHAR(10)      NOT NULL CONSTRAINT [DF_MoveDocs_Status] DEFAULT ('Open')
                                    CONSTRAINT [CK_MoveDocs_Status] CHECK ([Status] IN ('Open','Doing','Done','Cancelled')),
    [Reason]       NVARCHAR(100)    NULL,
    [Priority]     TINYINT          NOT NULL CONSTRAINT [DF_MoveDocs_Priority] DEFAULT (2) CONSTRAINT [CK_MoveDocs_Priority] CHECK ([Priority] BETWEEN 1 AND 3),
    [AssignedTo]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocs_Assigned] REFERENCES [security].[Users] ([Id]),
    [ScanRequired] BIT              NOT NULL CONSTRAINT [DF_MoveDocs_Scan] DEFAULT (1),
    [Notes]        NVARCHAR(500)    NULL,
    [DoneAt]       DATETIME2        NULL,
    [DoneBy]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocs_DoneBy] REFERENCES [security].[Users] ([Id]),
    [CancelReason] NVARCHAR(200)    NULL,
    [CreatedAt]    DATETIME2        NOT NULL CONSTRAINT [DF_MoveDocs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocs_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]    DATETIME2        NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocs_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_MoveDocs_Number] ON [inventory].[MoveDocs] ([MoveNumber]);
CREATE INDEX [IX_MoveDocs_Wh_Status] ON [inventory].[MoveDocs] ([WarehouseId], [Status], [CreatedAt] DESC)
    INCLUDE ([MoveNumber], [MoveType], [Priority], [AssignedTo], [DoneAt], [Reason]);
CREATE INDEX [IX_MoveDocs_Assigned] ON [inventory].[MoveDocs] ([AssignedTo], [Status]) WHERE [AssignedTo] IS NOT NULL;

CREATE TABLE [inventory].[MoveDocLines] (
    [Id]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_MoveDocLines] PRIMARY KEY,
    [MoveDocId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_MoveDocLines_Doc] REFERENCES [inventory].[MoveDocs] ([Id]) ON DELETE CASCADE,
    [LineNo]         INT              NOT NULL,
    [FromStockId]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocLines_Stock] REFERENCES [inventory].[Stock] ([Id]),
    [PalletId]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocLines_Pallet] REFERENCES [inventory].[Pallets] ([Id]),
    [ProductId]      UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocLines_Product] REFERENCES [master].[Products] ([Id]),
    [FromLocationId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_MoveDocLines_From] REFERENCES [master].[Locations] ([Id]),
    [ToLocationId]   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_MoveDocLines_To] REFERENCES [master].[Locations] ([Id]),
    [Quantity]       DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_MoveDocLines_Qty] CHECK ([Quantity] > 0),
    [DoneQty]        DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_MoveDocLines_DoneQty] DEFAULT (0),
    [Status]         VARCHAR(10)      NOT NULL CONSTRAINT [DF_MoveDocLines_Status] DEFAULT ('Open')
                                      CONSTRAINT [CK_MoveDocLines_Status] CHECK ([Status] IN ('Open','Done','Cancelled')),
    [DoneAt]         DATETIME2        NULL,
    [DoneBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_MoveDocLines_DoneBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_MoveDocLines_What] CHECK ([FromStockId] IS NOT NULL OR [PalletId] IS NOT NULL),
    CONSTRAINT [CK_MoveDocLines_NotSameBin] CHECK ([FromLocationId] <> [ToLocationId])
);
CREATE UNIQUE INDEX [UX_MoveDocLines_Doc_Line] ON [inventory].[MoveDocLines] ([MoveDocId], [LineNo]);
CREATE INDEX [IX_MoveDocLines_OpenStock] ON [inventory].[MoveDocLines] ([FromStockId]) INCLUDE ([Quantity]) WHERE [Status] = 'Open' AND [FromStockId] IS NOT NULL;
CREATE INDEX [IX_MoveDocLines_OpenLpn] ON [inventory].[MoveDocLines] ([PalletId]) WHERE [Status] = 'Open' AND [PalletId] IS NOT NULL;

CREATE SEQUENCE [inventory].[MoveDocSeq] AS INT START WITH 1 INCREMENT BY 1 CACHE 20;

DROP INDEX [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId])
    INCLUDE ([ProductId], [OwnerId], [LotId], [PalletId], [UomId], [QuantityOnHand], [QuantityAllocated]);
CREATE INDEX [IX_Stock_Lot] ON [inventory].[Stock] ([LotId]) INCLUDE ([LocationId], [PalletId], [QuantityOnHand], [QuantityAllocated]) WHERE [LotId] IS NOT NULL;
CREATE INDEX [IX_Pallets_Warehouse] ON [inventory].[Pallets] ([WarehouseId], [Status])
    INCLUDE ([PalletNumber], [LpnType], [LocationId], [OwnerId], [WeightKg], [CreatedAt]) WHERE [WarehouseId] IS NOT NULL;");

        Execute.Sql(@"
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('inventory.MoveDocs', 'MoveNumber', NULL, NULL),
    ('inventory.MoveDocLines', 'LineNo', 'MoveDocId', 'inventory.MoveDocs')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.MoveDocs';
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.MoveDocLines';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('inventory.MoveDocs', 'inventory.MoveDocLines');
DROP TABLE [inventory].[MoveDocLines];
DROP TABLE [inventory].[MoveDocs];
DROP SEQUENCE [inventory].[MoveDocSeq];
DROP INDEX [IX_Pallets_Warehouse] ON [inventory].[Pallets];
DROP INDEX [IX_Stock_Lot] ON [inventory].[Stock];
DROP INDEX [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId]) INCLUDE ([ProductId], [OwnerId], [LotId], [QuantityOnHand], [QuantityAllocated]);");
    }
}
