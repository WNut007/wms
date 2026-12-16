using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// PO + Receive-by-PO screens (Nut007 confirmed mockups 26-30, 2026-12-16).
//
//   inbound.PurchaseOrders
//     SupplierId      the vendor (master.Owners with OwnerType Supplier/VMI); OwnerId stays the Storer.
//     OrderDate       date the PO was raised.
//     ExternalRef     the customer's / supplier's own PO number — EDI 850 / ASN matching key.
//     Source          Manual | EDI | Excel | API, SourceRef = file / message id.
//     OverReceivePct  tolerance: a receipt may exceed the remaining quantity by this % of the line.
//     CloseReason     reason when the PO is closed short.
//     Status gains Draft (not yet confirmed, cannot be received) and ShortClosed (closed with remaining).
//   inbound.PurchaseOrderLines
//     ExpectedQuantity / ReceivedQuantity are BASE units from now on (stock is always base);
//     OrderUomId + OrderQuantity keep the Pack Key unit the user typed. ExpectedLot / ExpectedExpiry
//     come from EDI / ASN and pre-fill the receive grid.
//   inbound.ReceivingHeaders
//     Mode PO | Blind | ASN, BlindReason (required for Blind), OwnerId (Storer of a blind receipt),
//     VehicleRef (truck plate / supplier delivery note).
//   inbound.ReceivingLines
//     EntryUomId + EntryQuantity = what the receiver typed; ReceivedQuantity stays base.
//     ManufactureDate / ExpiryDate = lot dates typed on a Draft (posted lines keep them for display).
//
// Index notes (real queries):
//   IX_PurchaseOrders_Owner_Status   PO list filtered by Storer + status chip counts.
//   IX_PurchaseOrders_Supplier       list filter by supplier.
//   IX_PurchaseOrders_ExternalRef    EDI / ASN lookup by the supplier's PO number; search box.
//   IX_PurchaseOrderLines_Open       F2 PO picker + Receive-by-PO pull: open lines with remaining.
//   IX_ReceivingHeaders_Status       receipt list (status filter, newest first).
[Migration(20261216042L)]
[Tags("Tenant")]
public class Migration_20261216_042_PurchaseOrderDocument : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [inbound].[PurchaseOrders] ADD
    [SupplierId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PurchaseOrders_Supplier] REFERENCES [master].[Owners] ([Id]),
    [OrderDate] DATE NULL,
    [ExternalRef] NVARCHAR(50) NULL,
    [Source] VARCHAR(10) NOT NULL CONSTRAINT [DF_PurchaseOrders_Source] DEFAULT ('Manual'),
    [SourceRef] NVARCHAR(100) NULL,
    [OverReceivePct] DECIMAL(5,2) NOT NULL CONSTRAINT [DF_PurchaseOrders_OverReceivePct] DEFAULT (0),
    [CloseReason] NVARCHAR(500) NULL;

ALTER TABLE [inbound].[PurchaseOrderLines] ADD
    [OrderUomId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PurchaseOrderLines_OrderUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [OrderQuantity] DECIMAL(18,4) NULL,
    [ExpectedLot] NVARCHAR(50) NULL,
    [ExpectedExpiry] DATE NULL;

ALTER TABLE [inbound].[ReceivingHeaders] ADD
    [Mode] VARCHAR(10) NOT NULL CONSTRAINT [DF_ReceivingHeaders_Mode] DEFAULT ('PO'),
    [BlindReason] NVARCHAR(200) NULL,
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingHeaders_Owner] REFERENCES [master].[Owners] ([Id]),
    [VehicleRef] NVARCHAR(100) NULL;

