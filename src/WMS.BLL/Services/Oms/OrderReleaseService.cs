using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms;

// Received → (OnHold | Routed → InFulfillment). The whole release for one order
// runs in one TransactionScope: the routing lock, the fulfilment orders, the WMS
// sales orders and the status changes commit together or not at all. Every
// repository closes its connection after each call, so the scope stays a local
// SQL transaction (same connection string, never two connections open at once).
public sealed class OrderReleaseService : IOrderReleaseService
{
    public const int MaxBulk = 200;
    private static readonly TimeZoneInfo Bangkok = FindBangkok();

    private readonly IOmsRepositoryFactory _repos;
    private readonly ISalesOrderService _salesOrders;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<OrderReleaseService> _logger;
    private readonly Verification.IOrderVerifier? _verifier;

    public OrderReleaseService(
        IOmsRepositoryFactory repos,
        ISalesOrderService salesOrders,
        IChannelOrderService orders,
        ILogger<OrderReleaseService> logger,
        Verification.IOrderVerifier? verifier = null)
    {
        _repos = repos;
        _salesOrders = salesOrders;
        _orders = orders;
        _logger = logger;
        _verifier = verifier;
    }

    public async Task<ReleaseResult> ReleaseAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int? expectedVersion, Guid? userId, CancellationToken ct = default)
    {
        var result = await ReleaseCoreAsync(tenantId, ownerId, orderId, expectedVersion, userId, ct);
        _orders.InvalidateCounts(tenantId, ownerId);
        return result;
    }

    public async Task<BulkReleaseResult> ReleaseManyAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<Guid> orderIds, Guid? userId, CancellationToken ct = default)
    {
        if (orderIds.Count > MaxBulk)
            throw new ArgumentException($"ส่งได้ครั้งละไม่เกิน {MaxBulk} ออเดอร์", nameof(orderIds));

        var results = new List<ReleaseResult>();
        foreach (var id in orderIds.Distinct())
        {
            try
            {
                results.Add(await ReleaseCoreAsync(tenantId, ownerId, id, null, userId, ct));
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                results.Add(ReleaseResult.Failed(id, ex.Message));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "OMS release of order {OrderId} failed", id);
                results.Add(ReleaseResult.Failed(id, "ส่งเข้าคลังไม่สำเร็จ ลองใหม่อีกครั้ง"));
            }
        }
        _orders.InvalidateCounts(tenantId, ownerId);
        return new BulkReleaseResult(
            results.Count(r => r.Released),
            results.Count(r => r.HoldReason is not null),
            results.Count(r => r.Message is not null && r.HoldReason is null),
            results);
    }

    public Task<IReadOnlyList<FulfillmentOrderView>> GetFulfillmentAsync(
        Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        _repos.Fulfillment(tenantId).GetByChannelOrderAsync(ownerId, orderId, ct);

    public Task<int> SyncFromWmsAsync(Guid tenantId, CancellationToken ct = default) =>
        _repos.Fulfillment(tenantId).SyncFromWmsAsync(ct);

    private async Task<ReleaseResult> ReleaseCoreAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int? expectedVersion, Guid? userId, CancellationToken ct)
    {
        // Order checks (address, value, ...) run first when the minutely job has not reached this order yet.
        if (_verifier is not null
            && await _verifier.CheckIfNeededAsync(tenantId, ownerId, orderId, userId, ct) is { Detail: { } flagged })
            return ReleaseResult.Held(orderId, "AiFlagged", flagged);

        var fulfillment = _repos.Fulfillment(tenantId);
        var order = await fulfillment.GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status != S.Received)
            throw new InvalidOperationException($"ส่งเข้าคลังได้เฉพาะออเดอร์ใหม่ (ออเดอร์นี้สถานะ {order.Status})");
        if (order.OpenHolds > 0)
            throw new InvalidOperationException("ออเดอร์นี้ยังมีเรื่องค้างอยู่ ปล่อยการพักก่อน");
        if (expectedVersion is int v && v != order.Version)
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);

        var rows = await fulfillment.GetRoutingLinesAsync(ownerId, orderId, ct);
        var version = order.Version;

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(60) },
            TransactionScopeAsyncFlowOption.Enabled);

        var unmapped = rows.Where(r => r.ProductId is null || r.UomId is null || r.Quantity <= 0).ToList();
        RoutingPlan plan;
        if (unmapped.Count > 0)
        {
            plan = RoutingPlan.Hold("UnmappedSku", Cut("ยังไม่ได้จับคู่สินค้า: " +
                string.Join(", ", unmapped.Select(u => u.SellerSku ?? u.ItemName).Distinct())));
        }
        else
        {
            await fulfillment.AcquireRoutingLockAsync(ownerId, ct);
            var lines = rows.Select(r => new RoutingLine(
                r.ChannelOrderLineId, r.ProductId!.Value, r.UomId!.Value, r.ProductCode ?? "", r.Quantity,
                r.FromBundleSkuMappingId)).ToList();
            var warehouses = await fulfillment.GetCandidateWarehousesAsync(ownerId, order.ShopId, ct);
            var free = (await fulfillment.GetFreeStockAsync(
                    ownerId, warehouses, lines.Select(l => l.ProductId).Distinct().ToList(), ct))
                .ToDictionary(f => new WarehouseStockKey(f.WarehouseId, f.ProductId, f.UomId), f => f.Quantity);
            // Off-platform orders ship with our own carrier, so several parcels are fine.
            var splitAllowed = order.AllowSplitShipment || order.ChannelCode is "MANUAL" or "IMPORT";
            plan = OrderRoutingPlanner.Plan(lines, warehouses, free, order.IncompleteStockMode, splitAllowed);
        }

        var orders = _repos.Orders(tenantId);
        if (plan.IsHold)
        {
            await orders.AddHoldAsync(ownerId, orderId, plan.HoldReason!, plan.HoldDetail, userId, ct);
            if (!await orders.ChangeStatusAsync(ownerId, orderId, S.Received, S.OnHold, version, "System", plan.HoldDetail, userId, ct))
                throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
            scope.Complete();
            return ReleaseResult.Held(orderId, plan.HoldReason!, plan.HoldDetail);
        }

        var customerId = await _repos.Shops(tenantId).EnsureDefaultCustomerAsync(ownerId, order.ShopId, userId, ct);
        var reference = order.ExternalOrderNumber ?? order.ExternalOrderId;
        var soNumbers = new List<string>();
        var codLeft = order.CodAmount;

        foreach (var part in plan.Parts)
        {
            var foLines = part.Lines.Select((l, i) => new NewFulfillmentLine(
                i + 1, l.ChannelOrderLineId, l.ProductId, l.UomId, l.Quantity, l.FromBundleSkuMappingId)).ToList();
            // COD is collected once: on the first parcel.
            var (foId, foNumber) = await fulfillment.CreateAsync(
                ownerId, orderId, part.WarehouseId, order.DeliveryMethod, codLeft, plan.Strategy!, foLines, userId, ct);
            codLeft = 0;

            var so = await _salesOrders.CreateAsync(tenantId, new CreateSalesOrderRequest(
                CustomerId: customerId,
                WarehouseId: part.WarehouseId,
                OrderDate: LocalDate(order.OrderedAt),
                RequestedShipDate: order.ShipByDeadline is DateTime sb ? LocalDate(sb) : null,
                Notes: Cut($"OMS {reference} / {foNumber}", 500),
                Lines: foLines.Select(l => new CreateSalesOrderLineRequest(
                    l.LineNumber, l.ProductId, ownerId, l.UomId, l.Quantity, null, null)).ToList()),
                userId, ct);
            await _salesOrders.SubmitAsync(tenantId, so.Header.Id, userId, ct);
            if (!await fulfillment.LinkSalesOrderAsync(ownerId, foId, so.Header.Id, order.ShipByDeadline, userId, ct))
                throw new InvalidOperationException($"ผูกใบสั่งขาย {so.Header.SoNumber} กับ {foNumber} ไม่ได้");
            soNumbers.Add(so.Header.SoNumber);
        }

        var note = $"ส่งเข้าคลัง: {string.Join(", ", soNumbers)}";
        if (!await orders.ChangeStatusAsync(ownerId, orderId, S.Received, S.Routed, version, "User", note, userId, ct)
            || !await orders.ChangeStatusAsync(ownerId, orderId, S.Routed, S.InFulfillment, version + 1, "System", null, userId, ct))
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);

        scope.Complete();
        _logger.LogInformation("OMS order {OrderId} released to WMS as {SalesOrders} ({Strategy})",
            orderId, string.Join(",", soNumbers), plan.Strategy);
        return ReleaseResult.Ok(orderId, soNumbers);
    }

    private static DateOnly LocalDate(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Bangkok));

    private static TimeZoneInfo FindBangkok()
    {
        foreach (var id in new[] { "Asia/Bangkok", "SE Asia Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "ICT", "ICT");
    }

    private static string Cut(string s, int max = 500) => s.Length > max ? s[..max] : s;
}
