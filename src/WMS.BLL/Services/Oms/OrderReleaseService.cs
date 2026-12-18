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
public sealed partial class OrderReleaseService : IOrderReleaseService
{
    public const int MaxBulk = 200;
    private static readonly TimeZoneInfo Bangkok = FindBangkok();

    private readonly IOmsRepositoryFactory _repos;
    private readonly ISalesOrderService _salesOrders;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<OrderReleaseService> _logger;
    private readonly Verification.IOrderVerifier? _verifier;
    private readonly IAllocationService? _allocation;
    private readonly WMS.Common.Multitenancy.ITenantModuleReader? _modules;

    // Shown when a tenant without our WMS sends an order but has not connected its own warehouse system yet.
    public const string NoWmsMessage = "แพ็กเกจนี้ไม่มีคลัง WMS ของเรา ต้องเชื่อมคลังของคุณเองผ่าน API ก่อน (เมนู คลังภายนอก)";

    public OrderReleaseService(
        IOmsRepositoryFactory repos,
        ISalesOrderService salesOrders,
        IChannelOrderService orders,
        ILogger<OrderReleaseService> logger,
        Verification.IOrderVerifier? verifier = null,
        IAllocationService? allocation = null,
        WMS.Common.Multitenancy.ITenantModuleReader? modules = null)
    {
        _allocation = allocation;
        _modules = modules;
        _repos = repos;
        _salesOrders = salesOrders;
        _orders = orders;
        _logger = logger;
        _verifier = verifier;
    }

