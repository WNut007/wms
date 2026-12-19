namespace WMS.DAL.Repositories.Inventory.TransferDocs;

public sealed class TransferDocListRow
{
    public Guid Id { get; set; }
    public string TransferNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public string FromWarehouseCode { get; set; } = "";
    public string ToWarehouseCode { get; set; } = "";
    public string? OwnerCode { get; set; }
    public DateTime? ShipDate { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public int LineCount { get; set; }
    public decimal TotalBase { get; set; }
    public DateTime RequestedAt { get; set; }
    public string? RequestedByName { get; set; }
}

public sealed record TransferDocFilter(
    string? Search, string? Status, Guid? OwnerId, Guid? FromWarehouseId, Guid? ToWarehouseId,
    int Page = 1, int PageSize = 50);

public sealed class TransferDocEdit
{
    public Guid? Id { get; set; }
    public string? TransferNumber { get; set; }
    public string Status { get; set; } = "Draft";
    public Guid FromWarehouseId { get; set; }
    public Guid ToWarehouseId { get; set; }
    public Guid? OwnerId { get; set; }
    public string Reason { get; set; } = "Replenish";
    public DateTime? ShipDate { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public string? VehicleRef { get; set; }
    public string? ExternalRef { get; set; }
    public string? Notes { get; set; }
    public Guid? RequestedBy { get; set; }
    public string? RequestedByName { get; set; }
    public DateTime? RequestedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? CancelReason { get; set; }
    public string? LossReason { get; set; }
    public List<TransferDocLine> Lines { get; set; } = new();
}

public sealed class TransferDocLine
{
    public Guid? Id { get; set; }
    public int LineNumber { get; set; }
    public Guid? StockId { get; set; }
    public long? StockNo { get; set; }
    public Guid ProductId { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public Guid OwnerId { get; set; }
    public Guid? LotId { get; set; }
    public string? LotNumber { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public Guid? PalletId { get; set; }
    public string? PalletNumber { get; set; }
    public Guid FromLocationId { get; set; }
    public string? FromLocationCode { get; set; }
    public Guid ToLocationId { get; set; }
    public string? ToLocationCode { get; set; }
    public Guid UomId { get; set; }                 // base unit (stock key)
    public string? BaseUomCode { get; set; }
    public Guid? OrderUomId { get; set; }
    public string? OrderUomCode { get; set; }
    public decimal OrderFactor { get; set; } = 1m;
    public decimal? OrderQuantity { get; set; }
    public decimal QtyRequested { get; set; }       // base
    public decimal? QtyDispatched { get; set; }
    public decimal? QtyReceived { get; set; }
    public string Status { get; set; } = "Pending";
    public string? Notes { get; set; }
    // live balance for the editor (OnHand - Allocated - other open transfers)
    public decimal? Available { get; set; }
}

public sealed class StockPickRow
{
    public Guid StockId { get; set; }
    public long? StockNo { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid LocationId { get; set; }
    public string LocationCode { get; set; } = "";
    public string? ZoneCode { get; set; }
    public string? ZoneType { get; set; }
    public Guid? LotId { get; set; }
    public string? LotNumber { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? LotStatus { get; set; }
    public Guid? PalletId { get; set; }
    public string? PalletNumber { get; set; }
    public Guid UomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public string? PackKeyCode { get; set; }
    public decimal OnHand { get; set; }
    public decimal Allocated { get; set; }
    public decimal OnTransfers { get; set; }
    public decimal Available { get; set; }
    // null = usable; otherwise why it cannot be transferred (Hold / QC / expired / blocked bin)
    public string? Blocked { get; set; }
}

public sealed record ProductUnit(Guid ProductId, Guid UomId, string Code, decimal QtyPerBase, byte LevelNo, string LevelType, bool UseReceive, bool UsePick);

public sealed record StockPickFilter(
    Guid WarehouseId, Guid OwnerId, string? Search, Guid? ZoneId, string? Location,
    bool IncludeBlocked, bool LpnOnly, Guid? ExcludeTransferId, int Take = 200);

public sealed record TransferLookupItem(Guid Id, string Code, string Name);
public sealed record TransferLocationItem(Guid Id, string Code, string? ZoneType);
public sealed record TransferStatusCount(string Status, int Count);
