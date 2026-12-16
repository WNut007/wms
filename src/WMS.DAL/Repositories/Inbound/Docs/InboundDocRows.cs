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
    public string TrackingMethod { get; set; } = "None";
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
    public List<ReceiptLine> Lines { get; set; } = new();
}

public sealed class ReceiptLine
{
    public Guid? Id { get; set; }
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
    // PO context (Receive-by-PO), base units
    public decimal? Ordered { get; set; }
    public decimal? ReceivedBefore { get; set; }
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
}

public sealed record InboundLocationItem(Guid Id, string Code, string? ZoneType);
