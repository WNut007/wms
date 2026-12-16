using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Loading + Shipping (Nut007 2026-12-16 "ok" on mockups 44-53; docks are warehouse master data).
//
//   outbound.Shipments   one per packed order (UX_Shipments_SalesOrder). Status widened:
//                        Pending (packed, waiting label/tracking) -> Ready -> Loading -> Loaded -> Shipped -> Delivered,
//                        Problem (delivery failed), Cancelled. New: LoadId (the truck trip), ReadyAt, LabelPrintedAt,
//                        DeliveredAt, ProblemAt/ProblemNote.
//   outbound.Loads       truck trip (LD-yyMM-nnnn): a carrier pick-up or an own-truck route, at a dock
//                        (master.WarehouseDocks), with plate/driver/seal/cut-off. Planned -> Loading -> Closed ->
//                        Departed, or Cancelled. Departing ships every order on it.
//   outbound.Cartons     LoadedAt/LoadedBy = scanned onto the truck (the carton's load = its shipment's load).
//   Backfill: a shipment for every Packed sales order that has none (carrier + tracking from the OMS order/parcel).
//
// Index notes (real queries):
//   UX_Loads_No                    open / search a load by number.
//   IX_Loads_Wh_Status             loads list per warehouse by status, ordered by cut-off; status chips.
//   IX_Shipments_Load              orders + cartons of one load (filtered: on a load).
//   IX_Shipments_Status_Carrier    "ready for this carrier and not on a load" (create-load preview, scan auto-add),
//                                  shipments list by status tab.
//   Cartons by shipment            existing IX_Cartons_Shipment.
[Migration(20261216046L)]
[Tags("Tenant")]
public class Migration_20261216_046_OutboundLoadsAndShipping : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [outbound].[Loads] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_Loads] PRIMARY KEY CONSTRAINT [DF_Loads_Id] DEFAULT (NEWSEQUENTIALID()),
    [LoadNumber] VARCHAR(20) NOT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_Loads_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [DockId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_Dock] REFERENCES [master].[WarehouseDocks] ([Id]),
    [Kind] VARCHAR(10) NOT NULL CONSTRAINT [DF_Loads_Kind] DEFAULT ('carrier'),
    [CarrierName] NVARCHAR(100) NOT NULL,
    [Route] NVARCHAR(200) NULL,
    [Plate] NVARCHAR(20) NULL,
    [Driver] NVARCHAR(100) NULL,
    [Phone] VARCHAR(30) NULL,
    [Seal] VARCHAR(30) NULL,
    [CutOffAt] DATETIME2 NULL,
    [Status] VARCHAR(12) NOT NULL CONSTRAINT [DF_Loads_Status] DEFAULT ('Planned'),
    [StartedAt] DATETIME2 NULL,
    [StartedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_StartedBy] REFERENCES [security].[Users] ([Id]),
    [ClosedAt] DATETIME2 NULL,
    [ClosedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_ClosedBy] REFERENCES [security].[Users] ([Id]),
    [DepartedAt] DATETIME2 NULL,
    [DepartedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_DepartedBy] REFERENCES [security].[Users] ([Id]),
    [CancelledAt] DATETIME2 NULL,
    [CancelledBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_CancelledBy] REFERENCES [security].[Users] ([Id]),
    [CancelReason] NVARCHAR(300) NULL,
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_Loads_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2 NULL,
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Loads_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version] INT NOT NULL CONSTRAINT [DF_Loads_Version] DEFAULT (1),
    CONSTRAINT [CK_Loads_Kind] CHECK ([Kind] IN ('carrier','route')),
    CONSTRAINT [CK_Loads_Status] CHECK ([Status] IN ('Planned','Loading','Closed','Departed','Cancelled'))
);
CREATE UNIQUE INDEX [UX_Loads_No] ON [outbound].[Loads] ([LoadNumber]);
CREATE INDEX [IX_Loads_Wh_Status] ON [outbound].[Loads] ([WarehouseId], [Status], [CutOffAt]) INCLUDE ([CarrierName], [DockId]);

ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [CK_Shipments_Status];
ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [CK_Shipments_AuditMatchesStatus];
ALTER TABLE [outbound].[Shipments] ADD
    [LoadId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Shipments_Load] REFERENCES [outbound].[Loads] ([Id]),
    [ReadyAt] DATETIME2 NULL,
    [LabelPrintedAt] DATETIME2 NULL,
    [DeliveredAt] DATETIME2 NULL,
    [ProblemAt] DATETIME2 NULL,
    [ProblemNote] NVARCHAR(500) NULL;
