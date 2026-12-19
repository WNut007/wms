using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql), Part C1 + C2: the two additive, nullable
// columns on existing outbound tables. Agreed by the owner on 2026-12-10. Nothing reads
// or writes them yet, so WMS behaviour does not change. Part C3 (placeholder customer,
// multi-carton, cancel after Open, staging vs storage, outbox writes) stays undone until
// each item is decided.
[Migration(20261210019L)]
[Tags("Tenant")]
public class Migration_20261210_019_AddOmsColumnsToOutbound : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"ALTER TABLE [outbound].[SalesOrders] ADD [ShipByDeadline] DATETIME2 NULL;");
        Execute.Sql(@"CREATE INDEX [IX_SalesOrders_ShipByDeadline] ON [outbound].[SalesOrders] ([ShipByDeadline]) WHERE [ShipByDeadline] IS NOT NULL;");
        Execute.Sql(@"ALTER TABLE [outbound].[Shipments] ADD [CarrierId] UNIQUEIDENTIFIER NULL
    CONSTRAINT [FK_Shipments_Carrier] FOREIGN KEY REFERENCES [master].[Carriers] ([Id]);");
    }

    public override void Down()
    {
        Execute.Sql(@"ALTER TABLE [outbound].[Shipments] DROP CONSTRAINT [FK_Shipments_Carrier];");
        Execute.Sql(@"ALTER TABLE [outbound].[Shipments] DROP COLUMN [CarrierId];");
        Execute.Sql(@"DROP INDEX [IX_SalesOrders_ShipByDeadline] ON [outbound].[SalesOrders];");
        Execute.Sql(@"ALTER TABLE [outbound].[SalesOrders] DROP COLUMN [ShipByDeadline];");
    }
}
