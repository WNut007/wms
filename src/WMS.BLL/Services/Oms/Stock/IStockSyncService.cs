namespace WMS.BLL.Services.Oms.Stock;

public sealed record StockSyncRunResult(int ShopsComputed, int ItemsPushed, int ItemsFailed, int ItemsImported);

// Blackout: title of the platform blackout holding the push. Problem: why nothing could be sent (e.g. shop token unreadable).
public sealed record StockPushOutcome(int Computed, int Pushed, int Failed, string? Blackout, string? Problem = null);

// Outbound stock: what each platform shop may sell, pushed to the platform.
// Runs in the connector worker every minute; the screen can force a shop.
public interface IStockSyncService
{
    // Worker pass: catalogue refresh (every few hours per shop), recompute, push.
    Task<StockSyncRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);

    // "Push now": recompute and push every item of the shop, changed or not.
    Task<StockPushOutcome> PushShopNowAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default);

    // "Pull listings": reads the shop's live items from the platform, auto-maps by seller SKU.
    Task<int> ImportItemsAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default);
}
