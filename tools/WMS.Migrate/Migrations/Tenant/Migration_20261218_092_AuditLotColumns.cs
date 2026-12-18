using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 090 (Lot attribute 1-10 + field rules + template owner), 091 (order line LotCriteria) and 071
// (Shipments.WarehouseId) added columns to audited tables without rebuilding their audit triggers, so
// changes to those columns never reached audit.ChangeLog. usp_EnableAudit regenerates a trigger from
// the current column list. Tables audited in 'Fields' mode only log listed columns: LotCriteria is added
// to their list first. No schema or index change.
// Guard: WMS.Oms.IntegrationTests AuditTriggerGuardTests fails when any audited column is missing from
// its trigger, so the next migration that forgets this is caught by the test run.
[Migration(20261218092L)]
[Tags("Tenant")]
public class Migration_20261218_092_AuditLotColumns : MigrationBase
{
    private const string AddField = @"
UPDATE audit.AuditConfig SET Fields = Fields + ',LotCriteria'
WHERE TableName = '{0}' AND Mode = 'Fields' AND Fields IS NOT NULL
  AND ',' + REPLACE(Fields, ' ', '') + ',' NOT LIKE '%,LotCriteria,%';";

    private const string Rebuild = @"
IF OBJECT_ID('{0}') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('{0}') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = '{0}';";

    private static readonly string[] Tables =
    {
        "master.LotAttributeTemplates", "master.LotAttributeFields", "inventory.Lots", "inbound.ReceivingLines",
        "outbound.SalesOrderLines", "oms.ChannelOrderLines", "outbound.Shipments",
    };

    public override void Up()
    {
        Execute.Sql(string.Format(AddField, "outbound.SalesOrderLines") + string.Format(AddField, "oms.ChannelOrderLines"));
        foreach (var t in Tables) Execute.Sql(string.Format(Rebuild, t));
    }

    public override void Down()
    {
        Execute.Sql(@"
UPDATE audit.AuditConfig SET Fields = REPLACE(Fields, ',LotCriteria', '')
WHERE TableName IN ('outbound.SalesOrderLines', 'oms.ChannelOrderLines') AND Mode = 'Fields';");
        Execute.Sql(string.Format(Rebuild, "outbound.SalesOrderLines") + string.Format(Rebuild, "oms.ChannelOrderLines"));
    }
}
