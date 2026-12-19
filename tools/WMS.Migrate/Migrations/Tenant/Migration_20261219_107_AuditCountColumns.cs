using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 104 (CountPlans) added CountType/Scope/Blind/RecountPct/RecountMinQty/DueDate/Round to counts.CycleCounts and
// CountedBy/At, RecountQuantity/By/At, NeedsRecount to counts.CycleCountLines. Both tables are audited (Mode 'All')
// but their triggers were generated before 104, so the new columns never reached audit.ChangeLog.
// usp_EnableAudit regenerates each trigger from the current column list. No schema or index change.
[Migration(20261219107L)]
[Tags("Tenant")]
public class Migration_20261219_107_AuditCountColumns : MigrationBase
{
    private const string Rebuild = @"
IF OBJECT_ID('{0}') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('{0}') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = '{0}';";

    private static readonly string[] Tables = { "counts.CycleCounts", "counts.CycleCountLines" };

    public override void Up()
    {
        foreach (var t in Tables) Execute.Sql(string.Format(Rebuild, t));
    }

    // Re-running is harmless after 104 is rolled back: the trigger is rebuilt from whatever columns remain.
    public override void Down()
    {
        foreach (var t in Tables) Execute.Sql(string.Format(Rebuild, t));
    }
}
