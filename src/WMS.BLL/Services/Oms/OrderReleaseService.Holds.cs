using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms;

// Routing preview, orders held for stock (split decision, retry when stock
// arrives) and automatic WMS allocation after release.
public sealed partial class OrderReleaseService
{
    private static readonly TimeSpan StockHoldIdle = TimeSpan.FromMinutes(10);
    private const int JobBatch = 100;

    private sealed record PlanInput(
        RoutingPlan Plan,
        IReadOnlyList<RoutingLine> Lines,
        IReadOnlyList<Guid> Warehouses,
        IReadOnlyDictionary<WarehouseStockKey, decimal> Free,
        bool SplitAllowed,
        IReadOnlyList<string> Unmapped);

    private async Task<PlanInput> PlanAsync(
        IFulfillmentRepository fulfillment, Guid ownerId, RoutingOrderRow order, IReadOnlyList<RoutingLineRow> rows,
        string? modeOverride, bool lockOwner, CancellationToken ct, bool externalOnly = false)
    {
        // Off-platform orders ship with our own carrier, so several parcels are fine.
        var splitAllowed = order.AllowSplitShipment || order.ChannelCode is "MANUAL" or "IMPORT";
        var unmapped = rows.Where(r => r.ProductId is null || r.UomId is null || r.Quantity <= 0)
            .Select(u => u.SellerSku ?? u.ItemName).Distinct().ToList();
        if (unmapped.Count > 0)
        {
            return new(RoutingPlan.Hold("UnmappedSku", Cut("ยังไม่ได้จับคู่สินค้า: " + string.Join(", ", unmapped))),
                Array.Empty<RoutingLine>(), Array.Empty<Guid>(), new Dictionary<WarehouseStockKey, decimal>(), splitAllowed, unmapped);
        }

        if (lockOwner) await fulfillment.AcquireRoutingLockAsync(ownerId, ct);
        // Lot criteria travel only on plain product lines (bundle parts cannot carry them).
        var lines = rows.Select(r => new RoutingLine(
            r.ChannelOrderLineId, r.ProductId!.Value, r.UomId!.Value, r.ProductCode ?? "", r.Quantity,
            r.FromBundleSkuMappingId,
            r.FromBundleSkuMappingId is null ? LotCriteria.ToJson(LotCriteria.Parse(r.LotCriteria)) : null)).ToList();
        var warehouses = await fulfillment.GetCandidateWarehousesAsync(ownerId, order.ShopId, ct, externalOnly);
        var free = (await fulfillment.GetFreeStockAsync(
                ownerId, warehouses, lines.Select(l => l.ProductId).Distinct().ToList(), ct))
            .ToDictionary(f => new WarehouseStockKey(f.WarehouseId, f.ProductId, f.UomId), f => f.Quantity);
        // Lines with Lot criteria: free stock of matching lots only (lot pool keyed by the criteria JSON).
        foreach (var (productId, crit) in lines.Where(l => l.LotCriteria is not null)
                     .Select(l => (l.ProductId, l.LotCriteria!)).Distinct())
        {
            foreach (var f in await fulfillment.GetLotFreeStockAsync(ownerId, warehouses, productId, crit, ct))
                free[new WarehouseStockKey(f.WarehouseId, f.ProductId, f.UomId, crit)] = f.Quantity;
        }
        var plan = OrderRoutingPlanner.Plan(lines, warehouses, free, modeOverride ?? order.IncompleteStockMode, splitAllowed);
        return new(plan, lines, warehouses, free, splitAllowed, Array.Empty<string>());
    }

    public async Task<RoutingPreview> PreviewAsync(Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default)
    {
        var fulfillment = _repos.Fulfillment(tenantId);
        var order = await fulfillment.GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        var rows = await fulfillment.GetRoutingLinesAsync(ownerId, orderId, ct);
        var p = await PlanAsync(fulfillment, ownerId, order, rows, null, lockOwner: false, ct, await ExternalOnlyAsync(tenantId, ct));

        RoutingPlan? split = null;
        if (p.Unmapped.Count == 0 && p.SplitAllowed)
        {
            var s = OrderRoutingPlanner.Plan(p.Lines, p.Warehouses, p.Free, OrderRoutingPlanner.AutoSplit, true);
            if (!s.IsHold) split = s;
        }

        var names = (await _repos.Dispatch(tenantId).GetWarehouseNamesAsync(p.Warehouses, ct)).ToDictionary(w => w.Id);
        var lines = p.Lines
            .GroupBy(l => (l.ProductId, l.UomId, l.LotCriteria))
            .Select(g => new RoutingPreviewLine(g.Key.ProductId, g.Key.UomId, g.First().ProductCode,
                rows.First(r => r.ChannelOrderLineId == g.First().ChannelOrderLineId).ItemName, g.Sum(l => l.Quantity), g.Key.LotCriteria))
            .ToList();
        if (lines.Count == 0)
            lines = rows.Where(r => r.ProductId is not null && r.UomId is not null)
                .GroupBy(r => (r.ProductId!.Value, r.UomId!.Value))
                .Select(g => new RoutingPreviewLine(g.Key.Item1, g.Key.Item2, g.First().ProductCode ?? "",
                    g.First().ItemName, g.Sum(r => r.Quantity)))
                .ToList();
        return new RoutingPreview(
            orderId, order.Version, order.IncompleteStockMode, p.SplitAllowed, lines,
            p.Warehouses.Where(names.ContainsKey).Select(w => names[w]).ToList(),
            p.Free, p.Plan, split, p.Unmapped);
    }

