using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS stock push to Shopee / Lazada / TikTok Shop:
//   - OMS.STOCK_SYNC  stock push screen + settings. MANAGER: view, add, edit.
//   - ChannelStockLevels.LastAttemptAt / LastError: a failed push is retried
//     with a back-off instead of every worker pass, and the screen shows why.
[Migration(20261210024L)]
[Tags("Tenant")]
public class Migration_20261210_024_OmsStockSync : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('oms.ChannelStockLevels', 'LastAttemptAt') IS NULL
    ALTER TABLE [oms].[ChannelStockLevels] ADD [LastAttemptAt] DATETIME2 NULL;
IF COL_LENGTH('oms.ChannelStockLevels', 'LastError') IS NULL
    ALTER TABLE [oms].[ChannelStockLevels] ADD [LastError] NVARCHAR(300) NULL;");

        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.STOCK_SYNC', N'OMS stock sync', 'Oms', 6, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.STOCK_SYNC');");

        Execute.Sql(@"
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.STOCK_SYNC'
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
WHERE f.Code = 'OMS.STOCK_SYNC';");
        Execute.Sql(@"DELETE FROM [security].[Functions] WHERE Code = 'OMS.STOCK_SYNC';");
        Execute.Sql(@"
IF COL_LENGTH('oms.ChannelStockLevels', 'LastError') IS NOT NULL
    ALTER TABLE [oms].[ChannelStockLevels] DROP COLUMN [LastError];
IF COL_LENGTH('oms.ChannelStockLevels', 'LastAttemptAt') IS NOT NULL
    ALTER TABLE [oms].[ChannelStockLevels] DROP COLUMN [LastAttemptAt];");
    }
}
