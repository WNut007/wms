using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// 3PL credit notes against an issued service invoice (billing.CreditNotes from _011):
//   - IssueDate (Bangkok date printed on the note), optional InvoiceLineNumber it credits,
//     WhtAmount (withholding the owner no longer deducts), VoidReason, and a lookup by invoice.
[Migration(20261210033L)]
[Tags("Tenant")]
public class Migration_20261210_033_OmsBillingCreditNotes : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('billing.CreditNotes', 'IssueDate') IS NULL
    ALTER TABLE [billing].[CreditNotes] ADD [IssueDate] DATE NULL;
IF COL_LENGTH('billing.CreditNotes', 'InvoiceLineNumber') IS NULL
    ALTER TABLE [billing].[CreditNotes] ADD [InvoiceLineNumber] INT NULL;
IF COL_LENGTH('billing.CreditNotes', 'WhtAmount') IS NULL
    ALTER TABLE [billing].[CreditNotes] ADD [WhtAmount] DECIMAL(18,2) NOT NULL CONSTRAINT [DF_CreditNotes_WhtAmount] DEFAULT (0);
IF COL_LENGTH('billing.CreditNotes', 'VoidReason') IS NULL
    ALTER TABLE [billing].[CreditNotes] ADD [VoidReason] NVARCHAR(500) NULL;");
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_CreditNotes_Amount')
    ALTER TABLE [billing].[CreditNotes] ADD CONSTRAINT [CK_CreditNotes_Amount] CHECK ([Amount] > 0 AND [VatAmount] >= 0 AND [WhtAmount] >= 0);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CreditNotes_Invoice')
    CREATE INDEX [IX_CreditNotes_Invoice] ON [billing].[CreditNotes] ([InvoiceId], [Status]);");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CreditNotes_Invoice')
    DROP INDEX [IX_CreditNotes_Invoice] ON [billing].[CreditNotes];
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_CreditNotes_Amount')
    ALTER TABLE [billing].[CreditNotes] DROP CONSTRAINT [CK_CreditNotes_Amount];
IF COL_LENGTH('billing.CreditNotes', 'VoidReason') IS NOT NULL
    ALTER TABLE [billing].[CreditNotes] DROP COLUMN [VoidReason];
IF COL_LENGTH('billing.CreditNotes', 'WhtAmount') IS NOT NULL
BEGIN
    ALTER TABLE [billing].[CreditNotes] DROP CONSTRAINT [DF_CreditNotes_WhtAmount];
    ALTER TABLE [billing].[CreditNotes] DROP COLUMN [WhtAmount];
END
IF COL_LENGTH('billing.CreditNotes', 'InvoiceLineNumber') IS NOT NULL
    ALTER TABLE [billing].[CreditNotes] DROP COLUMN [InvoiceLineNumber];
IF COL_LENGTH('billing.CreditNotes', 'IssueDate') IS NOT NULL
    ALTER TABLE [billing].[CreditNotes] DROP COLUMN [IssueDate];");
    }
}
