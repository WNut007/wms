using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Set 4: report pages /Report/Stock|Orders|Kpi (WmsReportRepository) read one warehouse over a date range.
//   IX_SalesOrders_Wh_CreatedAt     orders created in range per warehouse (orders report); INCLUDE status + deadlines.
//   IX_Shipments_Wh_ShippedAt       shipped per day per warehouse (filtered: ShippedAt IS NOT NULL).
//   IX_StockMovements_Type_At       KPI + stock "last out" read Pick / Putaway / Receive rows by time, then join Stock.
//   IX_PickTasks_CompletedAt        pick accuracy per picker / per week (filtered: completed only).
//   IX_PackTasks_PackedAt           parcels per packer per hour (filtered: packed only).
[Migration(20261219102L)]
[Tags("Tenant")]
public sealed class Migration_20261219_102_ReportIndexes : Migration
{
    private static readonly (string Name, string Table, string Sql)[] Ix =
    {
        ("IX_SalesOrders_Wh_CreatedAt", "outbound.SalesOrders", "([WarehouseId], [CreatedAt]) INCLUDE ([Status], [ShipByDeadline], [RequestedShipDate], [CustomerId])"),
        ("IX_Shipments_Wh_ShippedAt", "outbound.Shipments", "([WarehouseId], [ShippedAt]) INCLUDE ([SalesOrderId]) WHERE [ShippedAt] IS NOT NULL"),
        ("IX_StockMovements_Type_At", "inventory.StockMovements", "([MovementType], [PerformedAt]) INCLUDE ([StockId], [QuantityDelta], [PerformedBy])"),
        ("IX_PickTasks_CompletedAt", "outbound.PickTasks", "([CompletedAt]) INCLUDE ([CompletedBy], [SalesOrderId]) WHERE [CompletedAt] IS NOT NULL"),
        ("IX_PackTasks_PackedAt", "outbound.PackTasks", "([PackedAt]) INCLUDE ([PackedBy], [SalesOrderId]) WHERE [PackedAt] IS NOT NULL"),
    };

    public override void Up()
    {
        foreach (var (n, t, s) in Ix)
            Execute.Sql($"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{n}' AND object_id = OBJECT_ID('{t}')) CREATE INDEX [{n}] ON {t} {s};");
    }

    public override void Down()
    {
        foreach (var (n, t, _) in Ix)
            Execute.Sql($"IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{n}' AND object_id = OBJECT_ID('{t}')) DROP INDEX [{n}] ON {t};");
    }
}
