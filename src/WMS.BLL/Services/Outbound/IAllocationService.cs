namespace WMS.BLL.Services.Outbound;

// Phase 14B (ADR-005) — outbound allocation orchestration. Wraps the
// strategy resolver + writes (OrderAllocations + Stock.Quantity-
// Allocated + line.AllocatedQuantity) inside one TransactionScope.
//
// State machine handled here:
//   Open       → Allocating | Allocated   (allocate, partial vs full)
//   Allocating → Allocating | Allocated   (re-allocate as stock arrives)
//   Allocated  → Allocated                (idempotent re-run)
//   Cancelled / Draft → throws            (wrong state)
//
// Reversal flow (cancel-after-allocate, future short-pick fail) lives
// in ReleaseAllForSalesOrderAsync. The orchestrating SalesOrderService
// .CancelAsync calls into here inside its TransactionScope.
public interface IAllocationService
{
    Task<AllocationResult> AllocateAsync(
        Guid tenantId,
        Guid salesOrderId,
        string? strategyName,
        Guid currentUserId,
        CancellationToken ct = default);

    // Same, with the order configuration "full orders only": when the SO cannot be allocated in
    // full right now, nothing is written (the transaction is rolled back) and the result has
    // SkippedNotFull = true. Default body (fakes / mocks) ignores the flag.
    Task<AllocationResult> AllocateAsync(
        Guid tenantId,
        Guid salesOrderId,
        string? strategyName,
        Guid currentUserId,
        bool fullOnly,
        CancellationToken ct = default) =>
        AllocateAsync(tenantId, salesOrderId, strategyName, currentUserId, ct);

    // Releases every Active OrderAllocation on the SO's lines:
    //   1. UPDATE OrderAllocations SET Status='Released' (audit stamped)
    //   2. UPDATE Stock SET QuantityAllocated -= each freed qty
    //   3. UPDATE SalesOrderLines SET AllocatedQuantity -= each freed qty
    // Returns the count of allocations released (0 = SO had nothing
    // allocated, no-op). The caller owns the TransactionScope —
    // typically SalesOrderService.CancelAsync, where the scope also
    // wraps the matching SO header status flip.
    // Same as AllocateAsync, run with a named Allocation Strategy (outbound.Strategies). strategyId null =
    // resolve per order / line from the strategy assignments (most specific wins), then InventoryPolicies.
    // Strategy "if stock is short" = full | partial overrides fullOnly; "config" keeps the caller's value.
    Task<AllocationResult> AllocateWithStrategyAsync(
        Guid tenantId,
        Guid salesOrderId,
        Guid? strategyId,
        Guid currentUserId,
        bool fullOnly,
        CancellationToken ct = default);

    Task<int> ReleaseAllForSalesOrderAsync(
        Guid tenantId,
        Guid salesOrderId,
        string reason,
        Guid currentUserId,
        CancellationToken ct = default);
}

// Per-line shortfall summary returned by AllocateAsync. Allows the
// controller / UI to surface "lines short on stock" feedback without
// re-querying. IsFullyAllocated == ShortfallByLineId.Values.All(==0).
public sealed record AllocationResult(
    bool IsFullyAllocated,
    int LineCount,
    int FullyAllocatedLineCount,
    IReadOnlyDictionary<Guid, decimal> ShortfallByLineId,
    bool SkippedNotFull = false);