    public async Task<ReleaseResult> ResolveStockHoldAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int expectedVersion, bool split, Guid? userId, CancellationToken ct = default)
    {
        var order = await _repos.Fulfillment(tenantId).GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status != S.OnHold)
            throw new InvalidOperationException("ออเดอร์นี้ไม่ได้พักอยู่");
        if (order.Version != expectedVersion)
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
        var dispatch = _repos.Dispatch(tenantId);
        var (stockHolds, otherHolds) = await dispatch.CountOpenHoldsAsync(ownerId, orderId, ct);
        if (stockHolds == 0)
            throw new InvalidOperationException("ออเดอร์นี้ไม่ได้พักเพราะสต็อก");
        if (otherHolds > 0)
            throw new InvalidOperationException("ออเดอร์นี้ยังมีเรื่องค้างอื่นอยู่ แก้เรื่องนั้นก่อน");

        ReleaseResult result;
        bool autoAllocate;
        using (var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(60) },
            TransactionScopeAsyncFlowOption.Enabled))
        {
            await dispatch.ResolveStockHoldsAsync(ownerId, orderId, split ? "Split" : "Released", userId, ct);
            var note = split ? "เลือกแยกส่ง" : userId is null ? "สต็อกพร้อมแล้ว ส่งใหม่อัตโนมัติ" : "ลองส่งเข้าคลังอีกครั้ง";
            (result, autoAllocate) = await ReleaseCoreAsync(
                tenantId, ownerId, orderId, order.Version, userId, split ? OrderRoutingPlanner.AutoSplit : null, ct,
                fromStatus: S.OnHold, extraNote: note);
            scope.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
        return await AllocateAfterReleaseAsync(tenantId, result, autoAllocate, userId, ct);
    }

    public async Task<int> RetryStockHoldsAsync(Guid tenantId, CancellationToken ct = default)
    {
        var dispatch = _repos.Dispatch(tenantId);
        var released = 0;
        foreach (var (ownerId, orderId) in await dispatch.GetStockHoldQueueAsync(StockHoldIdle, JobBatch, ct))
        {
            try
            {
                var p = await PreviewAsync(tenantId, ownerId, orderId, ct);
                if (!p.CurrentPlan.IsHold)
                {
                    if ((await ResolveStockHoldAsync(tenantId, ownerId, orderId, p.Version, false, null, ct)).Released)
                        released++;
                }
                else if (StockHoldReasons.Is(p.CurrentPlan.HoldReason!))
                    await dispatch.TouchStockHoldsAsync(ownerId, orderId, p.CurrentPlan.HoldReason!, p.CurrentPlan.HoldDetail, ct);
                else
                    await dispatch.TouchStockHoldsAsync(ownerId, orderId, null, null, ct);   // e.g. a mapping went away: keep as is
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS stock-hold retry failed for order {OrderId}", orderId);
                await dispatch.TouchStockHoldsAsync(ownerId, orderId, null, null, ct);
            }
        }
        if (released > 0) _logger.LogInformation("OMS: {Count} held orders released after stock arrived (tenant {TenantId})", released, tenantId);
        return released;
    }

    // A tenant without our WMS (OMS-only plan) ships only through warehouses run
    // by an external WMS connection.
    private async Task<bool> ExternalOnlyAsync(Guid tenantId, CancellationToken ct) =>
        _modules is not null && !(await _modules.GetAsync(tenantId, ct)).Wms;

    public async Task<int> AllocatePendingAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (_allocation is null || await ExternalOnlyAsync(tenantId, ct)) return 0;
        var full = 0;
        var queue = await _repos.Dispatch(tenantId).GetAllocationQueueAsync(JobBatch, ct);
        var fullOnly = await _repos.Dispatch(tenantId).GetFullOnlySalesOrdersAsync(queue, ct);
        foreach (var soId in queue)
        {
            try
            {
                if ((await AllocateOneAsync(tenantId, soId, fullOnly.Contains(soId), Guid.Empty, ct)).IsFullyAllocated) full++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS auto-allocation failed for sales order {SalesOrderId}", soId);
            }
        }
        return full;
    }

    // Best effort: the order is already in the warehouse; a failed allocation
    // is retried by the minutely job.
    private async Task<ReleaseResult> AllocateAfterReleaseAsync(
        Guid tenantId, ReleaseResult result, bool autoAllocate, Guid? userId, CancellationToken ct)
    {
        if (!result.Released || !autoAllocate || _allocation is null) return result;
        var fullOnly = await _repos.Dispatch(tenantId).GetFullOnlySalesOrdersAsync(result.SalesOrderIds, ct);
        foreach (var soId in result.SalesOrderIds)
        {
            try
            {
                await AllocateOneAsync(tenantId, soId, fullOnly.Contains(soId), userId ?? Guid.Empty, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS allocation right after release failed for sales order {SalesOrderId}", soId);
            }
        }
        return result;
    }

    // Order configuration (shop > Storer AllocateMode): FullOnly orders are allocated only when the
    // whole order fits; otherwise they wait for the next try.
    private Task<WMS.BLL.Services.Outbound.AllocationResult> AllocateOneAsync(Guid tenantId, Guid soId, bool fullOnly, Guid userId, CancellationToken ct) =>
        fullOnly
            ? _allocation!.AllocateAsync(tenantId, soId, null, userId, true, ct)
            : _allocation!.AllocateAsync(tenantId, soId, null, userId, ct);
}
