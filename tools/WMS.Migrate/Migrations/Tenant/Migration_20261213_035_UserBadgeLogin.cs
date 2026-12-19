using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Login by employee code / badge + PIN (shared login page, 2026-12-13).
//   - EmployeeCode: typed in the login form instead of an email (needs the workspace code).
//   - BadgeCode:    what the badge reader sends (RFID UID, or the barcode/QR printed on the card).
//   - PinHash:      BCrypt of the 4–6 digit PIN asked after a badge scan. NULL = badge login off.
// All nullable; codes unique per tenant when set. Only the badge/employee-code queries read these
// columns, so the normal email login keeps working on a DB that hasn't run this migration yet.
[Migration(20261213035L)]
[Tags("Tenant")]
public class Migration_20261213_035_UserBadgeLogin : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('security.Users', 'EmployeeCode') IS NULL
    ALTER TABLE [security].[Users] ADD [EmployeeCode] NVARCHAR(50) NULL;
IF COL_LENGTH('security.Users', 'BadgeCode') IS NULL
    ALTER TABLE [security].[Users] ADD [BadgeCode] NVARCHAR(100) NULL;
IF COL_LENGTH('security.Users', 'PinHash') IS NULL
    ALTER TABLE [security].[Users] ADD [PinHash] NVARCHAR(100) NULL, [PinSetAt] DATETIME2 NULL;");
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Users_EmployeeCode')
    CREATE UNIQUE INDEX [UX_Users_EmployeeCode] ON [security].[Users] ([EmployeeCode]) WHERE [EmployeeCode] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Users_BadgeCode')
    CREATE UNIQUE INDEX [UX_Users_BadgeCode] ON [security].[Users] ([BadgeCode]) WHERE [BadgeCode] IS NOT NULL;");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IF EXISTS [UX_Users_EmployeeCode] ON [security].[Users];
DROP INDEX IF EXISTS [UX_Users_BadgeCode] ON [security].[Users];
IF COL_LENGTH('security.Users', 'PinSetAt') IS NOT NULL ALTER TABLE [security].[Users] DROP COLUMN [PinSetAt];
IF COL_LENGTH('security.Users', 'PinHash') IS NOT NULL ALTER TABLE [security].[Users] DROP COLUMN [PinHash];
IF COL_LENGTH('security.Users', 'BadgeCode') IS NOT NULL ALTER TABLE [security].[Users] DROP COLUMN [BadgeCode];
IF COL_LENGTH('security.Users', 'EmployeeCode') IS NOT NULL ALTER TABLE [security].[Users] DROP COLUMN [EmployeeCode];");
    }
}
