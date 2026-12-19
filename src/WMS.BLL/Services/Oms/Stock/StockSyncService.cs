using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Stock;

public sealed class StockSyncService : IStockSyncService
{
    private const int PushBatch = 200;
    private const int MaxItemPages = 20;
    private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FullResyncEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan PreBlackoutWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ImportItemsEvery = TimeSpan.FromHours(6);

    private readonly IOmsRepositoryFactory _repos;
    private readonly PlatformContextFactory _contexts;
    private readonly PlatformOrderIngestor _ingestor;
    private readonly ILogger<StockSyncService> _logger;
    private readonly Func<DateTime> _clock;

    public StockSyncService(IOmsRepositoryFactory repos, PlatformContextFactory contexts, PlatformOrderIngestor ingestor,
        ILogger<StockSyncService> logger, Func<DateTime>? clock = null)
    {
        _repos = repos;
        _contexts = contexts;
        _ingestor = ingestor;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public async Task<StockSyncRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        int computed = 0, pushed = 0, failed = 0, imported = 0;
        var integ = _repos.Integration(tenantId);
        foreach (var shop in await _repos.StockSync(tenantId).GetPlatformShopsAsync(null, ct))
        {
            // A failed listing import must not stop the push below.
            try
            {
                var cursor = await integ.GetCursorAsync(shop.Id, "Items", ct);
                if (cursor?.LastRunAt is null || cursor.LastRunAt < _clock() - ImportItemsEvery
                    || (cursor.LastRunStatus == "Failed" && cursor.CursorValue is not null))
                    imported += await ImportCoreAsync(tenantId, shop.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Listing import failed for shop {ShopId}", shop.Id);
                await integ.SaveCursorAsync(shop.Id, "Items", null, null, null, "Failed", "Import failed: " + ex.GetType().Name, ct);
            }

            if (!shop.StockSyncEnabled) continue;
            try
            {
                var r = await SyncShopAsync(tenantId, shop, manual: false, ct);
                computed++;
                pushed += r.Pushed;
                failed += r.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Stock sync failed for shop {ShopId}", shop.Id);
            }
        }
        return new StockSyncRunResult(computed, pushed, failed, imported);
    }

    public async Task<StockPushOutcome> PushShopNowAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default)
    {
        var repo = _repos.StockSync(tenantId);
        var shop = (await repo.GetPlatformShopsAsync(ownerId, ct)).FirstOrDefault(s => s.Id == shopId)
            ?? throw new InvalidOperationException("ร้านนี้ยังไม่ได้เชื่อมต่อ หรือการเชื่อมต่อหมดอายุ");
        if (!shop.StockSyncEnabled) throw new InvalidOperationException("ร้านนี้ปิดการส่งสต็อกอยู่");
        await repo.MarkShopForPushAsync(ownerId, shopId, ct);
        return await SyncShopAsync(tenantId, shop, manual: true, ct);
    }

