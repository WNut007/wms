namespace WMS.DAL.Repositories.Oms;

// Read/write projections for routing channel orders into WMS (oms.FulfillmentOrders).

public sealed class RoutingOrderRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ShopId { get; set; }
    public string ChannelCode { get; set; } = "";
    public string Status { get; set; } = "";
    public int Version { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public DateTime OrderedAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string DeliveryMethod { get; set; } = "";
    public decimal CodAmount { get; set; }
    public bool AllowSplitShipment { get; set; }
    // Shop override resolved against oms.OwnerSettings; HoldForDecision when neither is set.
    public string IncompleteStockMode { get; set; } = "HoldForDecision";
    public int OpenHolds { get; set; }
    public bool AutoAllocate { get; set; } = true;
}

// One channel order line resolved through its SKU mapping. A bundle line yields
// one row per component. MappingId null (or ProductId null) = not mapped.
public sealed class RoutingLineRow
{
    public Guid ChannelOrderLineId { get; set; }
    public int LineNumber { get; set; }
    public string ItemName { get; set; } = "";
    public string? SellerSku { get; set; }
    public Guid? MappingId { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? UomId { get; set; }
    public string? ProductCode { get; set; }
    public decimal Quantity { get; set; }
    public Guid? FromBundleSkuMappingId { get; set; }
    // Lot match criteria typed on the order line (JSON); not for bundle components.
    public string? LotCriteria { get; set; }
}

public sealed class WarehouseQtyRow
{
    public Guid WarehouseId { get; set; }
    public Guid ProductId { get; set; }
    public Guid UomId { get; set; }
    public decimal Quantity { get; set; }
}

public sealed record NewFulfillmentLine(
    int LineNumber, Guid ChannelOrderLineId, Guid ProductId, Guid UomId, decimal Quantity, Guid? FromBundleSkuMappingId);

public sealed class FulfillmentOrderView
{
    public Guid Id { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public int Sequence { get; set; }
    public string Status { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public string WarehouseCode { get; set; } = "";
    public string WarehouseName { get; set; } = "";
    public Guid? SalesOrderId { get; set; }
    public string? SoNumber { get; set; }
    public string? SoStatus { get; set; }
    public string? RoutingStrategy { get; set; }
    public DateTime? RoutedAt { get; set; }
    public DateTime? ShippedAt { get; set; }
    public decimal CodAmount { get; set; }
    public string? WmsCancelResult { get; set; }
    // Handed to a customer's own warehouse system instead of our WMS.
    public Guid? ExternalConnectionId { get; set; }
    public string? ExternalConnectionName { get; set; }
    public DateTime? ExternalAckedAt { get; set; }
    public string? ExternalReference { get; set; }
    public string? CarrierName { get; set; }
    public string? TrackingNumber { get; set; }
    public int LineCount { get; set; }
    public decimal TotalQuantity { get; set; }
}
