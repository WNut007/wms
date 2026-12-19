using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Speed review 2026-12-19: oms.FulfillmentOrders had two indexes on the same key and filter —
// UX_FulfillmentOrders_SalesOrder (unique, SalesOrderId WHERE NOT NULL) and IX_FulfillmentOrders_SalesOrder
// (same key + INCLUDE ChannelOrderId, added by 036 for the SO -> channel order lookup). One unique index with the
// INCLUDE serves both the uniqueness rule and the covered lookup, so every fulfillment insert/update maintains one
// index less.
[Migration(20261219180L)]
[Tags("Tenant")]
public sealed class Migration_20261219_180_FulfillmentSoIndex : Migration
{
    public override void Up() => Execute.Sql(@"
CREATE UNIQUE INDEX [UX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders] ([SalesOrderId]) INCLUDE ([ChannelOrderId])
    WHERE [SalesOrderId] IS NOT NULL WITH (DROP_EXISTING = ON);
DROP INDEX IF EXISTS [IX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders];");

    public override void Down() => Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FulfillmentOrders_SalesOrder' AND object_id = OBJECT_ID('oms.FulfillmentOrders'))
    CREATE INDEX [IX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders] ([SalesOrderId]) INCLUDE ([ChannelOrderId]) WHERE [SalesOrderId] IS NOT NULL;
CREATE UNIQUE INDEX [UX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders] ([SalesOrderId])
    WHERE [SalesOrderId] IS NOT NULL WITH (DROP_EXISTING = ON);");
}
