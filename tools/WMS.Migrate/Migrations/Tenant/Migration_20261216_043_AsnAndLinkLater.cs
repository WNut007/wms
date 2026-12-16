using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// ASN (advance shipping notice) + receive by ASN + link a blind receipt to a PO later
// (Nut007 OK'd mockups 31-36, 2026-12-16: ONE ASN CAN COVER MANY POs -> the PO reference is per ASN line).
//
//   inbound.Asns       header: Storer (OwnerId), supplier, warehouse, expected arrival, supplier's own DN/ASN number,
//                      vehicle, source (Manual / EDI / Excel / API), status
//                      Draft -> Expected -> (Receiving) -> Received | ShortReceived ; Cancelled.
//   inbound.AsnLines   one row per product per LPN: LpnNumber/LpnType (pallet / carton from the supplier),
//                      PurchaseOrderLineId (required, so lines of one ASN may belong to different POs),
//                      Quantity in BASE units (EntryUomId + EntryQuantity = what was typed / sent),
//                      expected lot + dates, ReceivedQuantity (base) bumped by posted receipts.
//   inbound.ReceivingHeaders.AsnId     the ASN a receipt was made from (Mode = 'ASN').
//   inbound.ReceivingLines.AsnLineId   the ASN line a receipt line came from.
//   inbound.ReceivingLines.LinkedAt / LinkedBy   set when a blind receipt line is linked to a PO line later
//                                                (PurchaseOrderLineId is filled then; stock is not touched).
//
// Index notes (real queries):
//   UX_Asns_AsnNumber           open by number / scan ASN on the receive page.
//   IX_Asns_Status_Expected     ASN list (status chip + newest expected first) and the "expected ASNs" picker.
//   IX_Asns_Owner_Status        list filtered by Storer.
//   IX_Asns_SupplierRef         EDI / supplier DN lookup + search box.
//   UX_AsnLines_Asn_Line        lines per ASN in order.
//   IX_AsnLines_PoLine          "already on open ASNs" per PO line (ASN qty cap) + PO pane.
//   IX_AsnLines_Lpn             scan an LPN on the receive page / search.
//   IX_ReceivingHeaders_Asn     receipts of an ASN.
//   IX_ReceivingLines_AsnLine   ASN line -> receipt lines (cancel re-sync).
//   IX_ReceivingLines_Unlinked  PO pane hint: blind receipt lines not linked to any PO yet.
[Migration(20261216043L)]
[Tags("Tenant")]
public class Migration_20261216_043_AsnAndLinkLater : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [inbound].[Asns] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_Asns] PRIMARY KEY CONSTRAINT [DF_Asns_Id] DEFAULT (NEWSEQUENTIALID()),
    [AsnNumber] VARCHAR(30) NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_Asns_Owner] REFERENCES [master].[Owners] ([Id]),
    [SupplierId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Asns_Supplier] REFERENCES [master].[Owners] ([Id]),
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_Asns_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [SupplierRef] NVARCHAR(50) NULL,
    [ExpectedAt] DATETIME2(0) NULL,
    [VehicleRef] NVARCHAR(100) NULL,
    [Source] VARCHAR(10) NOT NULL CONSTRAINT [DF_Asns_Source] DEFAULT ('Manual'),
    [SourceRef] NVARCHAR(100) NULL,
    [Status] VARCHAR(15) NOT NULL CONSTRAINT [DF_Asns_Status] DEFAULT ('Draft'),
    [CloseReason] NVARCHAR(500) NULL,
    [Notes] NVARCHAR(1000) NULL,
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_Asns_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Asns_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2 NULL,
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Asns_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version] INT NOT NULL CONSTRAINT [DF_Asns_Version] DEFAULT (1),
    CONSTRAINT [CK_Asns_Status] CHECK ([Status] IN ('Draft','Expected','Receiving','Received','ShortReceived','Cancelled')),
    CONSTRAINT [CK_Asns_Source] CHECK ([Source] IN ('Manual','EDI','Excel','API'))
);
CREATE UNIQUE INDEX [UX_Asns_AsnNumber] ON [inbound].[Asns] ([AsnNumber]);
CREATE INDEX [IX_Asns_Status_Expected] ON [inbound].[Asns] ([Status], [ExpectedAt] DESC) INCLUDE ([OwnerId], [WarehouseId]);
CREATE INDEX [IX_Asns_Owner_Status] ON [inbound].[Asns] ([OwnerId], [Status]);
CREATE INDEX [IX_Asns_SupplierRef] ON [inbound].[Asns] ([SupplierRef]) WHERE [SupplierRef] IS NOT NULL;

