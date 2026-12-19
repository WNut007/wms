using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Item 9 - slip + order verification (tables from _007):
//   - oms.PaymentSlips: file hash (same image sent twice = duplicate), who read it (AI model or Manual),
//     the read error, and the receiver account exactly as printed on the slip (banks mask middle digits).
//   - oms.ChannelOrders.VerificationCheckedAt: when the order rules last ran (the minutely job picks
//     orders that were never checked).
//   - permission function OMS.VERIFY (MANAGER view/add/edit/approve; ADMIN via the bypass).
[Migration(20261210030L)]
[Tags("Tenant")]
public class Migration_20261210_030_OmsVerification : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [oms].[PaymentSlips] ADD
    [FileSha256]             VARBINARY(32)   NULL,
    [ReadBy]                 VARCHAR(60)     NULL,
    [ReadAt]                 DATETIME2       NULL,
    [ReadError]              NVARCHAR(500)   NULL,
    [ReceiverAccountMasked]  VARCHAR(40)     NULL;");
        Execute.Sql(@"
CREATE INDEX [IX_PaymentSlips_Hash] ON [oms].[PaymentSlips] ([OwnerId], [FileSha256]) WHERE [FileSha256] IS NOT NULL;
ALTER TABLE [oms].[ChannelOrders] ADD [VerificationCheckedAt] DATETIME2 NULL;");
        Execute.Sql(@"
CREATE INDEX [IX_ChannelOrders_VerifyQueue] ON [oms].[ChannelOrders] ([CreatedAt]) INCLUDE ([OwnerId], [Status]) WHERE [VerificationStatus] = 'NotChecked';");

        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.VERIFY', N'OMS slip and order verification', 'Oms', 13, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.VERIFY');
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 1, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.VERIFY'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE p FROM [security].[RoleFunctionPermissions] p JOIN [security].[Functions] f ON f.Id = p.FunctionId WHERE f.Code = 'OMS.VERIFY';
DELETE FROM [security].[Functions] WHERE Code = 'OMS.VERIFY';");
        Execute.Sql(@"
DROP INDEX [IX_ChannelOrders_VerifyQueue] ON [oms].[ChannelOrders];
ALTER TABLE [oms].[ChannelOrders] DROP COLUMN [VerificationCheckedAt];
DROP INDEX [IX_PaymentSlips_Hash] ON [oms].[PaymentSlips];
ALTER TABLE [oms].[PaymentSlips] DROP COLUMN [FileSha256], [ReadBy], [ReadAt], [ReadError], [ReceiverAccountMasked];");
    }
}
