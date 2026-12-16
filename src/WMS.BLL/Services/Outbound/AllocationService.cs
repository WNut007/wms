using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.BLL.Strategies.Allocation;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Outbound;
using WMS.Domain.Entities.Outbound;

namespace WMS.BLL.Services.Outbound;

// Phase 14B — orchestrates allocation across an SO's lines.
// TransactionScope-wrapped per Phase 11A/12/13 precedent — MSDTC
// trade-off accepted (multi-connection, multi-repo). Insufficient
// stock during allocation throws via CK_Stock_Allocated_NotOverOnHand
// (rare — repo's GetAllocationCandidates already filters); TX rolls
// back cleanly.
public sealed class AllocationService : IAllocationService
{
    private readonly ISalesOrderRepositoryFactory _soRepoFactory;
    private readonly IOrderAllocationRepositoryFactory _allocRepoFactory;
    private readonly IStockRepositoryFactory _stockRepoFactory;
    private readonly IAllocationStrategyResolver _strategyResolver;
    private readonly ILogger<AllocationService> _logger;
    private readonly IInventoryPolicyRepositoryFactory? _policyFactory;

    public AllocationService(
        ISalesOrderRepositoryFactory soRepoFactory,
        IOrderAllocationRepositoryFactory allocRepoFactory,
        IStockRepositoryFactory stockRepoFactory,
        IAllocationStrategyResolver strategyResolver,
        ILogger<AllocationService> logger,
        IInventoryPolicyRepositoryFactory? policyFactory = null)
    {
        _policyFactory = policyFactory;
        _soRepoFactory = soRepoFactory;
        _allocRepoFactory = allocRepoFactory;
        _stockRepoFactory = stockRepoFactory;
        _strategyResolver = strategyResolver;
        _logger = logger;
    }

    public Task<AllocationResult> AllocateAsync(
        Guid tenantId,
        Guid salesOrderId,
        string? strategyName,
        Guid currentUserId,
        CancellationToken ct = default) =>
        AllocateAsync(tenantId, salesOrderId, strategyName, currentUserId, false, ct);

