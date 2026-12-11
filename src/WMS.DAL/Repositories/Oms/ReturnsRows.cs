namespace WMS.DAL.Repositories.Oms;

// Returns (returns.* tables): requests (what should come back) and receipts (what arrived).

public sealed class ReturnListRow
{
    public Guid Id { get; set; }
    public string ReturnNumber { get; set; } = "";
    public string ReturnType { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid? ChannelOrderId { get; set; }
    public string? OrderNumber { get; set; }
    public string? RecipientName { get; set; }
    public string? ReturnTrackingNumber { get; set; }
    public string? ReasonText { get; set; }
    public string? WarehouseName { get; set; }
    public decimal ExpectedQty { get; set; }
    public decimal ReceivedQty { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReceivedAt { get; set; }
}

public sealed record ReturnFilter(Guid OwnerId, string Tab, string? Search, int Top = 200);

public sealed class ReturnSummary
{
    public int Open { get; set; }
    public int Received { get; set; }
    public int Completed { get; set; }
}

public sealed class ReturnDetailLine
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public Guid UomId { get; set; }
    public string UomCode { get; set; } = "";
    public decimal ExpectedQuantity { get; set; }
    public decimal ReceivedQuantity { get; set; }
}

public sealed class ReturnReceiptLineRow
{
    public Guid Id { get; set; }
    public string ReceiptNumber { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UomCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public string Grade { get; set; } = "";
    public string Disposition { get; set; } = "";
    public string? LocationCode { get; set; }
    public DateTime? RestockedAt { get; set; }
    public string? InspectionNote { get; set; }
}

public sealed class ReturnDetail
{
    public ReturnListRow Header { get; set; } = new();
    public Guid? WarehouseId { get; set; }
    public IReadOnlyList<ReturnDetailLine> Lines { get; set; } = Array.Empty<ReturnDetailLine>();
    public IReadOnlyList<ReturnReceiptLineRow> Received { get; set; } = Array.Empty<ReturnReceiptLineRow>();
}

public sealed class ReturnLocationRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string ZoneType { get; set; } = "";
}

public sealed record ReturnReceiveLine(Guid ReturnRequestLineId, decimal Quantity, string Grade, string Disposition, Guid LocationId, string? Note);

// A received line whose stock is not written yet. HasMovement: the stock write happened but
// the line was not marked (crash in between): mark only, never write twice.
public sealed class ReturnLineToRestock
{
    public Guid Id { get; set; }
    public string ReceiptNumber { get; set; } = "";
    public Guid ProductId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid UomId { get; set; }
    public Guid LocationId { get; set; }
    public decimal Quantity { get; set; }
    public Guid? ReceivedBy { get; set; }
    public bool HasMovement { get; set; }
}
