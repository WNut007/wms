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

    // What routing would do now for this order: free stock per candidate
    // warehouse and line, and the split it would make. Read-only.
    Task<RoutingPreview> PreviewAsync(Guid tenantId, Guid ownerId, Guid orderId, CancellationToken ct = default);

    // An order held for stock (InsufficientStock / AwaitingSplitDecision / SplitNotAllowed):
    // close those holds and route again. split = true ships it in several parcels now
    // (only where the shop accepts split shipments). Other open holds block this.
    Task<ReleaseResult> ResolveStockHoldAsync(
        Guid tenantId, Guid ownerId, Guid orderId, int expectedVersion, bool split, Guid? userId, CancellationToken ct = default);

    // Job: held-for-stock orders untouched for 10 minutes are routed again when one
    // warehouse (or, in AutoSplit mode, several) can now ship them; otherwise the
    // hold reason is refreshed. Returns orders released.
    Task<int> RetryStockHoldsAsync(Guid tenantId, CancellationToken ct = default);

    // Job: start / retry WMS allocation for OMS sales orders still short of stock.
    Task<int> AllocatePendingAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed record RoutingPreview(
    Guid OrderId,
    int Version,
    string Mode,
    bool SplitAllowed,
    IReadOnlyList<RoutingPreviewLine> Lines,
    IReadOnlyList<WarehouseNameRow> Warehouses,
    IReadOnlyDictionary<WarehouseStockKey, decimal> Free,
    RoutingPlan CurrentPlan,
    RoutingPlan? SplitPlan,
    IReadOnlyList<string> UnmappedItems);

// Lot = normalized Lot criteria JSON when the line asks for matching lots (free stock then = that lot pool).
public sealed record RoutingPreviewLine(Guid ProductId, Guid UomId, string ProductCode, string ItemName, decimal Quantity, string? Lot = null);

public sealed record ReleaseResult(
    Guid OrderId,
    bool Released,
    IReadOnlyList<string> SalesOrderNumbers,
    string? HoldReason,
    string? Message)
{
    public IReadOnlyList<Guid> SalesOrderIds { get; init; } = Array.Empty<Guid>();

    public static ReleaseResult Ok(Guid id, IReadOnlyList<string> soNumbers) => new(id, true, soNumbers, null, null);
    public static ReleaseResult Held(Guid id, string reason, string? detail) => new(id, false, Array.Empty<string>(), reason, detail);
    public static ReleaseResult Failed(Guid id, string message) => new(id, false, Array.Empty<string>(), null, message);
}

public sealed record BulkReleaseResult(int Released, int Held, int Failed, IReadOnlyList<ReleaseResult> Results);
