using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Organisation chart + scoped roles (Nut007 2026-12-17, approved mockups/org-users-roles):
//   บริษัท > สาขา / คลัง > แผนก > แผนกย่อย. Warehouse nodes ARE the real master.Warehouses rows (WarehouseId).
//
//   security.OrgUnits        the tree. NodePath = '/{id}/{id}/…' (32-hex ids) so "is X under Y" is one LIKE seek.
//   security.Users           + Position, HomeOrgUnitId (สังกัด), UserType Staff|Storer, AllOwners (Storer users
//                            can be limited to some Storers).
//   security.UserOwners      Storers a limited user may see (OMS owner list + picker follow it).
//   security.UserRoles       + ScopeOrgUnitId: NULL = whole company; else the role applies only at that unit and
//                            the units under it (a department scope maps to its warehouse for permission checks).
//                            The old UNIQUE (UserId, RoleId) becomes (UserId, RoleId, ScopeOrgUnitId) so the same
//                            role can be given in two warehouses.
//   security.RoleFunctionPermissions + CanExport (6th action, like QMS). Existing grants copy CanView so nothing
//                            that exports today stops working.
//   security.Functions       + SECURITY.ORG (org chart page).
//
// Index notes (real queries):
//   UX_OrgUnits_Code            code unique, search by code.
//   UX_OrgUnits_Warehouse       warehouse -> its node (permission check, login warehouse list), filtered non-null.
//   IX_OrgUnits_Path            subtree / ancestor tests (NodePath LIKE prefix%), covering Id + WarehouseId + Depth.
//   IX_OrgUnits_Parent          tree load ordered by parent + sort order; "has children" check on delete.
//   IX_Users_HomeUnit           user list filtered by unit; "unit has users" check on delete.
//   IX_UserRoles_Scope          "unit used as a role scope" check on delete (filtered non-null).
//   PK UserOwners (UserId, OwnerId) + IX_UserOwners_Owner   allowed-owner lookup per user / users of an owner.
[Migration(20261217060L)]
[Tags("Tenant")]
public class Migration_20261217_060_OrgUnitsAndScopedRoles : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [security].[OrgUnits] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_OrgUnits] PRIMARY KEY,
    [ParentId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OrgUnits_Parent] REFERENCES [security].[OrgUnits] ([Id]),
    [UnitType] VARCHAR(12) NOT NULL,
    [Code] VARCHAR(30) NOT NULL,
    [Name] NVARCHAR(150) NOT NULL,
    [NameEn] NVARCHAR(150) NULL,
    [WarehouseId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OrgUnits_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [ManagerUserId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OrgUnits_Manager] REFERENCES [security].[Users] ([Id]),
    [TaxBranchCode] VARCHAR(10) NULL,
    [NodePath] VARCHAR(400) NOT NULL,
    [Depth] TINYINT NOT NULL,
    [SortOrder] INT NOT NULL CONSTRAINT [DF_OrgUnits_SortOrder] DEFAULT (0),
    [IsActive] BIT NOT NULL CONSTRAINT [DF_OrgUnits_IsActive] DEFAULT (1),
    [CreatedAt] DATETIME2(3) NOT NULL CONSTRAINT [DF_OrgUnits_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2(3) NULL,
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OrgUnits_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OrgUnits_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OrgUnits_Type] CHECK ([UnitType] IN ('Company','Branch','Warehouse','Department')),
    CONSTRAINT [CK_OrgUnits_WarehouseType] CHECK ([WarehouseId] IS NULL OR [UnitType] = 'Warehouse')
);
CREATE UNIQUE INDEX [UX_OrgUnits_Code] ON [security].[OrgUnits] ([Code]);
CREATE UNIQUE INDEX [UX_OrgUnits_Warehouse] ON [security].[OrgUnits] ([WarehouseId]) WHERE [WarehouseId] IS NOT NULL;
CREATE INDEX [IX_OrgUnits_Path] ON [security].[OrgUnits] ([NodePath]) INCLUDE ([WarehouseId], [Depth], [UnitType]);
CREATE INDEX [IX_OrgUnits_Parent] ON [security].[OrgUnits] ([ParentId], [SortOrder]);

ALTER TABLE [security].[Users] ADD
    [Position] NVARCHAR(100) NULL,
    [HomeOrgUnitId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Users_HomeOrgUnit] REFERENCES [security].[OrgUnits] ([Id]),
    [UserType] VARCHAR(8) NOT NULL CONSTRAINT [DF_Users_UserType] DEFAULT ('Staff'),
    [AllOwners] BIT NOT NULL CONSTRAINT [DF_Users_AllOwners] DEFAULT (1);