");
        Execute.Sql(@"
ALTER TABLE [outbound].[Shipments] ADD CONSTRAINT [CK_Shipments_Status]
    CHECK ([Status] IN ('Pending','Ready','Loading','Loaded','Shipped','Delivered','Problem','Cancelled'));
ALTER TABLE [outbound].[Shipments] ADD CONSTRAINT [CK_Shipments_AuditMatchesStatus]
    CHECK (([Status] = 'Cancelled' AND [CancelledAt] IS NOT NULL)
        OR ([Status] <> 'Cancelled' AND [CancelledAt] IS NULL AND ([Status] NOT IN ('Shipped','Delivered') OR [ShippedAt] IS NOT NULL)));
CREATE INDEX [IX_Shipments_Load] ON [outbound].[Shipments] ([LoadId]) WHERE [LoadId] IS NOT NULL;
CREATE INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments] ([Status], [CarrierName]) INCLUDE ([LoadId], [SalesOrderId]);

ALTER TABLE [outbound].[Cartons] ADD
    [LoadedAt] DATETIME2 NULL,
    [LoadedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Cartons_LoadedBy] REFERENCES [security].[Users] ([Id]);
");
        // Shipment for every packed order that has none.
        Execute.Sql(@"
DECLARE @p VARCHAR(9) = 'SHP-' + FORMAT(SYSUTCDATETIME(), 'yyMM') + '-';
DECLARE @n INT = ISNULL((SELECT MAX(TRY_CAST(RIGHT(ShipmentNumber, 4) AS INT)) FROM outbound.Shipments WHERE ShipmentNumber LIKE @p + '%'), 0);
INSERT INTO outbound.Shipments (Id, ShipmentNumber, SalesOrderId, Status, CarrierName, TrackingNumber, GeneratedAt, ReadyAt, CreatedAt)
SELECT NEWID(), @p + RIGHT('0000' + CAST(@n + ROW_NUMBER() OVER (ORDER BY so.SoNumber) AS VARCHAR(10)), 4), so.Id,
       CASE WHEN x.Trk IS NOT NULL THEN 'Ready' ELSE 'Pending' END, x.Carrier, x.Trk, SYSUTCDATETIME(),
       CASE WHEN x.Trk IS NOT NULL THEN SYSUTCDATETIME() END, SYSUTCDATETIME()
FROM outbound.SalesOrders so
OUTER APPLY (SELECT TOP 1 COALESCE(fo.CarrierName, co.PlatformCarrierName) AS Carrier,
                    (SELECT TOP 1 p.TrackingNumber FROM shipping.Parcels p WHERE p.FulfillmentOrderId = fo.Id AND p.TrackingNumber IS NOT NULL ORDER BY p.CreatedAt) AS Trk
             FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
             WHERE fo.SalesOrderId = so.Id) x
WHERE so.Status = 'Packed' AND NOT EXISTS (SELECT 1 FROM outbound.Shipments s WHERE s.SalesOrderId = so.Id);

UPDATE c SET ShipmentId = s.Id
FROM outbound.Cartons c JOIN outbound.PackTasks pt ON pt.Id = c.PackTaskId
JOIN outbound.Shipments s ON s.SalesOrderId = pt.SalesOrderId
WHERE c.ShipmentId IS NULL AND c.Status = 'Closed';

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'outbound.Shipments';
    EXEC [audit].[usp_EnableAudit] 'outbound.Cartons';
END;
");
    }

    public override void Down()
    {
        Execute.Sql(@"
ALTER TABLE [outbound].[Cartons] DROP CONSTRAINT [FK_Cartons_LoadedBy];
ALTER TABLE [outbound].[Cartons] DROP COLUMN [LoadedAt], [LoadedBy];
DROP INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments];
DROP INDEX [IX_Shipments_Load] ON [outbound].[Shipments];
ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [CK_Shipments_AuditMatchesStatus];
ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [CK_Shipments_Status];
ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [FK_Shipments_Load];
ALTER TABLE [outbound].[Shipments] DROP COLUMN [LoadId], [ReadyAt], [LabelPrintedAt], [DeliveredAt], [ProblemAt], [ProblemNote];
DROP TABLE [outbound].[Loads];
");
        Execute.Sql(@"
UPDATE [outbound].[Shipments] SET [Status] = 'Shipped' WHERE [Status] IN ('Delivered','Problem') AND [ShippedAt] IS NOT NULL;
UPDATE [outbound].[Shipments] SET [Status] = 'Pending' WHERE [Status] NOT IN ('Pending','Shipped','Cancelled');
ALTER TABLE [outbound].[Shipments] ADD CONSTRAINT [CK_Shipments_Status] CHECK ([Status] IN ('Pending','Shipped','Cancelled'));
ALTER TABLE [outbound].[Shipments] ADD CONSTRAINT [CK_Shipments_AuditMatchesStatus]
    CHECK (([Status] = 'Pending' AND [ShippedAt] IS NULL AND [CancelledAt] IS NULL)
        OR ([Status] = 'Shipped' AND [ShippedAt] IS NOT NULL AND [CancelledAt] IS NULL)
        OR ([Status] = 'Cancelled' AND [CancelledAt] IS NOT NULL AND [ShippedAt] IS NULL));
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'outbound.Shipments';
    EXEC [audit].[usp_EnableAudit] 'outbound.Cartons';
END;
");
    }
}
