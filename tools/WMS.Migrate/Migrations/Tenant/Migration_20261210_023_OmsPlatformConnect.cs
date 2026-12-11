using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS platform connect (Shopee / Lazada / TikTok Shop):
//   - OMS.SHOPS          connect / pause / sync shops. MANAGER: view, add, edit.
//   - OMS.PLATFORM_APPS  developer app keys. ADMIN only (PermissionRepository bypass).
//   - ExtraJson on PlatformApps (e.g. TikTok service id) and ShopCredentials
//     (e.g. TikTok shop cipher, Lazada seller id) for per-platform values that
//     have no column of their own. Never holds a secret.
[Migration(20261210023L)]
[Tags("Tenant")]
public class Migration_20261210_023_OmsPlatformConnect : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('integration.PlatformApps', 'ExtraJson') IS NULL
    ALTER TABLE [integration].[PlatformApps] ADD [ExtraJson] NVARCHAR(1000) NULL;
IF COL_LENGTH('integration.ShopCredentials', 'ExtraJson') IS NULL
    ALTER TABLE [integration].[ShopCredentials] ADD [ExtraJson] NVARCHAR(1000) NULL;");

        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), v.Code, v.Name, 'Oms', v.DisplayOrder, 1, SYSUTCDATETIME()
FROM (VALUES ('OMS.SHOPS', N'OMS shops', 4), ('OMS.PLATFORM_APPS', N'OMS platform apps', 5)) AS v(Code, Name, DisplayOrder)
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = v.Code);");

        Execute.Sql(@"
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.SHOPS'
  AND NOT EXISTS (
      SELECT 1 FROM [security].[RoleFunctionPermissions] rfp
      WHERE rfp.RoleId = r.Id AND rfp.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE rfp
FROM [security].[RoleFunctionPermissions] rfp
JOIN [security].[Functions] f ON f.Id = rfp.FunctionId
WHERE f.Code IN ('OMS.SHOPS', 'OMS.PLATFORM_APPS');");
        Execute.Sql(@"DELETE FROM [security].[Functions] WHERE Code IN ('OMS.SHOPS', 'OMS.PLATFORM_APPS');");
        Execute.Sql(@"
IF COL_LENGTH('integration.ShopCredentials', 'ExtraJson') IS NOT NULL
    ALTER TABLE [integration].[ShopCredentials] DROP COLUMN [ExtraJson];
IF COL_LENGTH('integration.PlatformApps', 'ExtraJson') IS NOT NULL
    ALTER TABLE [integration].[PlatformApps] DROP COLUMN [ExtraJson];");
    }
}
