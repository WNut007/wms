using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Kitting v2 step 4: pick parts to the kitting station. A pick moves a reservation's stock from its bin to the station
// (Stock row changes, reservation follows); the bin it came from is kept for the strict serial location check and the UI.
// Index use: pick list per order = IX_KitWoAlloc_Line (WorkOrderLineId) + Stock PK; mobile queue = IX_KitWorkOrders_Wh_Status.
[Migration(20261219161L)]
[Tags("Tenant")]
public sealed class Migration_20261219_161_KitPicks : Migration
{
    public override void Up() => Execute.Sql(@"
IF COL_LENGTH('inventory.KitWorkOrderAllocations', 'PickedFromLocationId') IS NULL
ALTER TABLE [inventory].[KitWorkOrderAllocations] ADD
    [PickedFromLocationId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWoAlloc_PickedFrom] REFERENCES [master].[Locations] ([Id]),
    [PickedAt]             DATETIME2        NULL,
    [PickedBy]             UNIQUEIDENTIFIER NULL CONSTRAINT [FK_KitWoAlloc_PickedBy] REFERENCES [security].[Users] ([Id]);");

    public override void Down() => Execute.Sql(@"
ALTER TABLE [inventory].[KitWorkOrderAllocations] DROP CONSTRAINT IF EXISTS [FK_KitWoAlloc_PickedFrom];
ALTER TABLE [inventory].[KitWorkOrderAllocations] DROP CONSTRAINT IF EXISTS [FK_KitWoAlloc_PickedBy];
ALTER TABLE [inventory].[KitWorkOrderAllocations] DROP COLUMN IF EXISTS [PickedFromLocationId], [PickedAt], [PickedBy];");
}
