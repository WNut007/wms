using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// IX_SerialNumbers_Location gains OwnerId in INCLUDE: "serials in stock at this slot" (legacy-stock serial registration
// page counts per Owner + Product + Location + Lot) stays an index-only seek.
[Migration(20261218099L)]
[Tags("Tenant")]
public sealed class Migration_20261218_099_SerialLocationOwner : Migration
{
    public override void Up() => Execute.Sql(@"
DROP INDEX IF EXISTS [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers];
CREATE INDEX [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers] ([CurrentLocationId], [ProductId])
    INCLUDE ([Status], [SerialNo], [LotId], [OwnerId]) WHERE [CurrentLocationId] IS NOT NULL;");

    public override void Down() => Execute.Sql(@"
DROP INDEX IF EXISTS [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers];
CREATE INDEX [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers] ([CurrentLocationId], [ProductId])
    INCLUDE ([Status], [SerialNo], [LotId]) WHERE [CurrentLocationId] IS NOT NULL;");
}
