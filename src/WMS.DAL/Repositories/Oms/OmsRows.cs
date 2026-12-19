using WMS.Domain.Entities.Oms;

namespace WMS.DAL.Repositories.Oms;

// Read projections for the OMS order slice. Classes (not positional records) so
// Dapper binds by name and tolerates column-type widening (see the Dapper record
// binding note in CLAUDE.md, Day 9 hotfix bundle).

public sealed class ChannelOrderListRow
{
    public Guid Id { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public string Status { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public decimal Pieces { get; set; }
    public decimal TotalAmount { get; set; }
    public string PaymentMethod { get; set; } = "";
    public string PaymentStatus { get; set; } = "";
    public string DeliveryMethod { get; set; } = "";
    public string? RecipientName { get; set; }
    public string? Province { get; set; }
    public string? OpenHoldReason { get; set; }
    public string? OpenHoldDetail { get; set; }
}

// Keyset position: the sort value of the last (or first) row on screen plus its Id.
public sealed record ChannelOrderCursor(DateTime SortValue, Guid Id);

public enum ChannelOrderSort
{
    OrderedAtDesc,
    OrderedAtAsc,
    ShipByAsc,
}

public sealed record ChannelOrderQuery(
    Guid OwnerId,
    IReadOnlyList<string>? Statuses = null,
    Guid? ShopId = null,
    string? ChannelCode = null,
    string? PaymentMethod = null,
    string? Search = null,
    DateTime? OrderedFrom = null,
    DateTime? OrderedTo = null,
    ChannelOrderSort Sort = ChannelOrderSort.OrderedAtDesc,
    ChannelOrderCursor? After = null,
    ChannelOrderCursor? Before = null,
    int PageSize = 25);

public sealed class ChannelOrderPage
{
    public List<ChannelOrderListRow> Items { get; set; } = new();
    public int Total { get; set; }
    public bool HasNext { get; set; }
    public bool HasPrevious { get; set; }
    public ChannelOrderCursor? First { get; set; }
    public ChannelOrderCursor? Last { get; set; }
}

public sealed class StatusCount
{
    public string Status { get; set; } = "";
    public int Count { get; set; }
}

public sealed class ChannelOrderHeaderRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string OwnerCode { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public Guid ShopId { get; set; }
    public string ShopName { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public string IntakeSource { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string PaymentMethod { get; set; } = "";
    public string PaymentStatus { get; set; } = "";
    public decimal CodAmount { get; set; }
    public decimal ItemsSubtotal { get; set; }
    public decimal ShippingFeeBuyer { get; set; }
    public decimal SellerDiscount { get; set; }
    public decimal TotalAmount { get; set; }
    public string DeliveryMethod { get; set; } = "";
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? PostalCode { get; set; }
    public Guid? SubDistrictId { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string AddressQuality { get; set; } = "";
    public string? BuyerNote { get; set; }
    public string? SellerNote { get; set; }
    public string? CancelReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public int Version { get; set; }
}

public sealed class ChannelOrderLineRow
{
    public Guid Id { get; set; }
    public int LineNumber { get; set; }
    public string? SellerSku { get; set; }
    public string ItemName { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineDiscount { get; set; }
    public decimal LineTotal { get; set; }
    public string Status { get; set; } = "";
    public Guid? ProductId { get; set; }
    public string? ProductCode { get; set; }
    public Guid? UomId { get; set; }
    public string? UomCode { get; set; }
    public string LineKind { get; set; } = "Item";
    public int? ParentLineNumber { get; set; }
}

public sealed class ChannelOrderHoldRow
{
    public Guid Id { get; set; }
    public string ReasonCode { get; set; } = "";
    public string? Detail { get; set; }
    public string Status { get; set; } = "";
    public string? ResolutionAction { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
}

public sealed class ChannelOrderDetail
{
    public ChannelOrderHeaderRow Header { get; init; } = new();
    public IReadOnlyList<ChannelOrderLineRow> Lines { get; init; } = Array.Empty<ChannelOrderLineRow>();
    public IReadOnlyList<ChannelOrderHoldRow> Holds { get; init; } = Array.Empty<ChannelOrderHoldRow>();
    public IReadOnlyList<ChannelOrderStatusChange> History { get; init; } = Array.Empty<ChannelOrderStatusChange>();
}

// Write model for one line of an off-platform order. For a product line the repository resolves the
// Owner's MANUAL / IMPORT shop item + SKU mapping for (ProductId, UomId) inside the
// same transaction as the order insert.
public sealed record NewChannelOrderLine(
    int LineNumber,
    Guid ProductId,
    string ProductCode,
    string ProductName,
    Guid UomId,
    string UomCode,
    decimal Quantity,
    decimal UnitPrice,
    decimal LineDiscount,
    // Set for an Owner-defined seller SKU (pack / bundle): the line points at
    // that item + its current mapping; ProductId / UomId are then Guid.Empty.
    Guid? ChannelItemId = null,
    Guid? SkuMappingId = null,
    // Total weight of the line (quantity × unit weight), when the unit weight is known.
    decimal? WeightKg = null,
    // Lot match criteria JSON (see WMS.Common.Inventory.LotCriteria); null = any lot.
    string? LotCriteria = null,
    // Virtual kit: Kit line (price, never shipped as such) + Component lines pointing at it by line number.
    string LineKind = "Item",
    int? ParentLineNumber = null,
    Guid? BomId = null,
    decimal? QtyPerKit = null,
    decimal? PriceShare = null);

public sealed record NewChannelOrderHold(string ReasonCode, string? Detail);

public sealed class GeoPostalMatch
{
    public string PostalCode { get; set; } = "";
    public Guid SubDistrictId { get; set; }
    public string SubDistrictCode { get; set; } = "";
    public string SubDistrictTh { get; set; } = "";
    public string SubDistrictEn { get; set; } = "";
    public Guid DistrictId { get; set; }
    public string DistrictTh { get; set; } = "";
    public string DistrictEn { get; set; } = "";
    public Guid ProvinceId { get; set; }
    public string ProvinceTh { get; set; } = "";
    public string ProvinceEn { get; set; } = "";
}

public sealed class OwnerProductHit
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public string? OwnerSku { get; set; }
    public string? Barcode { get; set; }
    public string? Brand { get; set; }
    public Guid BaseUomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public decimal? DefaultPrice { get; set; }
}

public sealed class ProductUomOption
{
    public Guid ProductId { get; set; }
    public Guid UomId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Factor { get; set; }
    public bool IsBase { get; set; }
    public decimal? Price { get; set; }
    // Weight of one of this unit (UomConversions.WeightKg, else base weight × factor). Null when unknown.
    public decimal? WeightKg { get; set; }
}

// An exact-match hit from a batch lookup: Key is the code / SKU / barcode that was asked for.
public sealed class OwnerProductKeyHit
{
    public string Key { get; set; } = "";
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? OwnerSku { get; set; }
    public string? Barcode { get; set; }
    public string? Brand { get; set; }
    public Guid BaseUomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public decimal? DefaultPrice { get; set; }

    public OwnerProductHit ToHit() => new()
    {
        ProductId = ProductId, Code = Code, Name = Name, OwnerSku = OwnerSku, Barcode = Barcode, Brand = Brand,
        BaseUomId = BaseUomId, BaseUomCode = BaseUomCode, DefaultPrice = DefaultPrice,
    };
}

// The whole sellable catalogue of one Owner for the order-entry screen (searched in the browser).
public sealed class OwnerCatalogProduct
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public string? OwnerSku { get; set; }
    public string? Barcode { get; set; }
    public Guid BaseUomId { get; set; }
    public Guid PackKeyId { get; set; }
    public int RecentOrders { get; set; }   // order lines in the last 90 days, for "สั่งบ่อย"
}

public sealed record OwnerCatalog(
    IReadOnlyList<OwnerCatalogProduct> Products, IReadOnlyList<ProductUomOption> Uoms, bool Complete);

public sealed class ShopOption
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string ShopCode { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class BulkJobRowView
{
    public int RowNo { get; set; }
    public string Severity { get; set; } = "";
    public string? ColumnName { get; set; }
    public string? RawValue { get; set; }
    public string ReasonCode { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class OrderUpdateFields
{
    public string ExternalOrderId { get; set; } = "";
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? PostalCode { get; set; }
    public Guid? SubDistrictId { get; set; }
    public Guid? DistrictId { get; set; }
    public Guid? ProvinceId { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string? SellerNote { get; set; }
}