    public async Task<AllocationResult> AllocateAsync(
        Guid tenantId,
        Guid salesOrderId,
        string? strategyName,
        Guid currentUserId,
        bool fullOnly,
        CancellationToken ct = default)
    {
        var soRepo = _soRepoFactory.For(tenantId);
        var detail = await soRepo.GetByIdAsync(salesOrderId, ct)
            ?? throw new InvalidOperationException(
                $"SalesOrder {salesOrderId} not found.");

        var status = detail.Header.Status;
        if (status == "Allocated")
        {
            // Idempotent — caller may re-trigger; nothing to do.
            return BuildResult(detail.Lines, Array.Empty<(Guid, decimal)>());
        }
        if (status is not "Open" and not "Allocating")
            throw new InvalidOperationException(
                $"Cannot allocate SO in '{status}' state — only Open or Allocating allowed.");

        var explicitStrategy = string.IsNullOrWhiteSpace(strategyName)
            ? null
            : _strategyResolver.Resolve(strategyName);
        var stockRepo = _stockRepoFactory.For(tenantId);
        var allocRepo = _allocRepoFactory.For(tenantId);
        var policyRepo = _policyFactory?.For(tenantId);

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        // Phase 1 allocation locking. (1) one lock per SO so a double click / the OMS job
        // and a person can't allocate the same order twice at once; (2) one lock per
        // stock pool (warehouse + product + owner) so two orders competing for the same
        // SKU run one after the other and the second sees what the first took, instead
        // of both reading the same "available" and one failing on the CHECK. Pool locks
        // are taken in sorted order so allocators never deadlock. Released on commit.
        var poolLocks = detail.Lines
            .Where(l => l.OrderedQuantity - l.AllocatedQuantity > 0m)
            .Select(l => PoolLock(detail.Header.WarehouseId, l.ProductId, l.OwnerId))
            .Distinct()
            .OrderBy(r => r, StringComparer.Ordinal);
        await stockRepo.AcquireAppLocksAsync(
            new[] { SoLock(salesOrderId) }.Concat(poolLocks).ToList(), ct: ct);

        // Re-read under the lock: another allocator may have finished while we waited.
        detail = await soRepo.GetByIdAsync(salesOrderId, ct) ?? detail;
        status = detail.Header.Status;
        if (status == "Allocated")
            return BuildResult(detail.Lines, Array.Empty<(Guid, decimal)>());
        if (status is not "Open" and not "Allocating")
            throw new InvalidOperationException(
                $"Cannot allocate SO in '{status}' state — only Open or Allocating allowed.");

        // Per-line allocation accumulator. Recorded in this loop so the
        // result can surface line-level shortfall without a re-query.
        var newAllocByLine = new List<(Guid LineId, decimal AddedQty)>();
        var strategiesUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in detail.Lines)
        {
            var outstanding = line.OrderedQuantity - line.AllocatedQuantity;
            if (outstanding <= 0m) continue; // already fully allocated

            // Strategy + shelf life come from master.InventoryPolicies (Owner+Product >
            // Product > Owner > tenant default) unless the caller named a strategy.
            var policy = policyRepo is null
                ? EffectiveInventoryPolicy.Default
                : await policyRepo.ResolveAsync(line.OwnerId, line.ProductId, ct);
            var strategy = explicitStrategy ?? ResolveOrDefault(policy.AllocationStrategy);
            strategiesUsed.Add(strategy.Name);
            var minExpiry = DateOnly.FromDateTime(DateTime.UtcNow.Date)
                .AddDays(policy.MinRemainingShelfLifeDays);

            var candidates = await stockRepo.GetAllocationCandidatesAsync(
                detail.Header.WarehouseId,
                line.ProductId,
                line.OwnerId,
                line.UomId,
                minExpiry,
                ct);

            IReadOnlyDictionary<Guid, LotDates>? lots = null;
            if (strategy.NeedsLotDates)
            {
                var lotIds = candidates.Where(c => c.LotId.HasValue).Select(c => c.LotId!.Value).Distinct().ToList();
                if (lotIds.Count > 0)
                    lots = await stockRepo.GetLotDatesAsync(lotIds, ct);
            }

            var decision = strategy.Allocate(new AllocationContext(
                line.Id, outstanding, candidates, lots));

            if (decision.Picks.Count == 0)
            {
                // No-op for this line — full shortfall recorded later
                // by recomputing from line.AllocatedQuantity vs Ordered.
                continue;
            }

            // Apply the picks: write OrderAllocation + bump Stock +
            // accumulate the line delta (commit per-line at the end so
            // the line UPDATE is one statement).
            decimal addedThisLine = 0m;
            foreach (var pick in decision.Picks)
            {
                var allocation = new OrderAllocation
                {
                    Id = Guid.NewGuid(),
                    SalesOrderLineId = line.Id,
                    StockId = pick.StockId,
                    AllocatedQuantity = pick.Quantity,
                    Status = "Active",
                };
                await allocRepo.CreateAsync(allocation, ActorOrNull(currentUserId), ct);
                await stockRepo.AdjustQuantityAllocatedAsync(
                    pick.StockId, pick.Quantity, ActorOrNull(currentUserId), ct);
                addedThisLine += pick.Quantity;
            }

            await soRepo.AdjustLineAllocatedQuantityAsync(
                line.Id, addedThisLine, ActorOrNull(currentUserId), ct);

            newAllocByLine.Add((line.Id, addedThisLine));
        }

        // Decide target header status. Recompute outstanding using the
        // initial line state + what we just allocated; one fresh read
        // of the full lines list would also work but adds a round-trip.
        var perLineShortfall = detail.Lines.ToDictionary(
            l => l.Id,
            l =>
            {
                var added = newAllocByLine
                    .FirstOrDefault(t => t.LineId == l.Id).AddedQty;
                var newTotalAllocated = l.AllocatedQuantity + added;
                var shortfall = l.OrderedQuantity - newTotalAllocated;
                return shortfall > 0m ? shortfall : 0m;
            });

        var totalShortfall = perLineShortfall.Values.Sum();
        var targetStatus = totalShortfall <= 0m ? "Allocated" : "Allocating";

        // Order configuration "full orders only": not enough stock for the whole order -> write
        // nothing (scope not completed = rolled back) and leave the SO as it was.
        if (fullOnly && totalShortfall > 0m)
        {
            _logger.LogInformation("SO {SoNumber} skipped (full-only, short {Shortfall})", detail.Header.SoNumber, totalShortfall);
            return BuildResult(detail.Lines, Array.Empty<(Guid, decimal)>()) with { SkippedNotFull = true };
        }

        // Try Open → target, then Allocating → target. Whichever applies
        // hits; the other is a no-op via WHERE Status=@from filter.
        var changed =
               await soRepo.SetStatusAsync(salesOrderId, "Open",       targetStatus, ActorOrNull(currentUserId), ct)
            || await soRepo.SetStatusAsync(salesOrderId, "Allocating", targetStatus, ActorOrNull(currentUserId), ct);

        if (!changed)
            throw new InvalidOperationException(
                $"Failed to flip SO {salesOrderId} status to '{targetStatus}' — concurrent state change?");

