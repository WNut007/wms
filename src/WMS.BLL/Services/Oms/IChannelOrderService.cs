using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms;

public interface IChannelOrderService
{
    Task<ChannelOrderPage> GetPageAsync(Guid tenantId, ChannelOrderQuery query, CancellationToken ct = default);

    // Per-tab counts for the status tabs ("all" included). Cached a few seconds.
    Task<IReadOnlyDictionary<string, int>> GetTabCountsAsync(Guid tenantId, Guid ownerId, CancellationToken ct = default);

    Task<ChannelOrderDetail?> GetDetailAsync(Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default);

    Task<CreateOrderResult> CreateManualAsync(Guid tenantId, OffPlatformOrderRequest request, Guid? userId, CancellationToken ct = default);

    Task HoldAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, string? detail, Guid? userId, CancellationToken ct = default);
    Task ReleaseAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, Guid? userId, CancellationToken ct = default);

    // Received / OnHold → Cancelled; later states → CancelRequested.
    // Returns the status the order ended in.
    Task<string> CancelAsync(Guid tenantId, Guid ownerId, Guid orderId, int version, string reason, Guid? userId, CancellationToken ct = default);

    void InvalidateCounts(Guid tenantId, Guid ownerId);
}
