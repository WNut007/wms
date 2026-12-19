using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS: permission function for the SKU mapping screen (/Oms/Skus). ADMIN gets
// it through the PermissionRepository bypass; MANAGER gets view/add/edit.
[Migration(20261210022L)]
[Tags("Tenant")]
public class Migration_20261210_022_SeedOmsSkuMappingFunction : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.SKU_MAPPING', N'OMS SKU mapping', 'Oms', 3, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.SKU_MAPPING');");

        Execute.Sql(@"
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.SKU_MAPPING'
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
WHERE f.Code = 'OMS.SKU_MAPPING';");
        Execute.Sql(@"DELETE FROM [security].[Functions] WHERE Code = 'OMS.SKU_MAPPING';");
    }
}
