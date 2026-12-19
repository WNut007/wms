using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Seed the sales channels the OMS needs (idempotent).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210018L)]
[Tags("Tenant")]
public class Migration_20261210_018_SeedOmsChannels : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"INSERT INTO [master].[Channels] ([Id], [Code], [Name], [Type], [DisplayOrder], [IsActive], [CreatedAt])
SELECT NEWID(), v.Code, v.Name, v.Type, v.DisplayOrder, 1, SYSUTCDATETIME()
FROM (VALUES
    ('SHOPEE', N'Shopee',        'Marketplace', 10),
    ('LAZADA', N'Lazada',        'Marketplace', 20),
    ('TIKTOK', N'TikTok Shop',   'Marketplace', 30),
    ('WEBSTORE', N'Webstore (Shopify / WooCommerce / own site)', 'Direct', 35),
    ('MANUAL', N'Manual entry',  'Direct',      40),
    ('IMPORT', N'File import',   'Direct',      50),
    ('API',    N'Owner API',     'Direct',      60)
) AS v(Code, Name, Type, DisplayOrder)
WHERE NOT EXISTS (SELECT 1 FROM [master].[Channels] c WHERE c.[Code] = v.Code);");
    }

    public override void Down()
    {
        Execute.Sql(@"DELETE c FROM [master].[Channels] c WHERE c.[Code] IN ('WEBSTORE', 'IMPORT', 'API') AND NOT EXISTS (SELECT 1 FROM [oms].[Shops] s WHERE s.[ChannelId] = c.[Id]);");
    }
}
