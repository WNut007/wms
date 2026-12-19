using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS returns:
//   - OMS.RETURNS  return requests + receiving returned goods. MANAGER: view, add, edit.
//   - returns.ReturnReceiptLines.LocationId: where each returned line is put back, chosen when
//     receiving. Kept on the line so a restock interrupted half-way can be finished later
//     (the stock write is matched to the line through StockMovements.ReferenceId).
//   - Return numbers are unique per owner, not per tenant: one tenant holds many owners (3PL)
//     and their order numbers (e.g. manual MN-yymm-nnnnn) repeat between owners.
[Migration(20261210026L)]
[Tags("Tenant")]
public class Migration_20261210_026_OmsReturns : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.RETURNS', N'OMS returns', 'Oms', 9, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.RETURNS');

INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.RETURNS'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] rfp WHERE rfp.RoleId = r.Id AND rfp.FunctionId = f.Id);

IF COL_LENGTH('returns.ReturnReceiptLines', 'LocationId') IS NULL
    ALTER TABLE [returns].[ReturnReceiptLines] ADD [LocationId] UNIQUEIDENTIFIER NULL
        CONSTRAINT [FK_ReturnReceiptLines_Location] FOREIGN KEY REFERENCES [master].[Locations] ([Id]);");

        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ReturnRequests_OriginalParcel')
    CREATE UNIQUE INDEX [UX_ReturnRequests_OriginalParcel] ON [returns].[ReturnRequests] ([OriginalParcelId])
        WHERE [OriginalParcelId] IS NOT NULL AND [Status] <> 'Cancelled';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReturnRequests_Owner_Status')
    CREATE INDEX [IX_ReturnRequests_Owner_Status] ON [returns].[ReturnRequests] ([OwnerId], [Status], [CreatedAt] DESC);
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UQ_ReturnRequests_ReturnNumber')
    ALTER TABLE [returns].[ReturnRequests] DROP CONSTRAINT [UQ_ReturnRequests_ReturnNumber];
IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UQ_ReturnRequests_Owner_ReturnNumber')
    ALTER TABLE [returns].[ReturnRequests] ADD CONSTRAINT [UQ_ReturnRequests_Owner_ReturnNumber] UNIQUE ([OwnerId], [ReturnNumber]);");
    }

    public override void Down()
    {
        // Fails if two owners already share a return number; that is intended (data would be lost otherwise).
        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UQ_ReturnRequests_Owner_ReturnNumber')
    ALTER TABLE [returns].[ReturnRequests] DROP CONSTRAINT [UQ_ReturnRequests_Owner_ReturnNumber];
IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UQ_ReturnRequests_ReturnNumber')
    ALTER TABLE [returns].[ReturnRequests] ADD CONSTRAINT [UQ_ReturnRequests_ReturnNumber] UNIQUE ([ReturnNumber]);
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReturnRequests_Owner_Status')
    DROP INDEX [IX_ReturnRequests_Owner_Status] ON [returns].[ReturnRequests];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ReturnRequests_OriginalParcel')
    DROP INDEX [UX_ReturnRequests_OriginalParcel] ON [returns].[ReturnRequests];
IF COL_LENGTH('returns.ReturnReceiptLines', 'LocationId') IS NOT NULL
BEGIN
    ALTER TABLE [returns].[ReturnReceiptLines] DROP CONSTRAINT [FK_ReturnReceiptLines_Location];
    ALTER TABLE [returns].[ReturnReceiptLines] DROP COLUMN [LocationId];
END
DELETE rfp FROM [security].[RoleFunctionPermissions] rfp
JOIN [security].[Functions] f ON f.Id = rfp.FunctionId
WHERE f.Code = 'OMS.RETURNS';
DELETE FROM [security].[Functions] WHERE Code = 'OMS.RETURNS';");
    }
}
