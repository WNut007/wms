namespace WMS.DAL.Repositories.Inbound.Docs;

// ---------------- Purchase order document ----------------

public sealed class PoDocListRow
{
    public Guid Id { get; set; }
    public string PoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string? OwnerCode { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string WarehouseCode { get; set; } = "";
    public DateTime? OrderDate { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public string Source { get; set; } = "Manual";
    public string? ExternalRef { get; set; }
    public int LineCount { get; set; }
    public decimal OrderedBase { get; set; }
    public decimal ReceivedBase { get; set; }
    public DateTime CreatedAt { get; set; }
}

// Status "Pending" = Draft + Open + Receiving (not closed yet).
public sealed record PoDocFilter(
    string? Search, string? Status, Guid? OwnerId, Guid? SupplierId, Guid? WarehouseId, string? Source,
    int Page = 1, int PageSize = 50);

public sealed class PoDocEdit
{
    public Guid? Id { get; set; }
    public string? PoNumber { get; set; }
    public string Status { get; set; } = "Draft";
    public Guid? OwnerId { get; set; }
    public Guid? SupplierId { get; set; }
    public Guid WarehouseId { get; set; }
    public DateTime? OrderDate { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public string? ExternalRef { get; set; }
    public string Source { get; set; } = "Manual";
    public string? SourceRef { get; set; }
    public decimal OverReceivePct { get; set; }
    public string? Notes { get; set; }
    public string? CloseReason { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<PoDocLine> Lines { get; set; } = new();
}

public sealed class PoDocLine
{
    public Guid? Id { get; set; }
    public int LineNumber { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public string? PackKeyCode { get; set; }
    public Guid UomId { get; set; }                  // base unit
    public string? BaseUomCode { get; set; }
    public Guid? OrderUomId { get; set; }
    public string? OrderUomCode { get; set; }
    public decimal OrderFactor { get; set; } = 1m;
    public decimal? OrderQuantity { get; set; }
    public decimal ExpectedQuantity { get; set; }    // base
    public decimal ReceivedQuantity { get; set; }    // base
    public string Status { get; set; } = "Open";
    public string? ExpectedLot { get; set; }
    public DateTime? ExpectedExpiry { get; set; }
    public string TrackingMethod { get; set; } = "None";
    // virtual kit component (BOM explode): the master group this line belongs to
    public Guid? KitProductId { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public int? KitGroupNo { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
}

public sealed class PoReceiptRow
{
    public Guid Id { get; set; }
    public string ReceivingNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string? ReceivedByName { get; set; }
    public int LineCount { get; set; }
    public decimal TotalBase { get; set; }
    public string? Summary { get; set; }
}

public sealed class ProductHit
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PackKeyCode { get; set; }
    public Guid BaseUomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public string? MatchedBarcode { get; set; }
    public string? Barcode { get; set; }
    public string TrackingMethod { get; set; } = "None";
    public string KitType { get; set; } = "None";
}

// One BOM component of a virtual kit, as an inbound line would need it (explode on PO / ASN / receipt).
public sealed class KitPartHit
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PackKeyCode { get; set; }
    public Guid BaseUomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public string TrackingMethod { get; set; } = "None";
    public decimal QtyPerKit { get; set; }
}

public sealed record InboundLookupItem(Guid Id, string Code, string Name);
public sealed record InboundStatusCount(string Status, int Count);

// ---------------- Receipt document ----------------

public sealed class ReceiptListRow
{
    public Guid Id { get; set; }
    public string ReceivingNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string Mode { get; set; } = "PO";
    public string? PoNumber { get; set; }
    public int PoCount { get; set; }
    public string? AsnNumber { get; set; }
    public int UnlinkedLines { get; set; }
    public string? OwnerCode { get; set; }
    public string WarehouseCode { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public int LineCount { get; set; }
    public decimal TotalBase { get; set; }
    public string? ReceivedByName { get; set; }
}

public sealed record ReceiptFilter(
    string? Search, string? Status, string? Mode, Guid? OwnerId, Guid? WarehouseId, int Page = 1, int PageSize = 50);

public sealed class ReceiptEdit
{
    public Guid? Id { get; set; }
    public string? ReceivingNumber { get; set; }
    public string Status { get; set; } = "Draft";
    public string Mode { get; set; } = "PO";
    public Guid? PurchaseOrderId { get; set; }
    public string? PoNumber { get; set; }
    public Guid? OwnerId { get; set; }
    public Guid WarehouseId { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public string? BlindReason { get; set; }
    public string? VehicleRef { get; set; }
    public string? Notes { get; set; }
    public Guid? DefaultLocationId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
    public string? CancelReason { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? ExternalRef { get; set; }
    public Guid? AsnId { get; set; }
    public string? AsnNumber { get; set; }
    // receive by ASN: reason when the receipt does not cover the whole ASN (ASN closes "ShortReceived")
    public string? AsnCloseReason { get; set; }
    public List<ReceiptLine> Lines { get; set; } = new();
}

public sealed class ReceiptLine
{
    public Guid? Id { get; set; }
    // Stable key the screen keeps for the line across draft saves; serial scans hang off (receipt id, LineKey).
    public Guid? LineKey { get; set; }
    public int LineNumber { get; set; }
    public Guid? PurchaseOrderLineId { get; set; }
    public int? PoLineNumber { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public Guid UomId { get; set; }                  // base
    public string? BaseUomCode { get; set; }
    public Guid? EntryUomId { get; set; }
    public string? EntryUomCode { get; set; }
    public decimal? EntryQuantity { get; set; }
    public decimal ReceivedQuantity { get; set; }    // base
    public Guid? LocationId { get; set; }
    public string? LocationCode { get; set; }
    public string? LotNumber { get; set; }
    public DateTime? ManufactureDate { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? PalletNumber { get; set; }
    public string TrackingMethod { get; set; } = "None";
    // Supplier lot + Lot 1-10 by FieldKey (SupplierLotNumber, Attr01..Attr10). Stored as JSON in ReceivingLines.LotAttrs.
    public Dictionary<string, string?> Attrs { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LotAttrs
    {
        get
        {
            var keep = Attrs.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value!.Trim());
            return keep.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(keep);
        }
        set => Attrs = string.IsNullOrEmpty(value) ? new()
            : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(value) ?? new();
    }
    // PO context (Receive-by-PO), base units
    public decimal? Ordered { get; set; }
    public decimal? ReceivedBefore { get; set; }
    public string? PoNumber { get; set; }
    public Guid? PurchaseOrderId { get; set; }
    public DateTime? LinkedAt { get; set; }
    // ASN context (receive by ASN), base units
    public Guid? AsnLineId { get; set; }
    public decimal? AsnQuantity { get; set; }
    // virtual kit component (BOM explode): the master group this line belongs to
    public Guid? KitProductId { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public int? KitGroupNo { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
}

public sealed class OpenPoRow
{
    public Guid Id { get; set; }
    public string PoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? ExternalRef { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public int OpenLines { get; set; }
    public decimal OrderedBase { get; set; }
    public decimal ReceivedBase { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseCode { get; set; }
    public decimal OverReceivePct { get; set; }
}

public sealed class PoReceiveLine
{
    public Guid PurchaseOrderLineId { get; set; }
    public int LineNumber { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public Guid UomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public Guid? OrderUomId { get; set; }
    public decimal Ordered { get; set; }
    public decimal Received { get; set; }
    public string Status { get; set; } = "";
    public string? ExpectedLot { get; set; }
    public DateTime? ExpectedExpiry { get; set; }
    public string TrackingMethod { get; set; } = "None";
    // virtual kit component (BOM explode): the master group this line belongs to
    public Guid? KitProductId { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public int? KitGroupNo { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
}

public sealed record InboundLocationItem(Guid Id, string Code, string? ZoneType);


// ---------------- Link a blind receipt to a PO later ----------------

public sealed class LinkItem
{
    public Guid ReceivingLineId { get; set; }
    public Guid PurchaseOrderLineId { get; set; }
    public decimal Quantity { get; set; }            // base
}

public sealed class LinkBody
{
    public Guid PurchaseOrderId { get; set; }
    public List<LinkItem> Items { get; set; } = new();
}

// PO pane hint: posted blind receipts of the same Storer + warehouse with unlinked lines of this PO's SKUs.
public sealed class UnlinkedReceiptRow
{
    public Guid Id { get; set; }
    public string ReceivingNumber { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string? BlindReason { get; set; }
    public string? Summary { get; set; }
    public decimal TotalBase { get; set; }
}

// ---------------- ASN ----------------

public sealed class AsnListRow
{
    public Guid Id { get; set; }
    public string AsnNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string? OwnerCode { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? SupplierRef { get; set; }
    public string WarehouseCode { get; set; } = "";
    public DateTime? ExpectedAt { get; set; }
    public string Source { get; set; } = "Manual";
    public int LpnCount { get; set; }
    public int LineCount { get; set; }
    public int PoCount { get; set; }
    public string? PoNumbers { get; set; }
    public decimal QtyBase { get; set; }
    public decimal ReceivedBase { get; set; }
}

public sealed record AsnFilter(string? Search, string? Status, Guid? OwnerId, Guid? SupplierId, Guid? WarehouseId, int Page = 1, int PageSize = 50);

public sealed class AsnEdit
{
    public Guid? Id { get; set; }
    public string? AsnNumber { get; set; }
    public string Status { get; set; } = "Draft";
    public Guid? OwnerId { get; set; }
    public Guid? SupplierId { get; set; }
    public Guid WarehouseId { get; set; }
    public string? SupplierRef { get; set; }
    public DateTime? ExpectedAt { get; set; }
    public string? VehicleRef { get; set; }
    public string Source { get; set; } = "Manual";
    public string? SourceRef { get; set; }
    public string? Notes { get; set; }
    public string? CloseReason { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public List<AsnLine> Lines { get; set; } = new();
}

public sealed class AsnLine
{
    public Guid? Id { get; set; }
    public int LineNumber { get; set; }
    public string? LpnNumber { get; set; }
    public string? LpnType { get; set; }
    public Guid PurchaseOrderLineId { get; set; }
    public Guid? PurchaseOrderId { get; set; }
    public string? PoNumber { get; set; }
    public int? PoLineNumber { get; set; }
    public string? ExternalRef { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public Guid UomId { get; set; }                  // base
    public string? BaseUomCode { get; set; }
    public Guid? EntryUomId { get; set; }
    public string? EntryUomCode { get; set; }
    public decimal? EntryQuantity { get; set; }
    public decimal Quantity { get; set; }            // base
    public decimal ReceivedQuantity { get; set; }    // base
    public string? LotNumber { get; set; }
    public DateTime? ManufactureDate { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string TrackingMethod { get; set; } = "None";
    // PO line context (base): ordered, received, and already on OTHER open ASNs
    public decimal Ordered { get; set; }
    public decimal PoReceived { get; set; }
    public decimal OnOtherAsns { get; set; }
    public decimal OverReceivePct { get; set; }
    // virtual kit component (BOM explode): the master group this line belongs to
    public Guid? KitProductId { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public int? KitGroupNo { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
}

// F2 on the ASN page: open PO lines of the Storer + warehouse (+ supplier), any PO.
public sealed class AsnPoLineHit
{
    public Guid PurchaseOrderLineId { get; set; }
    public Guid PurchaseOrderId { get; set; }
    public string PoNumber { get; set; } = "";
    public string? ExternalRef { get; set; }
    public int LineNumber { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public Guid UomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public Guid? OrderUomId { get; set; }
    public decimal Ordered { get; set; }
    public decimal PoReceived { get; set; }
    public decimal OnOtherAsns { get; set; }
    public decimal OverReceivePct { get; set; }
    public string? ExpectedLot { get; set; }
    public DateTime? ExpectedExpiry { get; set; }
    public string TrackingMethod { get; set; } = "None";
    public string? SupplierCode { get; set; }
    // PO line is a virtual kit component: kit + the PO's group number, kits ordered, parts per kit, lines in the group
    public Guid? KitProductId { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public int? KitGroupNo { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
    public int KitLineCount { get; set; }
}

// Receive page: ASNs waiting to be received.
public sealed class OpenAsnRow
{
    public Guid Id { get; set; }
    public string AsnNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseCode { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? SupplierRef { get; set; }
    public string? VehicleRef { get; set; }
    public DateTime? ExpectedAt { get; set; }
    public int LpnCount { get; set; }
    public int LineCount { get; set; }
    public string? PoNumbers { get; set; }
    public decimal QtyBase { get; set; }
}

// ---------------- PO Excel import ----------------

public sealed class PoImportRefs
{
    public List<ImportOwner> Owners { get; set; } = new();
    public List<InboundLookupItem> Warehouses { get; set; } = new();
    public List<ImportProduct> Products { get; set; } = new();
    public List<WMS.DAL.Repositories.Inventory.TransferDocs.ProductUnit> Units { get; set; } = new();
    public List<ImportExistingPo> Existing { get; set; } = new();
}

public sealed class ImportOwner
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerType { get; set; } = "";
}

public sealed class ImportProduct
{
    public Guid Id { get; set; }
    public Guid? OwnerId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid BaseUomId { get; set; }
}

public sealed class ImportExistingPo
{
    public Guid Id { get; set; }
    public string PoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string ExternalRef { get; set; } = "";
    public Guid? SupplierId { get; set; }
}
