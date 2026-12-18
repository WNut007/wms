using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.Common.Auditing;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Outbound;

namespace WMS.BLL.Services.Outbound;

// Removes chosen allocations from a sales order (SO detail -> allocation tab -> delete).
// Only Active allocations while the SO is still Allocating / Allocated (no pick task yet: once a pick
// task exists its lines point at the allocations, so the operator cancels the pick task first).
// In one transaction: Stock.QuantityAllocated -= qty, SalesOrderLines.AllocatedQuantity -= qty,
// allocation -> Released (ReleasedBy/At/Reason kept on the row), then the SO status is recomputed:
//   every line still covered (allocated + picked >= ordered) -> Allocated
//   something still allocated                                -> Allocating (จัดสรรไม่ครบ)
//   nothing allocated any more                               -> Open
public interface IAllocationReleaseService
{
    Task<AllocationReleaseResult> ReleaseAsync(
        Guid tenantId, Guid salesOrderId, IReadOnlyCollection<Guid> allocationIds, string? reason,
        Guid currentUserId, CancellationToken ct = default);
}

public sealed record AllocationReleaseResult(int Released, decimal ReleasedQuantity, string Status);

public sealed class AllocationReleaseService : IAllocationReleaseService
{
    private readonly ISalesOrderRepositoryFactory _soRepoFactory;
    private readonly IOrderAllocationRepositoryFactory _allocRepoFactory;
    private readonly IStockRepositoryFactory _stockRepoFactory;
    private readonly ILogger<AllocationReleaseService> _logger;

    public AllocationReleaseService(ISalesOrderRepositoryFactory soRepoFactory, IOrderAllocationRepositoryFactory allocRepoFactory,
        IStockRepositoryFactory stockRepoFactory, ILogger<AllocationReleaseService> logger)
    {
        _soRepoFactory = soRepoFactory; _allocRepoFactory = allocRepoFactory; _stockRepoFactory = stockRepoFactory; _logger = logger;
    }

    public async Task<AllocationReleaseResult> ReleaseAsync(
        Guid tenantId, Guid salesOrderId, IReadOnlyCollection<Guid> allocationIds, string? reason,
        Guid currentUserId, CancellationToken ct = default)
    {
        if (allocationIds is null || allocationIds.Count == 0)
            throw new ArgumentException("เลือกรายการจัดสรรอย่างน้อย 1 รายการ", nameof(allocationIds));
        var why = string.IsNullOrWhiteSpace(reason) ? "ลบการจัดสรรจากหน้าออเดอร์" : reason.Trim();
        if (why.Length > 500) why = why[..500];
        Guid? actor = currentUserId == Guid.Empty ? null : currentUserId;

        var soRepo = _soRepoFactory.For(tenantId);
        var allocRepo = _allocRepoFactory.For(tenantId);
        var stockRepo = _stockRepoFactory.For(tenantId);

        using var _ = AuditScope.WithReason(why);
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);

        // Same app lock as AllocationService so a delete can't interleave with an allocation run on this SO.
        await stockRepo.AcquireAppLocksAsync(new[] { $"wms:alloc:so:{salesOrderId:N}" }, ct: ct);

        var so = await soRepo.GetByIdAsync(salesOrderId, ct)
                 ?? throw new InvalidOperationException("ไม่พบออเดอร์");
        if (so.Header.Status is not ("Allocating" or "Allocated"))
            throw new InvalidOperationException(so.Header.Status is "Picking" or "Picked" or "PartiallyPicked"
                ? "ออเดอร์มีใบหยิบแล้ว ยกเลิกใบหยิบก่อนจึงลบการจัดสรรได้"
                : $"ลบการจัดสรรไม่ได้ในสถานะ {so.Header.Status}");

        var active = (await allocRepo.GetActiveEntitiesBySalesOrderIdAsync(salesOrderId, ct)).ToDictionary(a => a.Id);
        var wanted = allocationIds.Distinct().ToList();
        var missing = wanted.Where(id => !active.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException("บางรายการหยิบแล้ว หรือถูกลบไปแล้ว รีเฟรชแล้วลองใหม่");

        var picks = wanted.Select(id => active[id]).ToList();
        foreach (var a in picks)
        {
            await stockRepo.AdjustQuantityAllocatedAsync(a.StockId, -a.AllocatedQuantity, actor, ct);
            if (!await allocRepo.ReleaseAsync(a.Id, why, actor, ct))
                throw new InvalidOperationException("รายการจัดสรรเปลี่ยนไประหว่างลบ รีเฟรชแล้วลองใหม่");
        }
        foreach (var g in picks.GroupBy(a => a.SalesOrderLineId))
            await soRepo.AdjustLineAllocatedQuantityAsync(g.Key, -g.Sum(a => a.AllocatedQuantity), actor, ct);

        // Recompute from the lines after the change.
        var after = await soRepo.GetByIdAsync(salesOrderId, ct)
                    ?? throw new InvalidOperationException("ไม่พบออเดอร์");
        var target = TargetStatus(after.Lines.Select(l => (l.OrderedQuantity, l.AllocatedQuantity, l.PickedQuantity)));
        if (target != so.Header.Status && !await soRepo.SetStatusAsync(salesOrderId, so.Header.Status, target, actor, ct))
            throw new InvalidOperationException("สถานะออเดอร์เปลี่ยนไประหว่างลบ รีเฟรชแล้วลองใหม่");

        scope.Complete();
        var qty = picks.Sum(a => a.AllocatedQuantity);
        _logger.LogInformation("Released {Count} allocation(s) ({Qty}) on SO {SoId} -> {Status}: {Reason}",
            picks.Count, qty, salesOrderId, target, why);
        return new AllocationReleaseResult(picks.Count, qty, target);
    }

    // Pure: SO status from its lines once some allocations are gone.
    public static string TargetStatus(IEnumerable<(decimal Ordered, decimal Allocated, decimal Picked)> lines)
    {
        var list = lines.ToList();
        if (list.Count > 0 && list.All(l => l.Allocated + l.Picked >= l.Ordered)) return "Allocated";
        return list.Any(l => l.Allocated > 0m) ? "Allocating" : "Open";
    }
}
