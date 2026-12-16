namespace WMS.DAL.Repositories.Oms;

// Read / write shapes for the SKU mapping screen (oms.ChannelItems +
// oms.SkuMappings + oms.SkuMappingComponents).

public sealed record SkuItemQuery(
    Guid OwnerId,
    Guid? ShopId = null,
    string? MappingStatus = null,   // Unmapped | Mapped | Ignored, null = all
    string? Search = null,
    int Page = 1,
    int PageSize = 50);

public sealed class SkuItemRow
{
    public Guid Id { get; set; }
    public Guid ShopId { get; set; }
    public string ShopName { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ExternalItemId { get; set; } = "";
    public string ExternalVariationId { get; set; } = "";
    public string? SellerSku { get; set; }
    public string ItemName { get; set; } = "";
    public string? VariationName { get; set; }
    public decimal? LivePrice { get; set; }
    public string MappingStatus { get; set; } = "";
    public int Version { get; set; }
    public Guid? MappingId { get; set; }
    public string? MappingType { get; set; }
    public string? MatchMethod { get; set; }
    public DateTime? MappedAt { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public string? ProductNameEn { get; set; }
    public string? UomCode { get; set; }
    public decimal? QuantityPerUnit { get; set; }
    public int ComponentCount { get; set; }
    // OnHold orders of this Owner waiting on an UnmappedSku hold with a line on this item.
    public int WaitingOrders { get; set; }
}

public sealed record SkuItemPage(IReadOnlyList<SkuItemRow> Items, int Total);

public sealed class SkuComponentRow
{
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string? ProductNameEn { get; set; }
    public Guid UomId { get; set; }
    public string UomCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public bool IsGift { get; set; }
}

public sealed class SkuMappingHistoryRow
{
    public Guid Id { get; set; }
    public string MappingType { get; set; } = "";
    public string Status { get; set; } = "";
    public string MatchMethod { get; set; } = "";
    public DateTime EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public string? ProductCode { get; set; }
    public string? UomCode { get; set; }
    public decimal? QuantityPerUnit { get; set; }
    public int ComponentCount { get; set; }
    public string? CreatedByName { get; set; }
}

public sealed class SkuItemDetail
{
    public SkuItemRow Item { get; init; } = new();
    // Current mapping only: Single → its product / UOM; Bundle → components.
    public Guid? ProductId { get; init; }
    public Guid? UomId { get; init; }
    public IReadOnlyList<SkuComponentRow> Components { get; init; } = Array.Empty<SkuComponentRow>();
    public IReadOnlyList<SkuMappingHistoryRow> History { get; init; } = Array.Empty<SkuMappingHistoryRow>();
}

public sealed record NewSkuComponent(Guid ProductId, Guid UomId, decimal Quantity, bool IsGift);

public sealed record NewSkuMapping(
    string MappingType,               // Single | Bundle
    Guid? ProductId,
    Guid? UomId,
    decimal? QuantityPerUnit,
    IReadOnlyList<NewSkuComponent> Components,
    string MatchMethod);              // Manual | AutoSku | Import

// An Owner-defined seller SKU on an off-platform shop (a pack or a bundle)
// with a current mapping: what order entry and Excel import accept besides
// product codes.
public sealed class SellerSkuHit
{
    public Guid ItemId { get; set; }
    public Guid MappingId { get; set; }
    public string SellerSku { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string MappingType { get; set; } = "";
    public decimal? Price { get; set; }
}

public sealed class UnmappedItemRow
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public string? SellerSku { get; set; }
}

public sealed class WaitingOrderRow
{
    public Guid OrderId { get; set; }
    public int Version { get; set; }
}

public enum UnmappedHoldOutcome { NotReady, HoldClosed, Released }
