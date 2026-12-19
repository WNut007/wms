using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Owner COD payouts (shipping.OwnerCodPayouts from _009): COD the 3PL received from a carrier
// (account CodRemitTo = Operator) passed on to the Owner.
//   - ItemCount, DeductionNote, Notes; approve / paid / void audit; Status gains 'Void'.
//   - Index on CodCollections.OwnerCodPayoutId for the payout's lines.
[Migration(20261210034L)]
[Tags("Tenant")]
public class Migration_20261210_034_OmsCodPayouts : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('shipping.OwnerCodPayouts', 'ItemCount') IS NULL
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD [ItemCount] INT NOT NULL CONSTRAINT [DF_OwnerCodPayouts_ItemCount] DEFAULT (0);
IF COL_LENGTH('shipping.OwnerCodPayouts', 'DeductionNote') IS NULL
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD [DeductionNote] NVARCHAR(200) NULL;
IF COL_LENGTH('shipping.OwnerCodPayouts', 'Notes') IS NULL
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD [Notes] NVARCHAR(500) NULL;
IF COL_LENGTH('shipping.OwnerCodPayouts', 'ApprovedAt') IS NULL
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD [ApprovedAt] DATETIME2 NULL, [ApprovedBy] UNIQUEIDENTIFIER NULL,
        [PaidBy] UNIQUEIDENTIFIER NULL, [VoidedAt] DATETIME2 NULL, [VoidedBy] UNIQUEIDENTIFIER NULL, [VoidReason] NVARCHAR(500) NULL;");
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_OwnerCodPayouts_ApprovedBy')
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD
        CONSTRAINT [FK_OwnerCodPayouts_ApprovedBy] FOREIGN KEY ([ApprovedBy]) REFERENCES [security].[Users] ([Id]),
        CONSTRAINT [FK_OwnerCodPayouts_PaidBy] FOREIGN KEY ([PaidBy]) REFERENCES [security].[Users] ([Id]),
        CONSTRAINT [FK_OwnerCodPayouts_VoidedBy] FOREIGN KEY ([VoidedBy]) REFERENCES [security].[Users] ([Id]);
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT [CK_OwnerCodPayouts_Status];
ALTER TABLE [shipping].[OwnerCodPayouts] ADD CONSTRAINT [CK_OwnerCodPayouts_Status] CHECK ([Status] IN ('Draft', 'Approved', 'Paid', 'Void'));
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_OwnerCodPayouts_Amounts')
    ALTER TABLE [shipping].[OwnerCodPayouts] ADD CONSTRAINT [CK_OwnerCodPayouts_Amounts]
        CHECK ([GrossCod] >= 0 AND [Deductions] >= 0 AND [NetAmount] = [GrossCod] - [Deductions] AND [NetAmount] >= 0);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CodCollections_Payout')
    CREATE INDEX [IX_CodCollections_Payout] ON [shipping].[CodCollections] ([OwnerCodPayoutId]) WHERE [OwnerCodPayoutId] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OwnerCodPayouts_Owner')
    CREATE INDEX [IX_OwnerCodPayouts_Owner] ON [shipping].[OwnerCodPayouts] ([OwnerId], [CreatedAt] DESC);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IF EXISTS [IX_OwnerCodPayouts_Owner] ON [shipping].[OwnerCodPayouts];
DROP INDEX IF EXISTS [IX_CodCollections_Payout] ON [shipping].[CodCollections];
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT IF EXISTS [CK_OwnerCodPayouts_Amounts];
UPDATE c SET OwnerCodPayoutId = NULL FROM [shipping].[CodCollections] c
    JOIN [shipping].[OwnerCodPayouts] p ON p.Id = c.OwnerCodPayoutId WHERE p.Status = 'Void';
DELETE FROM [shipping].[OwnerCodPayouts] WHERE Status = 'Void';
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT [CK_OwnerCodPayouts_Status];
ALTER TABLE [shipping].[OwnerCodPayouts] ADD CONSTRAINT [CK_OwnerCodPayouts_Status] CHECK ([Status] IN ('Draft', 'Approved', 'Paid'));
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT IF EXISTS [FK_OwnerCodPayouts_ApprovedBy];
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT IF EXISTS [FK_OwnerCodPayouts_PaidBy];
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT IF EXISTS [FK_OwnerCodPayouts_VoidedBy];
ALTER TABLE [shipping].[OwnerCodPayouts] DROP CONSTRAINT IF EXISTS [DF_OwnerCodPayouts_ItemCount];
ALTER TABLE [shipping].[OwnerCodPayouts] DROP COLUMN IF EXISTS [ItemCount], [DeductionNote], [Notes], [ApprovedAt], [ApprovedBy],
    [PaidBy], [VoidedAt], [VoidedBy], [VoidReason];");
    }
}