");
        Execute.Sql(@"
ALTER TABLE [security].[Users] ADD CONSTRAINT [CK_Users_UserType] CHECK ([UserType] IN ('Staff','Storer'));
CREATE INDEX [IX_Users_HomeUnit] ON [security].[Users] ([HomeOrgUnitId]) WHERE [HomeOrgUnitId] IS NOT NULL;

CREATE TABLE [security].[UserOwners] (
    [UserId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_UserOwners_User] REFERENCES [security].[Users] ([Id]) ON DELETE CASCADE,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_UserOwners_Owner] REFERENCES [master].[Owners] ([Id]),
    [CreatedAt] DATETIME2(3) NOT NULL CONSTRAINT [DF_UserOwners_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_UserOwners_CreatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [PK_UserOwners] PRIMARY KEY ([UserId], [OwnerId])
);
CREATE INDEX [IX_UserOwners_Owner] ON [security].[UserOwners] ([OwnerId]);

ALTER TABLE [security].[UserRoles] ADD
    [ScopeOrgUnitId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_UserRoles_ScopeOrgUnit] REFERENCES [security].[OrgUnits] ([Id]);
");
        Execute.Sql(@"
DROP INDEX [UX_UserRoles_User_Role] ON [security].[UserRoles];
CREATE UNIQUE INDEX [UX_UserRoles_User_Role_Scope] ON [security].[UserRoles] ([UserId], [RoleId], [ScopeOrgUnitId]);
CREATE INDEX [IX_UserRoles_Scope] ON [security].[UserRoles] ([ScopeOrgUnitId]) WHERE [ScopeOrgUnitId] IS NOT NULL;

ALTER TABLE [security].[RoleFunctionPermissions] ADD [CanExport] BIT NOT NULL CONSTRAINT [DF_RoleFunctionPermissions_CanExport] DEFAULT (0);
");
        Execute.Sql(@"
UPDATE [security].[RoleFunctionPermissions] SET [CanExport] = [CanView] WHERE [CanView] = 1;

IF NOT EXISTS (SELECT 1 FROM [security].[Functions] WHERE Code = 'SECURITY.ORG')
    INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
    VALUES (NEWID(), 'SECURITY.ORG', N'ผังองค์กร', 'Security', 0, 1, SYSUTCDATETIME());

-- company root + one node per existing warehouse (new warehouses are added by the app when the org page opens)
DECLARE @root UNIQUEIDENTIFIER = NEWID();
IF NOT EXISTS (SELECT 1 FROM [security].[OrgUnits])
BEGIN
    INSERT INTO [security].[OrgUnits] (Id, ParentId, UnitType, Code, Name, NodePath, Depth, SortOrder)
    VALUES (@root, NULL, 'Company', 'COMPANY', N'บริษัท', '/' + LOWER(REPLACE(CONVERT(VARCHAR(36), @root), '-', '')) + '/', 0, 0);

    DECLARE @wh TABLE (NewId UNIQUEIDENTIFIER NOT NULL, Id UNIQUEIDENTIFIER NOT NULL, Code VARCHAR(30) NOT NULL, Name NVARCHAR(150) NOT NULL, Ord INT NOT NULL);
    INSERT INTO @wh SELECT NEWID(), Id, LEFT(Code, 30), LEFT(Name, 150), ROW_NUMBER() OVER (ORDER BY Code) FROM [master].[Warehouses];

    INSERT INTO [security].[OrgUnits] (Id, ParentId, UnitType, Code, Name, WarehouseId, NodePath, Depth, SortOrder)
    SELECT w.NewId, @root, 'Warehouse', w.Code, w.Name, w.Id,
           '/' + LOWER(REPLACE(CONVERT(VARCHAR(36), @root), '-', '')) + '/' + LOWER(REPLACE(CONVERT(VARCHAR(36), w.NewId), '-', '')) + '/',
           1, w.Ord
    FROM @wh w
    WHERE w.Code <> 'COMPANY';
END

-- audit triggers carry a fixed column list: regenerate them for the altered tables
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] @Table = 'security.OrgUnits';
    IF OBJECT_ID('security.TR_Users_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.Users';
    IF OBJECT_ID('security.TR_UserRoles_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.UserRoles';
    IF OBJECT_ID('security.TR_RoleFunctionPermissions_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.RoleFunctionPermissions';
END
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM [security].[Functions] WHERE Code = 'SECURITY.ORG';
ALTER TABLE [security].[RoleFunctionPermissions] DROP CONSTRAINT [DF_RoleFunctionPermissions_CanExport];
ALTER TABLE [security].[RoleFunctionPermissions] DROP COLUMN [CanExport];
DROP INDEX [IX_UserRoles_Scope] ON [security].[UserRoles];
DROP INDEX [UX_UserRoles_User_Role_Scope] ON [security].[UserRoles];
DELETE r FROM [security].[UserRoles] r WHERE r.ScopeOrgUnitId IS NOT NULL
    AND EXISTS (SELECT 1 FROM [security].[UserRoles] x WHERE x.UserId = r.UserId AND x.RoleId = r.RoleId AND x.Id <> r.Id);
ALTER TABLE [security].[UserRoles] DROP CONSTRAINT [FK_UserRoles_ScopeOrgUnit];
ALTER TABLE [security].[UserRoles] DROP COLUMN [ScopeOrgUnitId];
CREATE UNIQUE INDEX [UX_UserRoles_User_Role] ON [security].[UserRoles] ([UserId], [RoleId]);
DROP TABLE [security].[UserOwners];
DROP INDEX [IX_Users_HomeUnit] ON [security].[Users];
ALTER TABLE [security].[Users] DROP CONSTRAINT [CK_Users_UserType], [FK_Users_HomeOrgUnit], [DF_Users_UserType], [DF_Users_AllOwners];
ALTER TABLE [security].[Users] DROP COLUMN [Position], [HomeOrgUnitId], [UserType], [AllOwners];
DROP TABLE [security].[OrgUnits];
IF OBJECT_ID('audit.AuditConfig') IS NOT NULL DELETE FROM audit.AuditConfig WHERE TableName = 'security.OrgUnits';
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    IF OBJECT_ID('security.TR_Users_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.Users';
    IF OBJECT_ID('security.TR_UserRoles_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.UserRoles';
    IF OBJECT_ID('security.TR_RoleFunctionPermissions_Audit') IS NOT NULL EXEC [audit].[usp_EnableAudit] @Table = 'security.RoleFunctionPermissions';
END");
    }
}
