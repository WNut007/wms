using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Lot values on order lines (Nut007 2026-12-18, mockup lot-attributes #10): the order grid shows the Storer
// template's fields whose OutboundMode is Optional/Required; what is typed there is an allocation filter
// (lot must have Lot1 = x AND Lot2 = y; blank = any). Stored as JSON by FieldKey, same shape as
// inbound.ReceivingLines.LotAttrs, carried draft line -> channel order line -> sales order line.
// Indexes: none new. Allocation still seeks IX_Stock_AllocPool (ProductId, OwnerId, UomId) and checks the
// criteria on the joined inventory.Lots row (PK lookup); the "matching stock" read on the order pane uses
// the same path. Lot search by Lot1 / Lot2 value already has IX_Lots_Attr01 / IX_Lots_Attr02 (migration 090).
[Migration(20261218091L)]
[Tags("Tenant")]
public sealed class Migration_20261218_091_OrderLineLotCriteria : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('outbound.SalesOrderLines', 'LotCriteria') IS NULL
    ALTER TABLE [outbound].[SalesOrderLines] ADD [LotCriteria] NVARCHAR(1000) NULL;
IF COL_LENGTH('oms.ChannelOrderLines', 'LotCriteria') IS NULL
    ALTER TABLE [oms].[ChannelOrderLines] ADD [LotCriteria] NVARCHAR(1000) NULL;
IF COL_LENGTH('oms.OrderDraftLines', 'LotCriteria') IS NULL
    ALTER TABLE [oms].[OrderDraftLines] ADD [LotCriteria] NVARCHAR(1000) NULL;");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF COL_LENGTH('oms.OrderDraftLines', 'LotCriteria') IS NOT NULL ALTER TABLE [oms].[OrderDraftLines] DROP COLUMN [LotCriteria];
IF COL_LENGTH('oms.ChannelOrderLines', 'LotCriteria') IS NOT NULL ALTER TABLE [oms].[ChannelOrderLines] DROP COLUMN [LotCriteria];
IF COL_LENGTH('outbound.SalesOrderLines', 'LotCriteria') IS NOT NULL ALTER TABLE [outbound].[SalesOrderLines] DROP COLUMN [LotCriteria];");
    }
}
