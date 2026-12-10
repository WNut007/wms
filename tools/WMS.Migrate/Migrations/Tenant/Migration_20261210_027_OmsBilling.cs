using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 3PL billing (tables from _011):
//   - BillableActivities.LineCount: lines in the order, for rate tiers by "LinesPerOrder".
//   - one live billing run per owner and period; one live invoice per run.
//   - lookup of activities by source, so a cancelled receipt can drop its unbilled activity.
// Permissions BILLING.RATE_CARDS / BILLING.INVOICES already exist (_042/_044):
// MANAGER views rate cards and views + approves invoices; ADMIN does everything.
[Migration(20261210027L)]
[Tags("Tenant")]
public class Migration_20261210_027_OmsBilling : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('billing.BillableActivities', 'LineCount') IS NULL
    ALTER TABLE [billing].[BillableActivities] ADD [LineCount] INT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_BillingRuns_Owner_Period')
    CREATE UNIQUE INDEX [UX_BillingRuns_Owner_Period] ON [billing].[BillingRuns] ([OwnerId], [PeriodFrom], [PeriodTo])
        WHERE [Status] <> 'Voided';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Invoices_BillingRun')
    CREATE UNIQUE INDEX [UX_Invoices_BillingRun] ON [billing].[Invoices] ([BillingRunId]) WHERE [Status] <> 'Void';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BillableActivities_Source')
    CREATE INDEX [IX_BillableActivities_Source] ON [billing].[BillableActivities] ([SourceType], [SourceId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BillableActivities_Source')
    DROP INDEX [IX_BillableActivities_Source] ON [billing].[BillableActivities];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Invoices_BillingRun')
    DROP INDEX [UX_Invoices_BillingRun] ON [billing].[Invoices];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_BillingRuns_Owner_Period')
    DROP INDEX [UX_BillingRuns_Owner_Period] ON [billing].[BillingRuns];
IF COL_LENGTH('billing.BillableActivities', 'LineCount') IS NOT NULL
    ALTER TABLE [billing].[BillableActivities] DROP COLUMN [LineCount];");
    }
}
