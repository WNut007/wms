using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Virtual kit (BOM) on inbound documents. A virtual kit has no stock of its own, so a kit entered on a
// PO / ASN / receipt is exploded into one line per BOM component (stock is kept per component). The
// component lines carry the "master group": KitProductId (the kit SKU), KitGroupNo (group number on the
// document), KitQuantity (kits, base unit of the kit) and QtyPerKit (component base qty per kit). No
// kit line is stored, so receiving, putaway and PO status logic stay per component. Kits received =
// MIN(component received / QtyPerKit) per group. On a receipt KitQuantity = whole kits that arrived in
// that receipt (parts are counted as they arrive), so it may be 0 there.
//
// Indexes: the group is read with the document's lines (already by PurchaseOrderId / AsnId /
// ReceivingHeaderId), so no extra index. KitProductId has an FK for "where is this kit used".
[Migration(20261219105L)]
[Tags("Tenant")]
public class Migration_20261219_105_InboundKitLines : MigrationBase
{
    private static readonly (string Table, string Short)[] T =
    {
        ("inbound.PurchaseOrderLines", "PurchaseOrderLines"),
        ("inbound.AsnLines", "AsnLines"),
        ("inbound.ReceivingLines", "ReceivingLines"),
    };

    private const string Rebuild = @"
IF OBJECT_ID('{0}') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id = OBJECT_ID('{0}') AND name LIKE 'TR[_]%[_]Audit')
    EXEC [audit].[usp_EnableAudit] @Table = '{0}';";

    public override void Up()
    {
        foreach (var (t, s) in T)
        {
            Execute.Sql($@"
ALTER TABLE {t} ADD
    KitProductId UNIQUEIDENTIFIER NULL CONSTRAINT FK_{s}_KitProduct REFERENCES master.Products(Id),
    KitGroupNo   INT              NULL,
    KitQuantity  DECIMAL(18,4)    NULL,
    QtyPerKit    DECIMAL(18,6)    NULL,
    CONSTRAINT CK_{s}_Kit CHECK ((KitProductId IS NULL AND KitGroupNo IS NULL AND KitQuantity IS NULL AND QtyPerKit IS NULL)
        OR (KitProductId IS NOT NULL AND KitGroupNo > 0 AND KitQuantity {(s == "ReceivingLines" ? ">=" : ">")} 0 AND QtyPerKit > 0));");
            Execute.Sql(string.Format(Rebuild, t));
        }
    }

    public override void Down()
    {
        foreach (var (t, s) in T)
        {
            Execute.Sql($@"
ALTER TABLE {t} DROP CONSTRAINT CK_{s}_Kit, FK_{s}_KitProduct;
ALTER TABLE {t} DROP COLUMN KitProductId, KitGroupNo, KitQuantity, QtyPerKit;");
            Execute.Sql(string.Format(Rebuild, t));
        }
    }
}
