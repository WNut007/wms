using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Virtual kit (BOM) on order lines. An order line for a virtual kit is exploded when it is entered:
// one Kit line (the "master group", carries the price, never allocated) + one Component line per
// BOM line (ParentLineId -> the Kit line, quantity = kit quantity x QtyPerKit in the component's base
// unit). BomId keeps the BOM version used at explode time; PriceShare = % of the kit price (returns /
// tax documents). Same columns on the order entry draft, the OMS order and the WMS sales order.
//
// Indexes: children of a kit are read by (parent) -> filtered IX_*_Parent on ParentLineId only where
// set (most lines are plain items, so the indexes stay small).
[Migration(20261219103L)]
[Tags("Tenant")]
public class Migration_20261219_103_OrderLineKits : MigrationBase
{
    private const string Rebuild = @"
IF OBJECT_ID('{0}') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('{0}') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = '{0}';";

    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE oms.OrderDraftLines ADD
    LineKind     VARCHAR(10)      NOT NULL CONSTRAINT DF_OrderDraftLines_LineKind DEFAULT ('Item'),
    ParentLineId BIGINT           NULL,
    BomId        UNIQUEIDENTIFIER NULL,
    QtyPerKit    DECIMAL(18,6)    NULL,
    PriceShare   DECIMAL(9,4)     NULL,
    CONSTRAINT CK_OrderDraftLines_LineKind CHECK (LineKind IN ('Item','Kit','Component')),
    CONSTRAINT CK_OrderDraftLines_Parent CHECK ((LineKind = 'Component' AND ParentLineId IS NOT NULL) OR (LineKind <> 'Component' AND ParentLineId IS NULL));");
        Execute.Sql(@"
CREATE INDEX IX_OrderDraftLines_Parent ON oms.OrderDraftLines (ParentLineId) INCLUDE (QtyPerKit) WHERE ParentLineId IS NOT NULL;

ALTER TABLE oms.ChannelOrderLines ADD
    LineKind     VARCHAR(10)      NOT NULL CONSTRAINT DF_ChannelOrderLines_LineKind DEFAULT ('Item'),
    ParentLineId UNIQUEIDENTIFIER NULL CONSTRAINT FK_ChannelOrderLines_Parent REFERENCES oms.ChannelOrderLines (Id),
    BomId        UNIQUEIDENTIFIER NULL,
    QtyPerKit    DECIMAL(18,6)    NULL,
    PriceShare   DECIMAL(9,4)     NULL,
    CONSTRAINT CK_ChannelOrderLines_LineKind CHECK (LineKind IN ('Item','Kit','Component'));");
        Execute.Sql(@"
CREATE INDEX IX_ChannelOrderLines_Parent ON oms.ChannelOrderLines (ParentLineId) INCLUDE (QtyPerKit) WHERE ParentLineId IS NOT NULL;

ALTER TABLE outbound.SalesOrderLines ADD
    LineKind       VARCHAR(10)      NOT NULL CONSTRAINT DF_SalesOrderLines_LineKind DEFAULT ('Item'),
    KitProductId   UNIQUEIDENTIFIER NULL,
    KitGroupNo     INT              NULL,
    KitQuantity    DECIMAL(18,4)    NULL,
    QtyPerKit      DECIMAL(18,6)    NULL,
    CONSTRAINT CK_SalesOrderLines_LineKind CHECK (LineKind IN ('Item','Component')),
    CONSTRAINT CK_SalesOrderLines_Kit CHECK ((LineKind = 'Component' AND KitProductId IS NOT NULL AND KitGroupNo IS NOT NULL) OR (LineKind = 'Item' AND KitProductId IS NULL));");
        Execute.Sql(@"
CREATE INDEX IX_SalesOrderLines_Kit ON outbound.SalesOrderLines (SalesOrderId, KitGroupNo) INCLUDE (KitProductId, KitQuantity, QtyPerKit, OrderedQuantity, AllocatedQuantity, PickedQuantity) WHERE KitGroupNo IS NOT NULL;");
        foreach (var t in new[] { "oms.ChannelOrderLines", "outbound.SalesOrderLines" }) Execute.Sql(string.Format(Rebuild, t));
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IX_SalesOrderLines_Kit ON outbound.SalesOrderLines;
ALTER TABLE outbound.SalesOrderLines DROP CONSTRAINT CK_SalesOrderLines_Kit, CK_SalesOrderLines_LineKind, DF_SalesOrderLines_LineKind;
ALTER TABLE outbound.SalesOrderLines DROP COLUMN LineKind, KitProductId, KitGroupNo, KitQuantity, QtyPerKit;
DROP INDEX IX_ChannelOrderLines_Parent ON oms.ChannelOrderLines;
ALTER TABLE oms.ChannelOrderLines DROP CONSTRAINT FK_ChannelOrderLines_Parent, CK_ChannelOrderLines_LineKind, DF_ChannelOrderLines_LineKind;
ALTER TABLE oms.ChannelOrderLines DROP COLUMN LineKind, ParentLineId, BomId, QtyPerKit, PriceShare;
DROP INDEX IX_OrderDraftLines_Parent ON oms.OrderDraftLines;
ALTER TABLE oms.OrderDraftLines DROP CONSTRAINT CK_OrderDraftLines_Parent, CK_OrderDraftLines_LineKind, DF_OrderDraftLines_LineKind;
ALTER TABLE oms.OrderDraftLines DROP COLUMN LineKind, ParentLineId, BomId, QtyPerKit, PriceShare;");
        foreach (var t in new[] { "oms.ChannelOrderLines", "outbound.SalesOrderLines" }) Execute.Sql(string.Format(Rebuild, t));
    }
}
