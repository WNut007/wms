using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Transfer document screen (Nut007 approved mockups 12/13/23, 2026-12-15):
//
//   inventory.TransferOrders gets the header fields of the new page: Storer (OwnerId — stock
//   can only be picked from this owner), planned ship / expected arrival dates, vehicle /
//   carrier text and an optional external reference (branch request number, ERP doc).
//   inventory.TransferOrderLines gets:
//     StockId        the balance row picked in the F2 stock picker (informational; dispatch
//                    still goes by the stock key so a merged / renumbered row is not a problem —
//                    no FK on purpose).
//     OrderUomId     the Pack Key unit the user typed (CS, PL ...); QtyRequested stays base.
//     OrderQuantity  the quantity in that unit.
//
// Index notes (real queries):
//   IX_TransferOrders_Owner_Status   list filtered by Storer (+ status chip counts).
//   IX_TransferOrderLines_Stock      picker "available" = OnHand - Allocated - qty on other open
//                                    transfers of the same balance row (Draft/Submitted/Approved).
[Migration(20261216041L)]
[Tags("Tenant")]
public class Migration_20261216_041_TransferDocument : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [inventory].[TransferOrders] ADD
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_TransferOrders_Owner] REFERENCES [master].[Owners] ([Id]),
    [ShipDate] DATE NULL,
    [ExpectedDate] DATE NULL,
    [VehicleRef] NVARCHAR(100) NULL,
    [ExternalRef] NVARCHAR(50) NULL;

ALTER TABLE [inventory].[TransferOrderLines] ADD
    [StockId] UNIQUEIDENTIFIER NULL,
    [OrderUomId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_TransferOrderLines_OrderUom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [OrderQuantity] DECIMAL(18,4) NULL;
");
        Execute.Sql(@"
CREATE INDEX [IX_TransferOrders_Owner_Status] ON [inventory].[TransferOrders] ([OwnerId], [Status]) INCLUDE ([RequestedAt]);
CREATE INDEX [IX_TransferOrderLines_Stock] ON [inventory].[TransferOrderLines] ([StockId]) INCLUDE ([QtyRequested], [TransferId]) WHERE [StockId] IS NOT NULL;

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inventory.TransferOrders';
    EXEC [audit].[usp_EnableAudit] 'inventory.TransferOrderLines';
END;
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IF EXISTS [IX_TransferOrderLines_Stock] ON [inventory].[TransferOrderLines];
DROP INDEX IF EXISTS [IX_TransferOrders_Owner_Status] ON [inventory].[TransferOrders];
ALTER TABLE [inventory].[TransferOrderLines] DROP CONSTRAINT [FK_TransferOrderLines_OrderUom];
ALTER TABLE [inventory].[TransferOrderLines] DROP COLUMN [StockId], [OrderUomId], [OrderQuantity];
ALTER TABLE [inventory].[TransferOrders] DROP CONSTRAINT [FK_TransferOrders_Owner];
ALTER TABLE [inventory].[TransferOrders] DROP COLUMN [OwnerId], [ShipDate], [ExpectedDate], [VehicleRef], [ExternalRef];

IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'inventory.TransferOrders';
    EXEC [audit].[usp_EnableAudit] 'inventory.TransferOrderLines';
END;
");
    }
}