CREATE TABLE [inbound].[AsnLines] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_AsnLines] PRIMARY KEY CONSTRAINT [DF_AsnLines_Id] DEFAULT (NEWSEQUENTIALID()),
    [AsnId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AsnLines_Asn] REFERENCES [inbound].[Asns] ([Id]) ON DELETE CASCADE,
    [LineNumber] INT NOT NULL,
    [LpnNumber] NVARCHAR(50) NULL,
    [LpnType] VARCHAR(3) NULL,
    [PurchaseOrderLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AsnLines_PoLine] REFERENCES [inbound].[PurchaseOrderLines] ([Id]),
    [ProductId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AsnLines_Product] REFERENCES [master].[Products] ([Id]),
    [UomId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AsnLines_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [EntryUomId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AsnLines_EntryUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [EntryQuantity] DECIMAL(18,4) NULL,
    [Quantity] DECIMAL(18,4) NOT NULL,
    [ReceivedQuantity] DECIMAL(18,4) NOT NULL CONSTRAINT [DF_AsnLines_Received] DEFAULT (0),
    [LotNumber] NVARCHAR(50) NULL,
    [ManufactureDate] DATE NULL,
    [ExpiryDate] DATE NULL,
    [Notes] NVARCHAR(500) NULL,
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_AsnLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AsnLines_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2 NULL,
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AsnLines_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_AsnLines_Quantity] CHECK ([Quantity] > 0),
    CONSTRAINT [CK_AsnLines_Received] CHECK ([ReceivedQuantity] >= 0),
    CONSTRAINT [CK_AsnLines_LpnType] CHECK ([LpnType] IS NULL OR [LpnType] IN ('PLT','CTN','TOT'))
);
CREATE UNIQUE INDEX [UX_AsnLines_Asn_Line] ON [inbound].[AsnLines] ([AsnId], [LineNumber]);
CREATE INDEX [IX_AsnLines_PoLine] ON [inbound].[AsnLines] ([PurchaseOrderLineId]) INCLUDE ([AsnId], [Quantity], [ReceivedQuantity]);
CREATE INDEX [IX_AsnLines_Lpn] ON [inbound].[AsnLines] ([LpnNumber]) INCLUDE ([AsnId]) WHERE [LpnNumber] IS NOT NULL;

ALTER TABLE [inbound].[ReceivingHeaders] ADD
    [AsnId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingHeaders_Asn] REFERENCES [inbound].[Asns] ([Id]);
ALTER TABLE [inbound].[ReceivingLines] ADD
    [AsnLineId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingLines_AsnLine] REFERENCES [inbound].[AsnLines] ([Id]),
    [LinkedAt] DATETIME2 NULL,
    [LinkedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingLines_LinkedBy] REFERENCES [security].[Users] ([Id]);
");
        Execute.Sql(@"
ALTER TABLE [inbound].[ReceivingHeaders] DROP CONSTRAINT [CK_ReceivingHeaders_Mode];
ALTER TABLE [inbound].[ReceivingHeaders] ADD CONSTRAINT [CK_ReceivingHeaders_Mode] CHECK ([Mode] IN ('PO','Blind','ASN'));
CREATE INDEX [IX_ReceivingHeaders_Asn] ON [inbound].[ReceivingHeaders] ([AsnId]) WHERE [AsnId] IS NOT NULL;
CREATE INDEX [IX_ReceivingLines_AsnLine] ON [inbound].[ReceivingLines] ([AsnLineId]) INCLUDE ([ReceivedQuantity]) WHERE [AsnLineId] IS NOT NULL;
CREATE INDEX [IX_ReceivingLines_Unlinked] ON [inbound].[ReceivingLines] ([ProductId]) INCLUDE ([ReceivingHeaderId], [ReceivedQuantity])
    WHERE [PurchaseOrderLineId] IS NULL;

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inbound.Asns';
    EXEC [audit].[usp_EnableAudit] 'inbound.AsnLines';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingHeaders';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingLines';
END;
");
    }

    public override void Down()
    {
        // the generated audit triggers list every column: reset Mode before dropping columns, then regenerate them
        Execute.Sql(@"
UPDATE [inbound].[ReceivingHeaders] SET [Mode] = 'PO' WHERE [Mode] = 'ASN';
DROP INDEX IF EXISTS [IX_ReceivingLines_Unlinked] ON [inbound].[ReceivingLines];
DROP INDEX IF EXISTS [IX_ReceivingLines_AsnLine] ON [inbound].[ReceivingLines];
DROP INDEX IF EXISTS [IX_ReceivingHeaders_Asn] ON [inbound].[ReceivingHeaders];
ALTER TABLE [inbound].[ReceivingLines] DROP CONSTRAINT [FK_ReceivingLines_AsnLine], [FK_ReceivingLines_LinkedBy];
ALTER TABLE [inbound].[ReceivingLines] DROP COLUMN [AsnLineId], [LinkedAt], [LinkedBy];
ALTER TABLE [inbound].[ReceivingHeaders] DROP CONSTRAINT [FK_ReceivingHeaders_Asn];
ALTER TABLE [inbound].[ReceivingHeaders] DROP COLUMN [AsnId];
DROP TABLE [inbound].[AsnLines];
DROP TABLE [inbound].[Asns];
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingHeaders';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingLines';
END;
");
    }
}
