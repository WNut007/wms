using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Lot attributes 1-10 per Storer (Nut007 2026-12-18).
// - inventory.Lots gains Attr09 / Attr10 (Lot 9 / Lot 10); FieldKey CHECK widened to match.
// - master.LotAttributeFields gains LabelEn (EN label), Pattern (Y M D N A # mask, e.g. YYMM-NNN), MaxLength,
//   IsSearchable (field gets a lot search box + its own filtered index where it is Attr01/Attr02),
//   OutboundMode (Hidden/Optional/Required on order lines; a value entered there = allocation must match it).
// - master.LotAttributeTemplates gains OwnerId: NULL = shared by every Storer, else the Storer that owns it.
//   "Default for this Storer" is the Owner-level row of master.InventoryPolicies (no new column).
// Indexes (real queries):
// - IX_LotAttributeTemplates_Owner (OwnerId, Code) INCLUDE (Name, IsActive): template list filtered by Storer +
//   the Storer pane's template dropdown (shared + own), ordered by Code.
// - IX_Lots_Attr01 / IX_Lots_Attr02 (value, ProductId) INCLUDE (ExpiryDate, Status) WHERE NOT NULL: lot lookup by
//   customer batch / customer FEFO lot (Lot 1 / Lot 2 are the ones Storers search by); filtered so lots without
//   the value cost nothing.
[Migration(20261218090L)]
[Tags("Tenant")]
public sealed class Migration_20261218_090_LotAttributes10 : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('inventory.Lots', 'Attr09') IS NULL
    ALTER TABLE [inventory].[Lots] ADD [Attr09] NVARCHAR(100) NULL, [Attr10] NVARCHAR(100) NULL;

IF COL_LENGTH('master.LotAttributeFields', 'LabelEn') IS NULL
    ALTER TABLE [master].[LotAttributeFields] ADD
        [LabelEn]      NVARCHAR(100) NULL,
        [Pattern]      NVARCHAR(50)  NULL,
        [MaxLength]    INT           NULL,
        [IsSearchable] BIT           NOT NULL CONSTRAINT [DF_LotAttributeFields_IsSearchable] DEFAULT (0),
        [OutboundMode] VARCHAR(10)   NOT NULL CONSTRAINT [DF_LotAttributeFields_OutboundMode] DEFAULT ('Hidden')
            CONSTRAINT [CK_LotAttributeFields_OutboundMode] CHECK ([OutboundMode] IN ('Hidden','Optional','Required'));

-- Draft receipts keep what was typed for supplier lot + Lot 1-10 (JSON by FieldKey) until post writes inventory.Lots.
IF COL_LENGTH('inbound.ReceivingLines', 'LotAttrs') IS NULL
    ALTER TABLE [inbound].[ReceivingLines] ADD [LotAttrs] NVARCHAR(2000) NULL;

IF COL_LENGTH('master.LotAttributeTemplates', 'OwnerId') IS NULL
    ALTER TABLE [master].[LotAttributeTemplates] ADD [OwnerId] UNIQUEIDENTIFIER NULL
        CONSTRAINT [FK_LotAttributeTemplates_Owner] REFERENCES [master].[Owners] ([Id]);");

        Execute.Sql(@"
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT [CK_LotAttributeFields_FieldKey];
ALTER TABLE [master].[LotAttributeFields] ADD CONSTRAINT [CK_LotAttributeFields_FieldKey] CHECK ([FieldKey] IN
    ('ExpiryDate','ManufactureDate','SupplierLotNumber',
     'Attr01','Attr02','Attr03','Attr04','Attr05','Attr06','Attr07','Attr08','Attr09','Attr10'));
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_LotAttributeFields_MaxLength')
    ALTER TABLE [master].[LotAttributeFields] ADD CONSTRAINT [CK_LotAttributeFields_MaxLength]
        CHECK ([MaxLength] IS NULL OR [MaxLength] BETWEEN 1 AND 100);");

        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LotAttributeTemplates_Owner')
    CREATE INDEX [IX_LotAttributeTemplates_Owner] ON [master].[LotAttributeTemplates] ([OwnerId], [Code])
        INCLUDE ([Name], [IsActive]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Lots_Attr01')
    CREATE INDEX [IX_Lots_Attr01] ON [inventory].[Lots] ([Attr01], [ProductId])
        INCLUDE ([ExpiryDate], [Status]) WHERE [Attr01] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Lots_Attr02')
    CREATE INDEX [IX_Lots_Attr02] ON [inventory].[Lots] ([Attr02], [ProductId])
        INCLUDE ([ExpiryDate], [Status]) WHERE [Attr02] IS NOT NULL;");

        // EN labels for the seeded system fields so the receive grid shows the small EN caption.
        Execute.Sql(@"
UPDATE [master].[LotAttributeFields] SET [LabelEn] = CASE [FieldKey]
    WHEN 'ExpiryDate' THEN 'EXPIRY' WHEN 'ManufactureDate' THEN 'MFG' WHEN 'SupplierLotNumber' THEN 'SUPPLIER LOT' END
WHERE [LabelEn] IS NULL AND [FieldKey] IN ('ExpiryDate','ManufactureDate','SupplierLotNumber');");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IF EXISTS [IX_Lots_Attr02] ON [inventory].[Lots];
DROP INDEX IF EXISTS [IX_Lots_Attr01] ON [inventory].[Lots];
DROP INDEX IF EXISTS [IX_LotAttributeTemplates_Owner] ON [master].[LotAttributeTemplates];
DELETE FROM [master].[LotAttributeFields] WHERE [FieldKey] IN ('Attr09','Attr10');
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT [CK_LotAttributeFields_FieldKey];
ALTER TABLE [master].[LotAttributeFields] ADD CONSTRAINT [CK_LotAttributeFields_FieldKey] CHECK ([FieldKey] IN
    ('ExpiryDate','ManufactureDate','SupplierLotNumber',
     'Attr01','Attr02','Attr03','Attr04','Attr05','Attr06','Attr07','Attr08'));
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT IF EXISTS [CK_LotAttributeFields_MaxLength];
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT IF EXISTS [DF_LotAttributeFields_IsSearchable];
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT IF EXISTS [DF_LotAttributeFields_OutboundMode];
ALTER TABLE [master].[LotAttributeFields] DROP CONSTRAINT IF EXISTS [CK_LotAttributeFields_OutboundMode];
ALTER TABLE [master].[LotAttributeFields] DROP COLUMN [LabelEn], [Pattern], [MaxLength], [IsSearchable], [OutboundMode];
ALTER TABLE [master].[LotAttributeTemplates] DROP CONSTRAINT IF EXISTS [FK_LotAttributeTemplates_Owner];
ALTER TABLE [master].[LotAttributeTemplates] DROP COLUMN [OwnerId];
ALTER TABLE [inventory].[Lots] DROP COLUMN [Attr09], [Attr10];
ALTER TABLE [inbound].[ReceivingLines] DROP COLUMN [LotAttrs];");
    }
}
