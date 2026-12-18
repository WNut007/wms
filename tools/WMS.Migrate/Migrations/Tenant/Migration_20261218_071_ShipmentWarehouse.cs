using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Speed review 2026-12-18: outbound.Shipments had no WarehouseId, so the shipment list, its tab counts and its total
// joined every shipment to outbound.SalesOrders just to filter by warehouse (300k shipments: 350-700 ms per call).
// WarehouseId is copied from the sales order on insert (it never changes) and IX_Shipments_Wh_Status serves the list
// filter, the per-status counts and the carrier / load filters without touching SalesOrders.
// IX_Shipments_Tracking: a scanned or typed tracking number is looked up exactly before any contains-search.
// CarrierName VARCHAR(50) -> NVARCHAR(100) like outbound.Loads.CarrierName: Thai carrier names (e.g. the own-truck
// name "รถบริษัท") were stored as "????" and never matched a load or the carrier filter again.
[Migration(20261218071L)]
[Tags("Tenant")]
public sealed class Migration_20261218_071_ShipmentWarehouse : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('outbound.Shipments', 'WarehouseId') IS NULL
    ALTER TABLE [outbound].[Shipments] ADD [WarehouseId] UNIQUEIDENTIFIER NULL;");
        Execute.Sql(@"
UPDATE s SET WarehouseId = so.WarehouseId
FROM [outbound].[Shipments] s JOIN [outbound].[SalesOrders] so ON so.Id = s.SalesOrderId
WHERE s.WarehouseId IS NULL;");
        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Status_Carrier' AND object_id = OBJECT_ID('outbound.Shipments'))
    DROP INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments];
ALTER TABLE [outbound].[Shipments] ALTER COLUMN [CarrierName] NVARCHAR(100) NULL;
CREATE INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments] ([Status], [CarrierName]) INCLUDE ([LoadId], [SalesOrderId]);
ALTER TABLE [outbound].[Shipments] ALTER COLUMN [WarehouseId] UNIQUEIDENTIFIER NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Shipments_Warehouse')
    ALTER TABLE [outbound].[Shipments] ADD CONSTRAINT [FK_Shipments_Warehouse]
        FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Wh_Status' AND object_id = OBJECT_ID('outbound.Shipments'))
    CREATE INDEX [IX_Shipments_Wh_Status] ON [outbound].[Shipments] ([WarehouseId], [Status], [ShippedAt] DESC)
        INCLUDE ([CarrierName], [LoadId], [SalesOrderId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Tracking' AND object_id = OBJECT_ID('outbound.Shipments'))
    CREATE INDEX [IX_Shipments_Tracking] ON [outbound].[Shipments] ([TrackingNumber]) WHERE [TrackingNumber] IS NOT NULL;");
    }

    public override void Down() => Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Tracking' AND object_id = OBJECT_ID('outbound.Shipments'))
    DROP INDEX [IX_Shipments_Tracking] ON [outbound].[Shipments];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Wh_Status' AND object_id = OBJECT_ID('outbound.Shipments'))
    DROP INDEX [IX_Shipments_Wh_Status] ON [outbound].[Shipments];
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Shipments_Warehouse')
    ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [FK_Shipments_Warehouse];
IF COL_LENGTH('outbound.Shipments', 'WarehouseId') IS NOT NULL
    ALTER TABLE [outbound].[Shipments] DROP COLUMN [WarehouseId];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Shipments_Status_Carrier' AND object_id = OBJECT_ID('outbound.Shipments'))
    DROP INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments];
ALTER TABLE [outbound].[Shipments] ALTER COLUMN [CarrierName] VARCHAR(50) NULL;
CREATE INDEX [IX_Shipments_Status_Carrier] ON [outbound].[Shipments] ([Status], [CarrierName]) INCLUDE ([LoadId], [SalesOrderId]);");
}
