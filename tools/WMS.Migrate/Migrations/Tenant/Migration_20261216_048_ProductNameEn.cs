using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Product name in Thai + English (Nut007 2026-12-16 "คำอธิบายสินค้า ต้องมี ไทย อังกฤษ").
//   master.Products.Name    stays the Thai (main) name, required.
//   master.Products.NameEn  English name, optional (import / OMS / documents in English).
//   oms.OwnerSettings.DocLanguage  th | en | both: product-name language on printed documents (pick sheet,
//                           pack manifest) per Storer; can be switched at print time. Screens always show both.
//
// Index notes (real queries):
//   DocLanguage: read by OwnerId (PK of oms.OwnerSettings), no new index.
//   IX_Products_Owner  SKU list + OMS owner catalogue filter by Storer + status and show both names ->
//                      rebuilt with NameEn in INCLUDE so the list stays covered. Name search is LIKE '%x%'
//                      (scan of this covered index either way).
[Migration(20261216048L)]
[Tags("Tenant")]
public class Migration_20261216_048_ProductNameEn : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.Products', 'NameEn') IS NULL
    ALTER TABLE [master].[Products] ADD [NameEn] NVARCHAR(200) NULL;");
        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Products_Owner' AND object_id = OBJECT_ID('master.Products'))
    DROP INDEX [IX_Products_Owner] ON [master].[Products];
CREATE INDEX [IX_Products_Owner] ON [master].[Products] ([OwnerId], [Status]) INCLUDE ([Code], [Name], [NameEn], [PackKeyId], [BaseUomId]);");
        Execute.Sql(@"
IF COL_LENGTH('oms.OwnerSettings', 'DocLanguage') IS NULL
    ALTER TABLE [oms].[OwnerSettings] ADD [DocLanguage] VARCHAR(5) NOT NULL CONSTRAINT [DF_OwnerSettings_DocLanguage] DEFAULT ('th')
        CONSTRAINT [CK_OwnerSettings_DocLanguage] CHECK ([DocLanguage] IN ('th','en','both'));");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF COL_LENGTH('oms.OwnerSettings', 'DocLanguage') IS NOT NULL
BEGIN
    ALTER TABLE [oms].[OwnerSettings] DROP CONSTRAINT [CK_OwnerSettings_DocLanguage];
    ALTER TABLE [oms].[OwnerSettings] DROP CONSTRAINT [DF_OwnerSettings_DocLanguage];
    ALTER TABLE [oms].[OwnerSettings] DROP COLUMN [DocLanguage];
END");
        Execute.Sql(@"
DROP INDEX [IX_Products_Owner] ON [master].[Products];
CREATE INDEX [IX_Products_Owner] ON [master].[Products] ([OwnerId], [Status]) INCLUDE ([Code], [Name], [PackKeyId], [BaseUomId]);
ALTER TABLE [master].[Products] DROP COLUMN [NameEn];");
        // 049 rebuilt the audit triggers with the new columns: rebuild again without them.
        Execute.Sql(@"
EXEC [audit].[usp_EnableAudit] @Table = 'master.Products';
IF EXISTS (SELECT 1 FROM audit.AuditConfig WHERE TableName = 'oms.OwnerSettings')
    EXEC [audit].[usp_EnableAudit] @Table = 'oms.OwnerSettings';");
    }
}
