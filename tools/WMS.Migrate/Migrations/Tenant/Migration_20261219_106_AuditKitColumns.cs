using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Migration 103 added virtual-kit columns to oms.ChannelOrderLines and outbound.SalesOrderLines.
// Both tables are audited in 'Fields' mode, which only logs listed columns: add the kit columns
// to audit.AuditConfig.Fields and rebuild the two triggers so the history records them.
[Migration(20261219106L)]
[Tags("Tenant")]
public class Migration_20261219_106_AuditKitColumns : MigrationBase
{
    private const string AddField = @"
UPDATE audit.AuditConfig SET Fields = Fields + ',{1}'
WHERE TableName = '{0}' AND Mode = 'Fields' AND Fields IS NOT NULL
  AND ',' + REPLACE(Fields, ' ', '') + ',' NOT LIKE '%,{1},%';";

    private const string Rebuild = @"
IF OBJECT_ID('{0}') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('{0}') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = '{0}';";

    private static readonly (string Table, string[] Cols)[] Kit =
    {
        ("oms.ChannelOrderLines", new[] { "LineKind", "ParentLineId", "BomId", "QtyPerKit", "PriceShare" }),
        ("outbound.SalesOrderLines", new[] { "LineKind", "KitProductId", "KitGroupNo", "KitQuantity", "QtyPerKit" }),
    };

    public override void Up()
    {
        foreach (var (t, cols) in Kit)
        {
            foreach (var c in cols) Execute.Sql(string.Format(AddField, t, c));
            Execute.Sql(string.Format(Rebuild, t));
        }
    }

    public override void Down()
    {
        foreach (var (t, cols) in Kit)
        {
            foreach (var c in cols)
                Execute.Sql($"UPDATE audit.AuditConfig SET Fields = REPLACE(Fields, ',{c}', '') WHERE TableName = '{t}' AND Mode = 'Fields';");
            Execute.Sql(string.Format(Rebuild, t));
        }
    }
}