    public async Task<int> ImportItemsAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default)
    {
        var shop = await _repos.Integration(tenantId).GetPlatformShopAsync(shopId, ct);
        if (shop is null || shop.OwnerId != ownerId) throw new KeyNotFoundException();
        if (shop.Status != "Active") throw new InvalidOperationException("ร้านนี้ไม่ได้เปิดใช้งานอยู่");
        return await ImportCoreAsync(tenantId, shopId, ct);
    }

    // ---------------- compute + push ----------------

    private async Task<StockPushOutcome> SyncShopAsync(Guid tenantId, StockSyncShopRow shop, bool manual, CancellationToken ct)
    {
        var repo = _repos.StockSync(tenantId);
        var now = _clock();
        var blackout = await repo.GetBlackoutAsync(shop.ChannelId, now, now + PreBlackoutWindow, ct);
        var inBlackout = blackout is not null && blackout.StartsAt <= now;
        var preBlackout = blackout is not null && !inBlackout;

        var count = await ComputeAsync(tenantId, shop, preBlackout, ct);
        if (inBlackout)
        {
            await repo.MarkBlackoutAsync(shop.Id, ct);
            return new StockPushOutcome(count, 0, 0, blackout!.Title);
        }

        var candidates = await repo.GetPushCandidatesAsync(shop.Id, manual ? DateTime.MaxValue : now - RetryFailedAfter, PushBatch, ct);
        if (candidates.Count == 0) return new StockPushOutcome(count, 0, 0, null);

        var integ = _repos.Integration(tenantId);
        var platformShop = await integ.GetPlatformShopAsync(shop.Id, ct);
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
        var auth = platformShop is null || ctx is null ? null : await _contexts.ShopAuthAsync(tenantId, platformShop, ct);
        if (ctx is null || auth is null) return new StockPushOutcome(count, 0, 0, null, "ยังไม่ได้ใส่ key แพลตฟอร์ม หรือสิทธิ์ของร้านใช้ไม่ได้ กรุณาเชื่อมต่อร้านใหม่");

        int pushed = 0, failed = 0;
        try
        {
            var updates = candidates.Select(c => new PlatformStockUpdate(c.ExternalItemId, c.ExternalVariationId,
                (int)Math.Max(0, Math.Floor(c.ComputedQty)), c.LocationId)).ToList();
            IReadOnlyList<PlatformStockResult> results;
            try
            {
                results = await _contexts.Adapter(shop.ChannelCode).UpdateStockAsync(ctx, auth, updates, ct);
            }
            catch (PlatformApiException ex)
            {
                foreach (var c in candidates)
                    await repo.RecordPushAsync(shop.Id, c.ChannelItemId, c.ComputedQty, Trigger(c, manual, preBlackout), "Failed",
                        ex.ErrorCode, ex.Message, ct);
                if (ex.Kind == PlatformFailureKind.Auth)
                    await integ.MarkRefreshFailedAsync(shop.Id, ex.Message, revoked: false, 3, ct);
                return new StockPushOutcome(count, 0, candidates.Count, null);
            }

            var byKey = results.GroupBy(r => (r.ItemId, r.VariationId)).ToDictionary(g => g.Key, g => g.First());
            foreach (var c in candidates)
            {
                var qty = Math.Max(0, Math.Floor(c.ComputedQty));
                if (byKey.TryGetValue((c.ExternalItemId, c.ExternalVariationId), out var r) && r.Ok)
                {
                    await repo.RecordPushAsync(shop.Id, c.ChannelItemId, qty, Trigger(c, manual, preBlackout), "Ok", null, null, ct);
                    pushed++;
                }
                else
                {
                    var result = r?.ErrorCode is { } code && IsBlocked(code) ? "BlockedByPlatform" : "Failed";
                    await repo.RecordPushAsync(shop.Id, c.ChannelItemId, qty, Trigger(c, manual, preBlackout), result,
                        r?.ErrorCode ?? "no_result", r?.Message ?? "Platform did not return a result for this item.", ct);
                    failed++;
                }
            }
        }
        finally
        {
            await PlatformContextFactory.FlushCallsAsync(integ, ctx, shop.Id, null, ct);
        }
        return new StockPushOutcome(count, pushed, failed, null);
    }

    internal static string Trigger(StockPushCandidateRow c, bool manual, bool preBlackout) =>
        manual ? "Manual"
        : preBlackout ? "PreBlackout"
        : c.LastPushStatus == "Blackout" ? "PostBlackout"
        : c.LastPushedQty == c.ComputedQty ? "FullSync"
        : "Event";

    // Platform says no to this item for a reason a retry will not fix (listing banned, under review, locked by a campaign).
    private static bool IsBlocked(string code) =>
        code.Contains("ban", StringComparison.OrdinalIgnoreCase)
        || code.Contains("lock", StringComparison.OrdinalIgnoreCase)
        || code.Contains("promotion", StringComparison.OrdinalIgnoreCase);

    internal async Task<int> ComputeAsync(Guid tenantId, StockSyncShopRow shop, bool preBlackout, CancellationToken ct)
    {
        var repo = _repos.StockSync(tenantId);
        var items = await repo.GetMappedItemsAsync(shop.Id, ct);
        if (items.Count == 0) return 0;

        var components = await repo.GetComponentsAsync(
            items.Where(i => i.MappingType == "Bundle" && i.MappingId is not null).Select(i => i.MappingId!.Value).Distinct().ToList(), ct);
        var compsByMapping = components.GroupBy(c => c.SkuMappingId).ToDictionary(g => g.Key, g => (IReadOnlyList<BundleComponentRow>)g.ToList());
        var productIds = items.Where(i => i.ProductId is not null).Select(i => i.ProductId!.Value)
            .Concat(components.Select(c => c.ProductId)).Distinct().ToList();

        var warehouses = await _repos.Fulfillment(tenantId).GetCandidateWarehousesAsync(shop.OwnerId, shop.Id, ct);
        var free = (await repo.GetSellableAsync(shop.OwnerId, warehouses, productIds, _clock(), ct))
            .ToDictionary(r => (r.ProductId, r.UomId), r => r.Quantity);
        var owner = await repo.GetOwnerSettingsAsync(shop.OwnerId, ct);
        var rules = await repo.GetBufferRulesAsync(shop.OwnerId, ct);
        var allocations = (await repo.GetShopAllocationsAsync(shop.Id, ct)).ToDictionary(a => a.ProductId);
        var extraPct = preBlackout ? owner.BlackoutBufferPct : 0m;

        decimal ShopQty(Guid productId, Guid uomId) => StockSyncCalculator.ShopQuantity(
            free.GetValueOrDefault((productId, uomId)), StockSyncCalculator.PickRule(rules, shop.Id, productId), owner,
            shop.StockAllocationMode, shop.StockAllocationPct, allocations.GetValueOrDefault(productId), extraPct);

        var levels = items.Select(i => new ComputedStockLevel(i.ChannelItemId, StockSyncCalculator.ItemQuantity(i,
            i.MappingId is { } m && compsByMapping.TryGetValue(m, out var cs) ? cs : Array.Empty<BundleComponentRow>(), ShopQty)))
            .ToList();
        await repo.SaveComputedAsync(shop.Id, levels, _clock() - FullResyncEvery, ct);
        return levels.Count;
    }

    // ---------------- catalogue ----------------

    private async Task<int> ImportCoreAsync(Guid tenantId, Guid shopId, CancellationToken ct)
    {
        var integ = _repos.Integration(tenantId);
        var shop = await integ.GetPlatformShopAsync(shopId, ct);
        if (shop is null) return 0;
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
        var auth = ctx is null ? null : await _contexts.ShopAuthAsync(tenantId, shop, ct);
        if (ctx is null || auth is null)
        {
            await integ.SaveCursorAsync(shop.Id, "Items", null, null, null, "Skipped", "App or shop token missing", ct);
            return 0;
        }

        var stock = _repos.StockSync(tenantId);
        var cursor = await integ.GetCursorAsync(shop.Id, "Items", ct);
        var page = cursor?.LastRunStatus == "Ok" ? null : cursor?.CursorValue;   // resume a cut-off import
        var count = 0;
        try
        {
            for (var i = 0; i < MaxItemPages; i++)
            {
                var result = await _contexts.Adapter(shop.ChannelCode).ListItemsAsync(ctx, auth, page, ct);
                foreach (var it in result.Items.Where(x => x.ItemId.Length > 0))
                {
                    var link = await integ.EnsurePlatformItemAsync(shop.Id, new PlatformItemUpsert(
                        Cut(it.ItemId)!, Cut(it.VariationId) ?? "", Cut(it.SellerSku), it.ItemName, it.VariationName, it.Price), ct);
                    await stock.SetItemPlatformStockAsync(link.ItemId, Cut(it.LocationId), it.Stock, ct);
                    if (link.MappingId is null && link.MappingStatus is "Unmapped" or "Suggested")
                        await _ingestor.TryAutoMapAsync(tenantId, shop.OwnerId, link, ct);
                    count++;
                }
                page = result.NextCursor;
                if (page is null) break;
            }
            await integ.SaveCursorAsync(shop.Id, "Items", page, null, null, page is null ? "Ok" : "Failed",
                page is null ? null : "More pages left; continues next run", ct);
        }
        catch (PlatformApiException ex)
        {
            await integ.SaveCursorAsync(shop.Id, "Items", page, null, null, "Failed", ex.Message, ct);
            if (ex.Kind == PlatformFailureKind.Auth)
                await integ.MarkRefreshFailedAsync(shop.Id, ex.Message, revoked: false, 3, ct);
        }
        finally
        {
            await PlatformContextFactory.FlushCallsAsync(integ, ctx, shop.Id, null, ct);
        }
        return count;
    }

    private static string? Cut(string? s) => s is null ? null : s.Length > 100 ? s[..100] : s;
}
