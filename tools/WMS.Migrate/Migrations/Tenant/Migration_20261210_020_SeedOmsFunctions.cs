using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module: permission functions for the first slice (off-platform orders).
// ADMIN gets all five flags (the "BLL bypass" described in migration 043 was never built:
// PermissionService only reads the matrix, so a function without an ADMIN row is invisible
// to ADMIN). MANAGER gets view/add/edit on orders and on bulk Excel jobs.
[Migration(20261210020L)]
[Tags("Tenant")]
public class Migration_20261210_020_SeedOmsFunctions : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), v.Code, v.Name, 'Oms', v.DisplayOrder, 1, SYSUTCDATETIME()
FROM (VALUES
    ('OMS.ORDERS',    N'OMS orders',         1),
    ('OMS.BULK_JOBS', N'OMS Excel import',   2)
) AS v(Code, Name, DisplayOrder)
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = v.Code);");

        Execute.Sql(@"
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 1, 1, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'ADMIN' AND f.Code IN ('OMS.ORDERS', 'OMS.BULK_JOBS')
  AND NOT EXISTS (
      SELECT 1 FROM [security].[RoleFunctionPermissions] rfp
      WHERE rfp.RoleId = r.Id AND rfp.FunctionId = f.Id);");

        Execute.Sql(@"
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code IN ('OMS.ORDERS', 'OMS.BULK_JOBS')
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
WHERE f.Code IN ('OMS.ORDERS', 'OMS.BULK_JOBS');");
        Execute.Sql(@"DELETE FROM [security].[Functions] WHERE Code IN ('OMS.ORDERS', 'OMS.BULK_JOBS');");
    }
}
