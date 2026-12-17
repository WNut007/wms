using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Control Room v3 (Nut007 2026-12-17): any equipment in the master can be placed in the 3D model, packing stations included.
// Widens CK_Equipment_Type with station-like types (PackStation, Workstation, Conveyor, Wrapper) and AMR robots.
// Footprint + 3D model per type live in wwwroot/js/wms-eqtypes.js. No index change: IX_Equipment_Wh_Type already serves type filters.
[Migration(20261217051L)]
[Tags("Tenant")]
public sealed class Migration_20261217_051_EquipmentTypes : Migration
{
    private const string Old = "'Forklift','ReachTruck','PalletJack','Camera','TempSensor','HumiditySensor','Scanner','Printer','Scale','Tag','Other'";
    private const string New = Old + ",'PackStation','Workstation','Conveyor','Wrapper','AMR'";

    public override void Up() => Execute.Sql($@"
ALTER TABLE [master].[Equipment] DROP CONSTRAINT [CK_Equipment_Type];
ALTER TABLE [master].[Equipment] ADD CONSTRAINT [CK_Equipment_Type] CHECK ([Type] IN ({New}));");

    public override void Down() => Execute.Sql($@"
ALTER TABLE [master].[Equipment] DROP CONSTRAINT [CK_Equipment_Type];
ALTER TABLE [master].[Equipment] ADD CONSTRAINT [CK_Equipment_Type] CHECK ([Type] IN ({Old}));");
}
