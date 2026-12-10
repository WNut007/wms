using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms;

// Sends channel orders into WMS: picks the warehouse(s), creates the
// fulfilment order(s) and one Open sales order per fulfilment order through
// ISalesOrderService, or holds the order with a coded reason.
public interface IOrderReleaseService
{
    // expectedVersion: the version the user saw (panel); null = current (bulk).
    Task<ReleaseResult> ReleaseAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int? expectedVersion, Guid? userId, CancellationToken ct = default);

    // Each order in its own transaction; one failure does not stop the rest.
    Task<BulkReleaseResult> ReleaseManyAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<Guid> orderIds, Guid? userId, CancellationToken ct = default);

    Task<IReadOnlyList<FulfillmentOrderView>> GetFulfillmentAsync(
        Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default);

    Task<int> SyncFromWmsAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed record ReleaseResult(
    Guid OrderId,
    bool Released,
    IReadOnlyList<string> SalesOrderNumbers,
    string? HoldReason,
    string? Message)
{
    public static ReleaseResult Ok(Guid id, IReadOnlyList<string> soNumbers) => new(id, true, soNumbers, null, null);
    public static ReleaseResult Held(Guid id, string reason, string? detail) => new(id, false, Array.Empty<string>(), reason, detail);
    public static ReleaseResult Failed(Guid id, string message) => new(id, false, Array.Empty<string>(), null, message);
}

public sealed record BulkReleaseResult(int Released, int Held, int Failed, IReadOnlyList<ReleaseResult> Results);
