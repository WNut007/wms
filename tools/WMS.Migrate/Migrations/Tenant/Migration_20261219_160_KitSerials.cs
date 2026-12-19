using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Kitting v2 step 1 (Nut007 2026-12-19): serials of parts and kits inside kitting / de-kitting work orders.
// A part whose SKU tracks serials (any serial rule on its InventoryPolicy) must be scanned in each batch, one serial per
// unit used or scrapped; a kit whose SKU records serials at receive gets its serials scanned when it is made.
// Scans are saved on the server at once as Draft rows (same save model as receive / pick); the batch turns them Done:
//   Use   part built into the kit           SerialNumbers -> 'InKit'        movement KitUse
//   Scrap part damaged while building       -> 'Scrapped'                  movement Scrap
//   Make  serial of a kit made              new SerialNumbers 'InStock' (ReceivedVia 'Kit') at the output location
//   Take  kit serial taken apart (de-kit)   -> 'Dismantled'                movement KitBreak
//   Back  part serial returned by a de-kit  -> 'InStock' at the return location, movement KitReturn
// Parts and kit of one batch share OutputId, so a kit serial leads to its part serials (a de-kit of a one-kit batch
// fills the part serials by itself).
// Indexes (real queries):
// - PK (WorkOrderId, ProductId, SerialNo): panel list / counts per line + kind, idempotent re-send of a scan, batch apply.
// - UX_KitSerials_Draft (OwnerId, ProductId, SerialNo) WHERE Status = 'Draft': one serial cannot sit in two work orders.
// - IX_KitSerials_Serial (SerialId) INCLUDE (Kind, Status, OutputId, WorkOrderId) WHERE SerialId IS NOT NULL: serial
//   history page "which work order used / made this serial".
// - IX_KitSerials_Output (OutputId, Kind) INCLUDE (SerialId, ProductId) WHERE OutputId IS NOT NULL: kit serial -> parts.
[Migration(20261219160L)]
[Tags("Tenant")]
public sealed class Migration_20261219_160_KitSerials : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_Status];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_Status] CHECK ([Status] IN
    ('InStock','Allocated','Picked','Packed','Shipped','Returned','Quarantine','Blocked','Scrapped','InKit','Dismantled'));
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_ReceivedVia];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_ReceivedVia] CHECK ([ReceivedVia] IN
    ('Receive','Pack','Pick','Import','Adjust','Kit'));
ALTER TABLE [inventory].[SerialMovements] DROP CONSTRAINT [CK_SerialMovements_Action];
ALTER TABLE [inventory].[SerialMovements] ADD CONSTRAINT [CK_SerialMovements_Action] CHECK ([Action] IN
    ('Receive','Putaway','Pick','Unpick','Pack','Unpack','Ship','Return','Reactivate','Block','Unblock','Adjust','Scrap',
     'KitUse','KitMake','KitBreak','KitReturn'));");

        Execute.Sql(@"
IF OBJECT_ID('inventory.KitSerials') IS NULL
BEGIN
CREATE TABLE [inventory].[KitSerials] (
    [WorkOrderId]     UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitSerials_WorkOrder] REFERENCES [inventory].[KitWorkOrders] ([Id]),
    [ProductId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitSerials_Product] REFERENCES [master].[Products] ([Id]),
    [SerialNo]        NVARCHAR(100)    NOT NULL,
    [OwnerId]         UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_KitSerials_Owner] REFERENCES [master].[Owners] ([Id]),
    [WorkOrderLineId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitSerials_Line] REFERENCES [inventory].[KitWorkOrderLines] ([Id]),
    [Kind]            VARCHAR(5)       NOT NULL CONSTRAINT [CK_KitSerials_Kind] CHECK ([Kind] IN ('Use','Scrap','Make','Take','Back')),
    [Status]          VARCHAR(5)       NOT NULL CONSTRAINT [CK_KitSerials_Status] CHECK ([Status] IN ('Draft','Done')),
    [SerialId]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitSerials_Serial] REFERENCES [inventory].[SerialNumbers] ([Id]),
    [OutputId]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitSerials_Output] REFERENCES [inventory].[KitWorkOrderOutputs] ([Id]),
    [Warning]         NVARCHAR(200)    NULL,
    [DeviceId]        VARCHAR(100)     NULL,
    [ScannedBy]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitSerials_User] REFERENCES [security].[Users] ([Id]),
    [ScannedAt]       DATETIME2        NOT NULL CONSTRAINT [DF_KitSerials_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_KitSerials] PRIMARY KEY CLUSTERED ([WorkOrderId], [ProductId], [SerialNo])
);
CREATE UNIQUE INDEX [UX_KitSerials_Draft] ON [inventory].[KitSerials] ([OwnerId], [ProductId], [SerialNo])
    INCLUDE ([WorkOrderId], [Kind]) WHERE [Status] = 'Draft';
CREATE INDEX [IX_KitSerials_Serial] ON [inventory].[KitSerials] ([SerialId])
    INCLUDE ([Kind], [Status], [OutputId], [WorkOrderId]) WHERE [SerialId] IS NOT NULL;
CREATE INDEX [IX_KitSerials_Output] ON [inventory].[KitSerials] ([OutputId], [Kind])
    INCLUDE ([SerialId], [ProductId]) WHERE [OutputId] IS NOT NULL;
END");
    }

    public override void Down() => Execute.Sql(@"
DROP TABLE IF EXISTS [inventory].[KitSerials];
ALTER TABLE [inventory].[SerialMovements] DROP CONSTRAINT [CK_SerialMovements_Action];
ALTER TABLE [inventory].[SerialMovements] ADD CONSTRAINT [CK_SerialMovements_Action] CHECK ([Action] IN
    ('Receive','Putaway','Pick','Unpick','Pack','Unpack','Ship','Return','Reactivate','Block','Unblock','Adjust','Scrap'));
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_ReceivedVia];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_ReceivedVia] CHECK ([ReceivedVia] IN
    ('Receive','Pack','Pick','Import','Adjust'));
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_Status];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_Status] CHECK ([Status] IN
    ('InStock','Allocated','Picked','Packed','Shipped','Returned','Quarantine','Blocked','Scrapped'));");
}