    public async Task<ReleaseResult> ReleaseAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int? expectedVersion, Guid? userId, CancellationToken ct = default)
    {
        var (result, autoAllocate) = await ReleaseCoreAsync(tenantId, ownerId, orderId, expectedVersion, userId, null, ct);
        _orders.InvalidateCounts(tenantId, ownerId);
        return await AllocateAfterReleaseAsync(tenantId, result, autoAllocate, userId, ct);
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
                var (r, autoAllocate) = await ReleaseCoreAsync(tenantId, ownerId, id, null, userId, null, ct);
                results.Add(await AllocateAfterReleaseAsync(tenantId, r, autoAllocate, userId, ct));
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

    // modeOverride: AutoSplit when a person chose to split a held order.
    // Returns whether the Owner wants allocation started right away; the caller
    // does it after the release has committed (allocation failing must not undo it).
    private async Task<(ReleaseResult Result, bool AutoAllocate)> ReleaseCoreAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int? expectedVersion, Guid? userId, string? modeOverride, CancellationToken ct,
        string fromStatus = S.Received, string? extraNote = null)
    {
        // Without our WMS (OMS-only plan) every part goes to the customer's own
        // warehouse system through its API connection; with it, a warehouse linked
        // to such a connection still goes there and the rest become WMS sales orders.
        var externalOnly = await ExternalOnlyAsync(tenantId, ct);

        // fromStatus OnHold: a stock hold being resolved. The holds were closed by
        // the caller in the same scope; the order goes OnHold → Routed directly so
        // no repository connection is left open between steps (one connection per
        // scope keeps the transaction local, no MSDTC).
        // Order checks (address, value, ...) run first when the minutely job has not reached this order yet.
        if (_verifier is not null
            && await _verifier.CheckIfNeededAsync(tenantId, ownerId, orderId, userId, ct) is { Detail: { } flagged })
            return (ReleaseResult.Held(orderId, "AiFlagged", flagged), false);

        var fulfillment = _repos.Fulfillment(tenantId);
        var order = await fulfillment.GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status != fromStatus)
            throw new InvalidOperationException($"ส่งเข้าคลังได้เฉพาะออเดอร์ใหม่ (ออเดอร์นี้สถานะ {order.Status})");
        if (order.OpenHolds > 0)
            throw new InvalidOperationException("ออเดอร์นี้ยังมีเรื่องค้างอยู่ ปล่อยการพักก่อน");
        if (expectedVersion is int v && v != order.Version)
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);

        var rows = await fulfillment.GetRoutingLinesAsync(ownerId, orderId, ct);
        var version = order.Version;
        if (externalOnly && (await fulfillment.GetCandidateWarehousesAsync(ownerId, order.ShopId, ct, externalOnly: true)).Count == 0)
            throw new InvalidOperationException(NoWmsMessage);

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(60) },
            TransactionScopeAsyncFlowOption.Enabled);

        var plan = (await PlanAsync(fulfillment, ownerId, order, rows, modeOverride, lockOwner: true, ct, externalOnly)).Plan;

        var orders = _repos.Orders(tenantId);
        if (plan.IsHold)
        {
            if (fromStatus != S.Received)
                throw new InvalidOperationException(plan.HoldDetail ?? "สต็อกยังไม่พอส่ง");
            await orders.AddHoldAsync(ownerId, orderId, plan.HoldReason!, plan.HoldDetail, userId, ct);
            if (!await orders.ChangeStatusAsync(ownerId, orderId, S.Received, S.OnHold, version, "System", plan.HoldDetail, userId, ct))
                throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
            scope.Complete();
            return (ReleaseResult.Held(orderId, plan.HoldReason!, plan.HoldDetail), false);
        }

        Guid? customerId = null;   // the placeholder B2C customer is only needed for WMS sales orders
        var reference = order.ExternalOrderNumber ?? order.ExternalOrderId;
        var soNumbers = new List<string>();
        var soIds = new List<Guid>();
        var handedOver = new List<string>();
        var codLeft = order.CodAmount;
        var externalWms = _repos.ExternalWms(tenantId);
        var external = await externalWms.GetExternalWarehousesAsync(plan.Parts.Select(p => p.WarehouseId).Distinct().ToList(), ct);

        var lotCriteria = rows.Where(r => r.LotCriteria is not null)
            .GroupBy(r => r.ChannelOrderLineId).ToDictionary(g => g.Key, g => g.First().LotCriteria);
        foreach (var part in plan.Parts)
        {
            var foLines = part.Lines.Select((l, i) => new NewFulfillmentLine(
                i + 1, l.ChannelOrderLineId, l.ProductId, l.UomId, l.Quantity, l.FromBundleSkuMappingId)).ToList();
            // COD is collected once: on the first parcel.
            var (foId, foNumber) = await fulfillment.CreateAsync(
                ownerId, orderId, part.WarehouseId, order.DeliveryMethod, codLeft, plan.Strategy!, foLines, userId, ct);
            codLeft = 0;

            if (external.TryGetValue(part.WarehouseId, out var connectionId))
            {
                // The customer's own warehouse system takes it from here (pulls it or gets a webhook).
                await externalWms.AssignAsync(ownerId, foId, connectionId, ct);
                handedOver.Add(foNumber);
                continue;
            }
            if (externalOnly)
                throw new InvalidOperationException(NoWmsMessage);

            customerId ??= await _repos.Shops(tenantId).EnsureDefaultCustomerAsync(ownerId, order.ShopId, userId, ct);
            var so = await _salesOrders.CreateAsync(tenantId, new CreateSalesOrderRequest(
                CustomerId: customerId.Value,
                WarehouseId: part.WarehouseId,
                OrderDate: LocalDate(order.OrderedAt),
                RequestedShipDate: order.ShipByDeadline is DateTime sb ? LocalDate(sb) : null,
                Notes: Cut($"OMS {reference} / {foNumber}", 500),
                Lines: foLines.Select(l => new CreateSalesOrderLineRequest(
                    l.LineNumber, l.ProductId, ownerId, l.UomId, l.Quantity, null, null,
                    l.FromBundleSkuMappingId is null ? lotCriteria.GetValueOrDefault(l.ChannelOrderLineId) : null)).ToList()),
                userId, ct);
            await _salesOrders.SubmitAsync(tenantId, so.Header.Id, userId, ct);
            if (!await fulfillment.LinkSalesOrderAsync(ownerId, foId, so.Header.Id, order.ShipByDeadline, userId, ct))
                throw new InvalidOperationException($"ผูกใบสั่งขาย {so.Header.SoNumber} กับ {foNumber} ไม่ได้");
            soNumbers.Add(so.Header.SoNumber);
            soIds.Add(so.Header.Id);
        }

        var parts = new List<string>();
        if (soNumbers.Count > 0) parts.Add($"ส่งเข้าคลัง: {string.Join(", ", soNumbers)}");
        if (handedOver.Count > 0) parts.Add($"ส่งต่อคลังภายนอก: {string.Join(", ", handedOver)}");
        var note = string.Join(" · ", parts);
        if (extraNote is not null) note = $"{extraNote} · {note}";
        if (!await orders.ChangeStatusAsync(ownerId, orderId, fromStatus, S.Routed, version, userId is null ? "System" : "User", note, userId, ct)
            || !await orders.ChangeStatusAsync(ownerId, orderId, S.Routed, S.InFulfillment, version + 1, "System", null, userId, ct))
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);

        scope.Complete();
        _logger.LogInformation("OMS order {OrderId} released: WMS {SalesOrders}, external {Parts} ({Strategy})",
            orderId, string.Join(",", soNumbers), string.Join(",", handedOver), plan.Strategy);
        return (ReleaseResult.Ok(orderId, soNumbers.Concat(handedOver).ToList()) with { SalesOrderIds = soIds }, order.AutoAllocate);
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
