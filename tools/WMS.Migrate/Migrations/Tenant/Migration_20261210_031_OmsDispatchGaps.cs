using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Sending orders to the warehouse, the leftovers:
//   - oms.OwnerSettings.AutoAllocate: reserve stock (WMS allocation) as soon as an order
//     reaches the warehouse, and keep retrying while it is short. Default on.
//   - oms.FulfillmentOrders.WmsCancelResult gets two more answers for the two-step cancel:
//     ReturnedToStock (picked stock put back, then cancelled) and Refused (warehouse ships it).
//   - index for the job that retries orders held for stock.
[Migration(20261210031L)]
[Tags("Tenant")]
public class Migration_20261210_031_OmsDispatchGaps : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [oms].[OwnerSettings] ADD [AutoAllocate] BIT NOT NULL CONSTRAINT [DF_OwnerSettings_AutoAllocate] DEFAULT (1);");
        Execute.Sql(@"
ALTER TABLE [oms].[FulfillmentOrders] DROP CONSTRAINT [CK_FulfillmentOrders_WmsCancelResult];
ALTER TABLE [oms].[FulfillmentOrders] ADD CONSTRAINT [CK_FulfillmentOrders_WmsCancelResult]
    CHECK ([WmsCancelResult] IS NULL OR [WmsCancelResult] IN ('Stopped', 'ReturnedToStock', 'AlreadyShipped', 'Refused'));
CREATE INDEX [IX_FulfillmentOrders_CancelQueue] ON [oms].[FulfillmentOrders] ([ChannelOrderId]) INCLUDE ([OwnerId], [SalesOrderId])
    WHERE [Status] = 'CancelRequested';
CREATE INDEX [IX_ChannelOrderHolds_StockRetry] ON [oms].[ChannelOrderHolds] ([ChannelOrderId]) INCLUDE ([CreatedAt], [UpdatedAt])
    WHERE [Status] = 'Open' AND [ReasonCode] IN ('InsufficientStock', 'AwaitingSplitDecision', 'SplitNotAllowed');");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX [IX_ChannelOrderHolds_StockRetry] ON [oms].[ChannelOrderHolds];
DROP INDEX [IX_FulfillmentOrders_CancelQueue] ON [oms].[FulfillmentOrders];
UPDATE [oms].[FulfillmentOrders] SET [WmsCancelResult] = CASE [WmsCancelResult]
    WHEN 'ReturnedToStock' THEN 'Stopped' WHEN 'Refused' THEN 'AlreadyShipped' ELSE [WmsCancelResult] END;
ALTER TABLE [oms].[FulfillmentOrders] DROP CONSTRAINT [CK_FulfillmentOrders_WmsCancelResult];
ALTER TABLE [oms].[FulfillmentOrders] ADD CONSTRAINT [CK_FulfillmentOrders_WmsCancelResult]
    CHECK ([WmsCancelResult] IS NULL OR [WmsCancelResult] IN ('Stopped', 'AlreadyShipped'));
ALTER TABLE [oms].[OwnerSettings] DROP CONSTRAINT [DF_OwnerSettings_AutoAllocate];
ALTER TABLE [oms].[OwnerSettings] DROP COLUMN [AutoAllocate];");
    }
}
