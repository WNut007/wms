using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Serials leave with their shipment (SerialShipSql): the pick scan row of a shipped serial becomes 'Shipped'
// so UX_PickTaskLineSerials_Live (WHERE Status = 'Picked') is free when the serial comes back and is picked again.
// Index: IX_PickTaskLineSerials_Serial (SerialId) INCLUDE (Status, PickTaskLineId, CycleNo) for every lookup by serial
// that is not 'Picked' (pack unmark 'Packed' -> 'Picked', ship UPDATE by SerialId); UX_..._Live only covers 'Picked'.
[Migration(20261218097L)]
[Tags("Tenant")]
public sealed class Migration_20261218_097_SerialShipped : Migration
{
    public override void Up() => Execute.Sql(@"
ALTER TABLE [outbound].[PickTaskLineSerials] DROP CONSTRAINT [CK_PickTaskLineSerials_Status];
ALTER TABLE [outbound].[PickTaskLineSerials] ADD CONSTRAINT [CK_PickTaskLineSerials_Status]
    CHECK ([Status] IN ('Picked','Packed','Shipped','Removed'));
CREATE INDEX [IX_PickTaskLineSerials_Serial] ON [outbound].[PickTaskLineSerials] ([SerialId])
    INCLUDE ([Status], [PickTaskLineId], [CycleNo]);");

    public override void Down() => Execute.Sql(@"
DROP INDEX IF EXISTS [IX_PickTaskLineSerials_Serial] ON [outbound].[PickTaskLineSerials];
UPDATE [outbound].[PickTaskLineSerials] SET [Status] = 'Packed' WHERE [Status] = 'Shipped';
ALTER TABLE [outbound].[PickTaskLineSerials] DROP CONSTRAINT [CK_PickTaskLineSerials_Status];
ALTER TABLE [outbound].[PickTaskLineSerials] ADD CONSTRAINT [CK_PickTaskLineSerials_Status]
    CHECK ([Status] IN ('Picked','Packed','Removed'));");
}
