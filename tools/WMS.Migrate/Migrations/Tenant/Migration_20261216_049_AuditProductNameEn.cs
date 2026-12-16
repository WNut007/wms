using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 048 added master.Products.NameEn and oms.OwnerSettings.DocLanguage but did not rebuild the audit
// triggers, so changes to those columns never reached audit.ChangeLog. Re-run usp_EnableAudit for both
// tables (it regenerates the trigger from the current column list). No schema or index change.
[Migration(20261216049L)]
[Tags("Tenant")]
public class Migration_20261216_049_AuditProductNameEn : MigrationBase
{
    public override void Up() => Execute.Sql(@"
EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';
IF EXISTS (SELECT 1 FROM audit.AuditConfig WHERE TableName = 'oms.OwnerSettings')
    EXEC [audit].[usp_EnableAudit] @Table = 'oms.OwnerSettings';");

    // Triggers stay valid while the columns exist; 048's Down rebuilds them after dropping the columns.
    public override void Down() { }
}
