using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsStockViewModel
{
    public LookupItem Owner { get; init; } = default!;
    public IReadOnlyList<StockSyncShopRow> Shops { get; init; } = Array.Empty<StockSyncShopRow>();
    public StockSyncOwnerSettings Settings { get; init; } = new();
    public IReadOnlyList<StockLevelListRow> Rows { get; init; } = Array.Empty<StockLevelListRow>();
    public Guid? ShopId { get; init; }
    public string? Search { get; init; }
    public bool Problems { get; init; }
}

public sealed class OmsStockShopForm
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = "Shared";
    public decimal? Pct { get; set; }
}

public sealed class OmsStockBufferForm
{
    public decimal BufferQty { get; set; }
    public decimal BufferPct { get; set; }
    public decimal BlackoutPct { get; set; }
    public int? MinShelfLifeDays { get; set; }
}
