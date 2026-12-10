namespace WMS.DAL.Repositories.Oms;

// Rows for the hand-off to a customer's own warehouse system (external WMS).

public sealed class ExternalWmsConnectionRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string ApiKeyLast4 { get; set; } = "";
    public string? WebhookUrl { get; set; }
    public bool HasWebhookSecret { get; set; }
    public bool IsActive { get; set; }
    public DateTime? LastCallAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public int Version { get; set; }
    public int OpenParts { get; set; }
    public int NotTaken { get; set; }
    public int PushFailing { get; set; }
    public IReadOnlyList<ExternalWarehouseLink> Warehouses { get; set; } = Array.Empty<ExternalWarehouseLink>();
}

public sealed class ExternalWarehouseLink
{
    public Guid ConnectionId { get; set; }
    public Guid WarehouseId { get; set; }
    public string WarehouseCode { get; set; } = "";
    public string WarehouseName { get; set; } = "";
    public string ExternalCode { get; set; } = "";
}

// A warehouse row the settings form can offer; LinkedTo = the connection that runs it now.
public sealed class ExternalWarehouseOption
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid? LinkedTo { get; set; }
}

public sealed record ExternalWarehouseInput(Guid WarehouseId, string ExternalCode);

public sealed class ExternalWmsAuthRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
}

public sealed class ExternalWmsCallRow
{
    public string Operation { get; set; } = "";
    public string? Reference { get; set; }
    public int StatusCode { get; set; }
    public string? Message { get; set; }
    public DateTime CalledAt { get; set; }
}

public sealed class ExternalOutboxRow
{
    public long Id { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid FulfillmentOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string EventType { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? GaveUpAt { get; set; }
    public string? LastError { get; set; }
    public string? WebhookUrl { get; set; }
    public byte[]? WebhookSecretEnc { get; set; }
}

// What the external system is sent for one warehouse part (fulfilment order).
public sealed class ExternalOrderRow
{
    public Guid Id { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string WarehouseCode { get; set; } = "";
    public string ExternalWarehouseCode { get; set; } = "";
    public string OwnerCode { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string OrderNumber { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string DeliveryMethod { get; set; } = "";
    public string? PlatformCarrierName { get; set; }
    public decimal CodAmount { get; set; }
    public string Currency { get; set; } = "THB";
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string? PostalCode { get; set; }
    public string Country { get; set; } = "TH";
    public string? BuyerNote { get; set; }
    public DateTime? ExternalAckedAt { get; set; }
    public string? ExternalReference { get; set; }
    public DateTime? CancelRequestedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public IReadOnlyList<ExternalOrderLineRow> Lines { get; set; } = Array.Empty<ExternalOrderLineRow>();
}

public sealed class ExternalOrderLineRow
{
    public Guid FulfillmentOrderId { get; set; }
    public int LineNumber { get; set; }
    public string Sku { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string Uom { get; set; } = "";
    public decimal Quantity { get; set; }
}

// One part as the API sees it, for the state checks before a change.
public sealed class ExternalPartRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ChannelOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime? ExternalAckedAt { get; set; }
    public string? ExternalReference { get; set; }
    public string? WmsCancelResult { get; set; }
}

public sealed record ExternalStockItem(string OwnerCode, string Sku, string? Uom, decimal Available);

// A reported item the stock call could not match (unknown owner / SKU / unit).
public sealed record ExternalStockReject(int Index, string Reason);

public sealed record ExternalStockResult(int Saved, int Zeroed, IReadOnlyList<ExternalStockReject> Rejected);