ALTER TABLE [inbound].[ReceivingLines] ADD
    [EntryUomId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingLines_EntryUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [EntryQuantity] DECIMAL(18,4) NULL,
    [ManufactureDate] DATE NULL,
    [ExpiryDate] DATE NULL;
");
        Execute.Sql(@"
ALTER TABLE [inbound].[PurchaseOrders] DROP CONSTRAINT [CK_PurchaseOrders_Status];
ALTER TABLE [inbound].[PurchaseOrders] ADD CONSTRAINT [CK_PurchaseOrders_Status]
    CHECK ([Status] IN ('Draft','Open','Receiving','Closed','ShortClosed','Cancelled'));
ALTER TABLE [inbound].[PurchaseOrders] ADD CONSTRAINT [CK_PurchaseOrders_Source]
    CHECK ([Source] IN ('Manual','EDI','Excel','API'));
ALTER TABLE [inbound].[PurchaseOrders] ADD CONSTRAINT [CK_PurchaseOrders_OverReceivePct]
    CHECK ([OverReceivePct] >= 0 AND [OverReceivePct] <= 100);
ALTER TABLE [inbound].[ReceivingHeaders] ADD CONSTRAINT [CK_ReceivingHeaders_Mode]
    CHECK ([Mode] IN ('PO','Blind','ASN'));

UPDATE h SET h.[Mode] = CASE WHEN h.[PurchaseOrderId] IS NULL THEN 'Blind' ELSE 'PO' END
FROM [inbound].[ReceivingHeaders] h;

CREATE INDEX [IX_PurchaseOrders_Owner_Status] ON [inbound].[PurchaseOrders] ([OwnerId], [Status]) INCLUDE ([ExpectedDate]);
CREATE INDEX [IX_PurchaseOrders_Supplier] ON [inbound].[PurchaseOrders] ([SupplierId]) WHERE [SupplierId] IS NOT NULL;
CREATE INDEX [IX_PurchaseOrders_ExternalRef] ON [inbound].[PurchaseOrders] ([ExternalRef]) WHERE [ExternalRef] IS NOT NULL;
CREATE INDEX [IX_PurchaseOrderLines_Open] ON [inbound].[PurchaseOrderLines] ([PurchaseOrderId])
    INCLUDE ([ExpectedQuantity], [ReceivedQuantity], [ProductId]) WHERE [Status] IN ('Open','PartiallyReceived');
CREATE INDEX [IX_ReceivingHeaders_Status] ON [inbound].[ReceivingHeaders] ([Status], [ReceivedAt] DESC);

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inbound.PurchaseOrders';
    EXEC [audit].[usp_EnableAudit] 'inbound.PurchaseOrderLines';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingHeaders';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingLines';
END;
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IF EXISTS [IX_ReceivingHeaders_Status] ON [inbound].[ReceivingHeaders];
DROP INDEX IF EXISTS [IX_PurchaseOrderLines_Open] ON [inbound].[PurchaseOrderLines];
DROP INDEX IF EXISTS [IX_PurchaseOrders_ExternalRef] ON [inbound].[PurchaseOrders];
DROP INDEX IF EXISTS [IX_PurchaseOrders_Supplier] ON [inbound].[PurchaseOrders];
DROP INDEX IF EXISTS [IX_PurchaseOrders_Owner_Status] ON [inbound].[PurchaseOrders];

ALTER TABLE [inbound].[ReceivingHeaders] DROP CONSTRAINT [CK_ReceivingHeaders_Mode];
ALTER TABLE [inbound].[PurchaseOrders] DROP CONSTRAINT [CK_PurchaseOrders_OverReceivePct];
ALTER TABLE [inbound].[PurchaseOrders] DROP CONSTRAINT [CK_PurchaseOrders_Source];
UPDATE [inbound].[PurchaseOrders] SET [Status] = 'Open' WHERE [Status] = 'Draft';
UPDATE [inbound].[PurchaseOrders] SET [Status] = 'Closed' WHERE [Status] = 'ShortClosed';
ALTER TABLE [inbound].[PurchaseOrders] DROP CONSTRAINT [CK_PurchaseOrders_Status];
ALTER TABLE [inbound].[PurchaseOrders] ADD CONSTRAINT [CK_PurchaseOrders_Status]
    CHECK ([Status] IN ('Open','Receiving','Closed','Cancelled'));

ALTER TABLE [inbound].[ReceivingLines] DROP CONSTRAINT [FK_ReceivingLines_EntryUom];
ALTER TABLE [inbound].[ReceivingLines] DROP COLUMN [EntryUomId], [EntryQuantity], [ManufactureDate], [ExpiryDate];
ALTER TABLE [inbound].[ReceivingHeaders] DROP CONSTRAINT [FK_ReceivingHeaders_Owner], [DF_ReceivingHeaders_Mode];
ALTER TABLE [inbound].[ReceivingHeaders] DROP COLUMN [Mode], [BlindReason], [OwnerId], [VehicleRef];
ALTER TABLE [inbound].[PurchaseOrderLines] DROP CONSTRAINT [FK_PurchaseOrderLines_OrderUom];
ALTER TABLE [inbound].[PurchaseOrderLines] DROP COLUMN [OrderUomId], [OrderQuantity], [ExpectedLot], [ExpectedExpiry];
ALTER TABLE [inbound].[PurchaseOrders] DROP CONSTRAINT [FK_PurchaseOrders_Supplier], [DF_PurchaseOrders_Source], [DF_PurchaseOrders_OverReceivePct];
ALTER TABLE [inbound].[PurchaseOrders] DROP COLUMN [SupplierId], [OrderDate], [ExternalRef], [Source], [SourceRef], [OverReceivePct], [CloseReason];

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inbound.PurchaseOrders';
    EXEC [audit].[usp_EnableAudit] 'inbound.PurchaseOrderLines';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingHeaders';
    EXEC [audit].[usp_EnableAudit] 'inbound.ReceivingLines';
END;
");
    }
}
