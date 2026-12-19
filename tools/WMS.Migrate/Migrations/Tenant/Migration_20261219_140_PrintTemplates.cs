using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Print form templates (vault pattern shipcode-print-document): per document type, what the paper shows,
// paper size (A4 / A4 landscape / half A4), full or compact layout and custom captions. JSON in Settings,
// validated by WMS.Web PrintTemplate.Resolve. OwnerId NULL = warehouse standard; OwnerId set = only that Storer.
// Index use:
//   print + settings page: UX_PrintTemplates_Doc_Owner (DocKey, OwnerId) -> WHERE DocKey = @k AND (OwnerId = @o OR OwnerId IS NULL)
//   (only one NULL per DocKey under the unique index = one standard per document type).
[Migration(20261219140L)]
[Tags("Tenant")]
public sealed class Migration_20261219_140_PrintTemplates : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [master].[PrintTemplates] (
    [Id]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_PrintTemplates] PRIMARY KEY CONSTRAINT [DF_PrintTemplates_Id] DEFAULT (NEWID()),
    [DocKey]    VARCHAR(20)      NOT NULL,
    [OwnerId]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PrintTemplates_Owner] REFERENCES [master].[Owners] ([Id]),
    [Settings]  NVARCHAR(MAX)    NOT NULL CONSTRAINT [CK_PrintTemplates_Json] CHECK (ISJSON([Settings]) = 1),
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PrintTemplates_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2        NOT NULL CONSTRAINT [DF_PrintTemplates_UpdatedAt] DEFAULT (SYSUTCDATETIME())
);
CREATE UNIQUE INDEX [UX_PrintTemplates_Doc_Owner] ON [master].[PrintTemplates] ([DocKey], [OwnerId]);

INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'SETUP.PRINT_FORMS', N'Print form templates', 'Setup', 30, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'SETUP.PRINT_FORMS');
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 1, 0, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'SETUP.PRINT_FORMS'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE x FROM [security].[RoleFunctionPermissions] x JOIN [security].[Functions] f ON f.Id = x.FunctionId WHERE f.Code = 'SETUP.PRINT_FORMS';
DELETE FROM [security].[Functions] WHERE Code = 'SETUP.PRINT_FORMS';
DROP TABLE [master].[PrintTemplates];");
    }
}