        scope.Complete();

        var result = BuildResult(detail.Lines, newAllocByLine);
        _logger.LogInformation(
            "Allocated SO {SoNumber} ({SoId}) — strategy={Strategy} status={Status} fully={Full} shortfall={Shortfall}",
            detail.Header.SoNumber, salesOrderId, string.Join("+", strategiesUsed), targetStatus,
            result.IsFullyAllocated, totalShortfall);

        return result;
    }

    public async Task<int> ReleaseAllForSalesOrderAsync(
        Guid tenantId,
        Guid salesOrderId,
        string reason,
        Guid currentUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Release reason is required.", nameof(reason));

        var allocRepo = _allocRepoFactory.For(tenantId);
        var stockRepo = _stockRepoFactory.For(tenantId);
        var soRepo = _soRepoFactory.For(tenantId);

        // Caller owns the TransactionScope (SalesOrderService.CancelAsync
        // typically). All four steps below land or none. Same SO lock as
        // AllocateAsync so a release can't interleave with an allocation.
        await stockRepo.AcquireAppLocksAsync(new[] { SoLock(salesOrderId) }, ct: ct);
        var activeEntities = await allocRepo.GetActiveEntitiesBySalesOrderIdAsync(
            salesOrderId, ct);
        if (activeEntities.Count == 0) return 0;

        // Step 1: Decrement Stock.QuantityAllocated per allocation.
        foreach (var alloc in activeEntities)
        {
            await stockRepo.AdjustQuantityAllocatedAsync(
                alloc.StockId, -alloc.AllocatedQuantity, ActorOrNull(currentUserId), ct);
        }

        // Step 2: Decrement SalesOrderLines.AllocatedQuantity per line
        // (sum freed qty across that line's allocations).
        var freedByLine = activeEntities
            .GroupBy(a => a.SalesOrderLineId)
            .Select(g => (LineId: g.Key, Total: g.Sum(a => a.AllocatedQuantity)));
        foreach (var (lineId, total) in freedByLine)
        {
            await soRepo.AdjustLineAllocatedQuantityAsync(
                lineId, -total, ActorOrNull(currentUserId), ct);
        }

        // Step 3: Bulk-flip Active → Released with audit on every row.
        var released = await allocRepo.ReleaseAllForSalesOrderAsync(
            salesOrderId, reason.Trim(), ActorOrNull(currentUserId), ct);

        _logger.LogInformation(
            "Released {Count} allocation(s) for SO {SoId} — reason: {Reason}",
            released, salesOrderId, reason);

        return released;
    }

    private static AllocationResult BuildResult(
        IReadOnlyList<SalesOrderLine> linesBefore,
        IReadOnlyList<(Guid LineId, decimal AddedQty)> additions)
    {
        var byLine = additions.ToDictionary(t => t.LineId, t => t.AddedQty);

        var shortfallByLineId = linesBefore.ToDictionary(
            l => l.Id,
            l =>
            {
                var added = byLine.GetValueOrDefault(l.Id, 0m);
                var newTotal = l.AllocatedQuantity + added;
                var shortfall = l.OrderedQuantity - newTotal;
                return shortfall > 0m ? shortfall : 0m;
            });

        var fullyAllocated = shortfallByLineId.Values.Count(s => s == 0m);

        return new AllocationResult(
            IsFullyAllocated: shortfallByLineId.Values.All(s => s == 0m),
            LineCount: linesBefore.Count,
            FullyAllocatedLineCount: fullyAllocated,
            ShortfallByLineId: shortfallByLineId);
    }

    private static string SoLock(Guid soId) => $"wms:alloc:so:{soId:N}";

    private static string PoolLock(Guid warehouseId, Guid productId, Guid ownerId) =>
        $"wms:alloc:pool:{warehouseId:N}:{productId:N}:{ownerId:N}";

    // Policy names a strategy that isn't registered (e.g. a test host with FIFO only):
    // fall back to the default instead of failing the allocation.
    private IAllocationStrategy ResolveOrDefault(string? name)
    {
        try { return _strategyResolver.Resolve(name); }
        catch (InvalidOperationException)
        {
            _logger.LogWarning("Allocation strategy '{Name}' from inventory policy is not registered; using default.", name);
            return _strategyResolver.Resolve(null);
        }
    }

    // Background callers (OMS auto-allocation job) have no user: Guid.Empty
    // would break the AllocatedBy / ReleasedBy FKs, so it is stored as NULL.
    private static Guid? ActorOrNull(Guid userId) => userId == Guid.Empty ? null : userId;
}
