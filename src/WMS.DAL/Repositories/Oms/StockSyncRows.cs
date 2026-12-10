namespace WMS.DAL.Repositories.Oms;

// ---- inputs for the sellable-quantity calculation ----

public sealed class StockSyncShopRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ChannelId { get; set; }
    public string ChannelCode { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string Status { get; set; } = "";
    public bool StockSyncEnabled { get; set; }
    public string StockAllocationMode { get; set; } = "Shared";
    public decimal? StockAllocationPct { get; set; }
    public DateTime? LastStockSyncAt { get; set; }
}

public sealed class StockSyncItemRow
{
    public Guid ChannelItemId { get; set; }
    public string ExternalItemId { get; set; } = "";
    public string ExternalVariationId { get; set; } = "";
    public string? LocationId { get; set; }
    public Guid? MappingId { get; set; }
    public string? MappingType { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? UomId { get; set; }
    public decimal? QuantityPerUnit { get; set; }
}

public sealed record BundleComponentRow(Guid SkuMappingId, Guid ProductId, Guid UomId, decimal Quantity, bool IsGift);

// Free quantity per product + UOM in the shop's warehouses: stock that counts
// as sellable minus allocations, minus OMS demand not allocated yet.
public sealed record SellableQtyRow(Guid ProductId, Guid UomId, decimal Quantity);

public sealed class StockSyncOwnerSettings
{
    public string SellableStage { get; set; } = "AfterPutaway";
    public int? MinShelfLifeDaysForSale { get; set; }
    public decimal DefaultBufferQty { get; set; }
    public decimal DefaultBufferPct { get; set; }
    public decimal BlackoutBufferPct { get; set; }
}

public sealed record StockBufferRuleRow(Guid Id, Guid? ShopId, Guid? ProductId, decimal? BufferQty, decimal? BufferPct);

public sealed record ShopStockAllocationRow(Guid ProductId, string Mode, decimal Value);

public sealed record ComputedStockLevel(Guid ChannelItemId, decimal Quantity);

public sealed record PlatformBlackoutRow(Guid Id, string ApiGroup, DateTime StartsAt, DateTime EndsAt, string Title);

public sealed class StockPushCandidateRow
{
    public Guid ChannelItemId { get; set; }
    public string ExternalItemId { get; set; } = "";
    public string ExternalVariationId { get; set; } = "";
    public string? LocationId { get; set; }
    public decimal ComputedQty { get; set; }
    public decimal? LastPushedQty { get; set; }
    public string LastPushStatus { get; set; } = "";
}

// ---- screen ----

public sealed class StockLevelListRow
{
    public Guid ChannelItemId { get; set; }
    public Guid ShopId { get; set; }
    public string ShopName { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string? VariationName { get; set; }
    public string? SellerSku { get; set; }
    public string MappingStatus { get; set; } = "";
    public string? ProductCode { get; set; }
    public decimal? ComputedQty { get; set; }
    public DateTime? LastComputedAt { get; set; }
    public decimal? LastPushedQty { get; set; }
    public DateTime? LastPushedAt { get; set; }
    public string LastPushStatus { get; set; } = "Never";
    public string? LastError { get; set; }
    public decimal? PlatformReportedQty { get; set; }
    public bool SyncEnabled { get; set; } = true;
    public bool NeedsPush { get; set; }
}

public sealed record StockLevelFilter(Guid OwnerId, Guid? ShopId, string? Search, bool ProblemsOnly, int Top = 300);

public sealed class StockSyncLogRow
{
    public long Id { get; set; }
    public decimal QtySent { get; set; }
    public string TriggerType { get; set; } = "";
    public string Result { get; set; } = "";
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed record StockShopSettingsSave(Guid ShopId, bool StockSyncEnabled, string Mode, decimal? Pct);

public sealed record OwnerBufferSave(decimal DefaultBufferQty, decimal DefaultBufferPct, decimal BlackoutBufferPct, int? MinShelfLifeDaysForSale);
