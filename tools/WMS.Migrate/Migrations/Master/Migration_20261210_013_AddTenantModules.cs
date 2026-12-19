using FluentMigrator;

namespace WMS.Migrate.Migrations.Master;

// Per-tenant product modules: a customer may license OMS only, WMS only, or
// both. Two flags instead of a plan code so a new plan (e.g. bundle only) is
// configuration, never a code change. Existing tenants keep everything
// (both default 1). At least one module must stay on.
//
// The OMS ↔ WMS interface (send to our warehouse, allocation, two-step cancel,
// status sync) is available only when both are on; that rule lives in code
// (TenantModules.Both), not here.
[Migration(20261210013L)]
[Tags("Master")]
public class Migration_20261210_013_AddTenantModules : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.Tenants', 'ModuleWms') IS NULL
    ALTER TABLE master.Tenants ADD ModuleWms BIT NOT NULL
        CONSTRAINT DF_Tenants_ModuleWms DEFAULT 1;
IF COL_LENGTH('master.Tenants', 'ModuleOms') IS NULL
    ALTER TABLE master.Tenants ADD ModuleOms BIT NOT NULL
        CONSTRAINT DF_Tenants_ModuleOms DEFAULT 1;");
        Execute.Sql(@"
IF OBJECT_ID('master.CK_Tenants_AnyModule', 'C') IS NULL
    ALTER TABLE master.Tenants ADD CONSTRAINT CK_Tenants_AnyModule CHECK (ModuleWms = 1 OR ModuleOms = 1);");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF OBJECT_ID('master.CK_Tenants_AnyModule', 'C') IS NOT NULL
    ALTER TABLE master.Tenants DROP CONSTRAINT CK_Tenants_AnyModule;
IF COL_LENGTH('master.Tenants', 'ModuleOms') IS NOT NULL
BEGIN
    ALTER TABLE master.Tenants DROP CONSTRAINT DF_Tenants_ModuleOms;
    ALTER TABLE master.Tenants DROP COLUMN ModuleOms;
END
IF COL_LENGTH('master.Tenants', 'ModuleWms') IS NOT NULL
BEGIN
    ALTER TABLE master.Tenants DROP CONSTRAINT DF_Tenants_ModuleWms;
    ALTER TABLE master.Tenants DROP COLUMN ModuleWms;
END");
    }
}
