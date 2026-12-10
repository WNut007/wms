using System.Transactions;
using Microsoft.Extensions.Caching.Memory;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms;

public sealed class ChannelOrderService : IChannelOrderService
{
    public const string ConcurrencyMessage = "ออเดอร์นี้ถูกแก้ไขระหว่างนั้น รีเฟรชแล้วลองใหม่";
    private static readonly TimeSpan CountsTtl = TimeSpan.FromSeconds(15);

    private readonly IOmsRepositoryFactory _repos;
    private readonly IMemoryCache _cache;

    public ChannelOrderService(IOmsRepositoryFactory repos, IMemoryCache cache)
    {
        _repos = repos;
        _cache = cache;
    }

    public Task<ChannelOrderPage> GetPageAsync(Guid tenantId, ChannelOrderQuery query, CancellationToken ct = default) =>
        _repos.Orders(tenantId).GetPageAsync(query with { PageSize = Math.Clamp(query.PageSize, 10, 100) }, ct);

    public async Task<IReadOnlyDictionary<string, int>> GetTabCountsAsync(Guid tenantId, Guid ownerId, CancellationToken ct = default)
    {
        var key = CountsKey(tenantId, ownerId);
        if (_cache.TryGetValue(key, out IReadOnlyDictionary<string, int>? cached) && cached is not null)
            return cached;

        var byStatus = (await _repos.Orders(tenantId).GetStatusCountsAsync(ownerId, ct))
            .ToDictionary(c => c.Status, c => c.Count);
        var tabs = new Dictionary<string, int> { ["all"] = byStatus.Values.Sum() };
        foreach (var (tab, statuses) in ChannelOrderStateMachine.Tabs)
            tabs[tab] = statuses.Sum(s => byStatus.GetValueOrDefault(s));

        _cache.Set(key, (IReadOnlyDictionary<string, int>)tabs, CountsTtl);
        return tabs;
    }

    public void InvalidateCounts(Guid tenantId, Guid ownerId) => _cache.Remove(CountsKey(tenantId, ownerId));

    public Task<ChannelOrderDetail?> GetDetailAsync(Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        _repos.Orders(tenantId).GetDetailAsync(ownerId, orderId, ct);

    public async Task<CreateOrderResult> CreateManualAsync(
        Guid tenantId, OffPlatformOrderRequest request, Guid? userId, CancellationToken ct = default)
    {
        var resolver = new OffPlatformOrderResolver(_repos.Catalog(tenantId), _repos.Geo(tenantId), _repos.SkuMappings(tenantId));
        var res = await resolver.ResolveAsync(request, strictAddress: true, ct);
        if (res.HasErrors) return CreateOrderResult.Fail(res.Problems);

        if (await _repos.Lookups(tenantId).GetOwnerAsync(request.OwnerId, ct) is null)
            return CreateOrderResult.Fail(new[] { new OrderProblem("OwnerId", "ไม่พบเจ้าของสินค้า") });

        var shop = await _repos.Shops(tenantId).EnsureOffPlatformShopAsync(request.OwnerId, "MANUAL", userId, ct);
        var o = res.Order;
        o.ShopId = shop.Id;
        o.ChannelId = shop.ChannelId;
        o.IntakeSource = "Manual";
        o.ExternalOrderId = "";
        o.ExternalOrderNumber = string.IsNullOrWhiteSpace(request.ReferenceNo) ? null : request.ReferenceNo.Trim();

        var number = await _repos.Orders(tenantId).CreateAsync(o, res.Lines, res.Holds, "MN", userId, ct);
        InvalidateCounts(tenantId, request.OwnerId);
        return new CreateOrderResult(true, o.Id, number, res.Problems);
    }

    public async Task HoldAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, string? detail, Guid? userId, CancellationToken ct = default)
    {
        var orders = _repos.Orders(tenantId);
        var status = await CurrentStatusAsync(orders, ownerId, orderId, ct);
        ChannelOrderStateMachine.EnsureMove(status, S.OnHold);

        using (var scope = NewScope())
        {
            await orders.AddHoldAsync(ownerId, orderId, "ManualHold", Trim(detail, 500), userId, ct);
            if (!await orders.ChangeStatusAsync(ownerId, orderId, status, S.OnHold, version, "User", Trim(detail, 500), userId, ct))
                throw new InvalidOperationException(ConcurrencyMessage);
            scope.Complete();
        }
        InvalidateCounts(tenantId, ownerId);
    }

    public async Task ReleaseAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, Guid? userId, CancellationToken ct = default)
    {
        var orders = _repos.Orders(tenantId);
        var status = await CurrentStatusAsync(orders, ownerId, orderId, ct);
        ChannelOrderStateMachine.EnsureMove(status, S.Received);
        if (status != S.OnHold) throw new InvalidOperationException("ออเดอร์นี้ไม่ได้ถูกพักไว้");

        using (var scope = NewScope())
        {
            await orders.CloseOpenHoldsAsync(ownerId, orderId, "Resolved", "Released", userId, ct);
            if (!await orders.ChangeStatusAsync(ownerId, orderId, status, S.Received, version, "User", "Released", userId, ct))
                throw new InvalidOperationException(ConcurrencyMessage);
            scope.Complete();
        }
        InvalidateCounts(tenantId, ownerId);
    }

    public async Task<string> CancelAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, string reason, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3)
            throw new ArgumentException("ระบุเหตุผลอย่างน้อย 3 ตัวอักษร", nameof(reason));

        var orders = _repos.Orders(tenantId);
        var status = await CurrentStatusAsync(orders, ownerId, orderId, ct);
        var target = ChannelOrderStateMachine.CanCancelDirectly(status) ? S.Cancelled : S.CancelRequested;
        ChannelOrderStateMachine.EnsureMove(status, target);

        using (var scope = NewScope())
        {
            if (!await orders.ChangeStatusAsync(ownerId, orderId, status, target, version, "User", Trim(reason, 500), userId, ct))
                throw new InvalidOperationException(ConcurrencyMessage);
            await orders.SetCancelInfoAsync(ownerId, orderId, Trim(reason, 500)!, "seller", ct);
            if (target == S.Cancelled)
                await orders.CloseOpenHoldsAsync(ownerId, orderId, "Dismissed", "Cancelled", userId, ct);
            scope.Complete();
        }
        InvalidateCounts(tenantId, ownerId);
        return target;
    }

    private static async Task<string> CurrentStatusAsync(IChannelOrderRepository orders, Guid ownerId, Guid orderId, CancellationToken ct)
    {
        var detail = await orders.GetDetailAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        return detail.Header.Status;
    }

    // One repository (one connection) per scope, so the transaction stays local.
    private static TransactionScope NewScope() => new(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
        TransactionScopeAsyncFlowOption.Enabled);

    private static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();

    private static string CountsKey(Guid tenantId, Guid ownerId) => $"oms:counts:{tenantId:N}:{ownerId:N}";
}
