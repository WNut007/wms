using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Stock group: real /Inventory/Adjust = multi-line adjustment documents (ใบปรับยอด) with approval.
//   inventory.AdjustDocs      header ADJ-YYMMDD-NNN, warehouse + Storer, reason, ref doc, note,
//                             Draft -> Pending -> Applied | Rejected (requester edits + resubmits) | Cancelled.
//                             TotalValue (sum |delta| x Products.CostPrice) + NeedLevel lead|manager frozen at submit.
//   inventory.AdjustDocLines  one line = one balance record (StockId) with its key snapshot + SystemQty when added + Delta.
// Approve posts every line through IStockRepository.UpsertOnHandAsync (MovementType Adjust, ReferenceType 'AdjustDocLine')
// in one TransactionScope. The old single-line inventory.Adjustments stays for history (legacy /Adjustments).
//
// Index notes (real queries):
//   UX_AdjustDocs_Number      open by number.
//   IX_AdjustDocs_Wh_Status   list + tab counts: WHERE WarehouseId = @wh ORDER BY CreatedAt DESC; INCLUDE covers list columns.
//   UX_AdjustDocLines_Doc     lines of a doc in order (also the per-doc aggregates in the list).
//   IX_AdjustDocLines_Stock   "is this balance already on an open (Draft/Pending) adjustment" warning in the picker.
[Migration(20261219108L)]
[Tags("Tenant")]
public sealed class Migration_20261219_108_AdjustDocs : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [inventory].[AdjustDocs] (
    [Id]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_AdjustDocs] PRIMARY KEY,
    [AdjustNumber] VARCHAR(20)      NOT NULL,
    [WarehouseId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocs_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [OwnerId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocs_Owner] REFERENCES [master].[Owners] ([Id]),
    [Reason]       VARCHAR(20)      NOT NULL CONSTRAINT [CK_AdjustDocs_Reason]
                                    CHECK ([Reason] IN ('Damaged','Expired','Lost','Found','ReturnedToSupplier','Sample','Other')),
    [Status]       VARCHAR(10)      NOT NULL CONSTRAINT [DF_AdjustDocs_Status] DEFAULT ('Draft')
                                    CONSTRAINT [CK_AdjustDocs_Status] CHECK ([Status] IN ('Draft','Pending','Applied','Rejected','Cancelled')),
    [RefDoc]       NVARCHAR(100)    NULL,
    [Notes]        NVARCHAR(500)    NULL,
    [TotalValue]   DECIMAL(18,2)    NOT NULL CONSTRAINT [DF_AdjustDocs_Value] DEFAULT (0),
    [NeedLevel]    VARCHAR(10)      NULL CONSTRAINT [CK_AdjustDocs_Level] CHECK ([NeedLevel] IN ('lead','manager')),
    [SubmittedAt]  DATETIME2        NULL,
    [SubmittedBy]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocs_SubmittedBy] REFERENCES [security].[Users] ([Id]),
    [DecidedAt]    DATETIME2        NULL,
    [DecidedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocs_DecidedBy] REFERENCES [security].[Users] ([Id]),
    [RejectReason] NVARCHAR(300)    NULL,
    [CreatedAt]    DATETIME2        NOT NULL CONSTRAINT [DF_AdjustDocs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocs_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]    DATETIME2        NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocs_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_AdjustDocs_Decided] CHECK ([Status] NOT IN ('Applied','Rejected') OR [DecidedAt] IS NOT NULL)
);
CREATE UNIQUE INDEX [UX_AdjustDocs_Number] ON [inventory].[AdjustDocs] ([AdjustNumber]);
CREATE INDEX [IX_AdjustDocs_Wh_Status] ON [inventory].[AdjustDocs] ([WarehouseId], [CreatedAt] DESC)
    INCLUDE ([AdjustNumber], [Status], [Reason], [OwnerId], [TotalValue], [NeedLevel], [CreatedBy], [DecidedBy], [DecidedAt]);

CREATE TABLE [inventory].[AdjustDocLines] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_AdjustDocLines] PRIMARY KEY,
    [AdjustDocId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocLines_Doc] REFERENCES [inventory].[AdjustDocs] ([Id]) ON DELETE CASCADE,
    [LineNo]      INT              NOT NULL,
    [StockId]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocLines_Stock] REFERENCES [inventory].[Stock] ([Id]),
    [LocationId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocLines_Location] REFERENCES [master].[Locations] ([Id]),
    [ProductId]   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocLines_Product] REFERENCES [master].[Products] ([Id]),
    [LotId]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocLines_Lot] REFERENCES [inventory].[Lots] ([Id]),
    [PalletId]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AdjustDocLines_Pallet] REFERENCES [inventory].[Pallets] ([Id]),
    [OwnerId]     UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocLines_Owner] REFERENCES [master].[Owners] ([Id]),
    [UomId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AdjustDocLines_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [SystemQty]   DECIMAL(18,4)    NOT NULL,
    [Delta]       DECIMAL(18,4)    NOT NULL CONSTRAINT [CK_AdjustDocLines_Delta] CHECK ([Delta] <> 0),
    [Notes]       NVARCHAR(200)    NULL
);
CREATE UNIQUE INDEX [UX_AdjustDocLines_Doc] ON [inventory].[AdjustDocLines] ([AdjustDocId], [LineNo]);
CREATE INDEX [IX_AdjustDocLines_Stock] ON [inventory].[AdjustDocLines] ([StockId]) INCLUDE ([AdjustDocId]) WHERE [StockId] IS NOT NULL;

CREATE SEQUENCE [inventory].[AdjustDocSeq] AS INT START WITH 1 INCREMENT BY 1 CACHE 20;");

        Execute.Sql(@"
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('inventory.AdjustDocs', 'AdjustNumber', NULL, NULL),
    ('inventory.AdjustDocLines', 'LineNo', 'AdjustDocId', 'inventory.AdjustDocs')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.AdjustDocs';
EXEC [audit].[usp_EnableAudit] @Table = 'inventory.AdjustDocLines';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('inventory.AdjustDocs', 'inventory.AdjustDocLines');
DROP TABLE [inventory].[AdjustDocLines];
DROP TABLE [inventory].[AdjustDocs];
DROP SEQUENCE [inventory].[AdjustDocSeq];");
    }
}
