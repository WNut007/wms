using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 140 created master.PrintTemplates without an audit.AuditConfig row, so print form edits (show/hide,
// captions, paper, density; standard or per Storer) left no history in audit.ChangeLog.
// Mode 'All' (one row per DocKey/Storer, edited rarely), labelled by DocKey. No schema or index change.
[Migration(20261219141L)]
[Tags("Tenant")]
public class Migration_20261219_141_AuditPrintTemplates : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF OBJECT_ID('audit.AuditConfig') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM audit.AuditConfig WHERE TableName = 'master.PrintTemplates')
    INSERT INTO audit.AuditConfig (TableName, Mode, LabelColumn) VALUES ('master.PrintTemplates', 'All', 'DocKey');
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'master.PrintTemplates';");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF OBJECT_ID('audit.AuditConfig') IS NOT NULL DELETE FROM audit.AuditConfig WHERE TableName = 'master.PrintTemplates';
DROP TRIGGER IF EXISTS [master].[TR_PrintTemplates_Audit];");
    }
}
