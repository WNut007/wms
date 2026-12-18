using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Speed review 2026-12-17: the outbound order list (/Outbound/Orders) filters by warehouse + status tab and sorts by
// ShipByDeadline ASC, OrderDate DESC, SoNumber DESC. IX_SalesOrders_Warehouse (WarehouseId, Status) made SQL sort every
// order of the tab before taking 50. Replacing it with the same leading keys + the sort keys lets the page and the counts
// read straight from the index (300k orders test: shipped tab 65 -> 34 ms, search 420 -> 200 ms).
// Same leading keys, so every query that used IX_SalesOrders_Warehouse (dashboard counts, allocation preview) still seeks.
[Migration(20261217070L)]
[Tags("Tenant")]
public sealed class Migration_20261217_070_SalesOrderListIndex : Migration
{
    public override void Up() => Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SalesOrders_Warehouse' AND object_id = OBJECT_ID('outbound.SalesOrders'))
    DROP INDEX [IX_SalesOrders_Warehouse] ON [outbound].[SalesOrders];
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SalesOrders_Wh_Status_ShipBy' AND object_id = OBJECT_ID('outbound.SalesOrders'))
    CREATE INDEX [IX_SalesOrders_Wh_Status_ShipBy] ON [outbound].[SalesOrders]
        ([WarehouseId], [Status], [ShipByDeadline], [OrderDate] DESC, [SoNumber] DESC);");

    public override void Down() => Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SalesOrders_Wh_Status_ShipBy' AND object_id = OBJECT_ID('outbound.SalesOrders'))
    DROP INDEX [IX_SalesOrders_Wh_Status_ShipBy] ON [outbound].[SalesOrders];
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SalesOrders_Warehouse' AND object_id = OBJECT_ID('outbound.SalesOrders'))
    CREATE INDEX [IX_SalesOrders_Warehouse] ON [outbound].[SalesOrders] ([WarehouseId], [Status]);");
}
