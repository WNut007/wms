using FluentMigrator;

namespace WMS.Migrate.Migrations.Master;

// Billing becomes its own module (rate cards, billing runs, invoices, credit
// notes): an add-on that works with OMS only, WMS only, or both. Until now it
// was available only with both, so existing tenants keep exactly that; new
// tenants default to on (the SuperAdmin form can untick it).
[Migration(20261211014L)]
[Tags("Master")]
public class Migration_20261211_014_AddTenantModuleBilling : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.Tenants', 'ModuleBilling') IS NULL
BEGIN
    ALTER TABLE master.Tenants ADD ModuleBilling BIT NOT NULL
        CONSTRAINT DF_Tenants_ModuleBilling DEFAULT 1;
    EXEC('UPDATE master.Tenants SET ModuleBilling = CASE WHEN ModuleWms = 1 AND ModuleOms = 1 THEN 1 ELSE 0 END;');
END");
    }

    public override void Down()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.Tenants', 'ModuleBilling') IS NOT NULL
BEGIN
    ALTER TABLE master.Tenants DROP CONSTRAINT DF_Tenants_ModuleBilling;
    ALTER TABLE master.Tenants DROP COLUMN ModuleBilling;
END");
    }
}
