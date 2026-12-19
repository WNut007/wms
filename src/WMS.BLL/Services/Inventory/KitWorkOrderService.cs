using System.Transactions;
using WMS.BLL.Strategies.Allocation;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Kitting;
using WMS.DAL.Repositories.Master;

namespace WMS.BLL.Services.Inventory;

// Kitting work orders (ประกอบชุด, migration 109).
//   Release  reserve every component with the Storer's rotation (FIFO / FEFO policy), Stock.QuantityAllocated is bumped
//            like SO allocation so every "available" figure stays right. All or nothing: short components -> refused.
//   Record   one batch of N kits: consume reserved components (+ scrap) -> KitConsume movements, add kit stock at the output
//            location -> KitProduce movement, output row + genealogy (kit lot <- component lots). Last batch completes the order.
//   Close    finish short: leftover reservations are given back. Cancel: only before any batch.
// Same pool locks as AllocationService so a work order and a sales order never take the same free stock at once.
public interface IKitWorkOrderService
{
    Task ReleaseAsync(Guid tenantId, Guid warehouseId, Guid id, Guid? userId, CancellationToken ct = default);
    Task<KitBatchResult> RecordBatchAsync(Guid tenantId, Guid warehouseId, Guid id, KitBatchRequest req, Guid? userId, CancellationToken ct = default);
    Task CloseAsync(Guid tenantId, Guid warehouseId, Guid id, string? note, Guid? userId, CancellationToken ct = default);
    Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid? userId, CancellationToken ct = default);
}

public sealed record KitBatchRequest(decimal Qty, IReadOnlyDictionary<Guid, decimal>? Scrap, string? Note);
public sealed record KitBatchResult(int BatchNo, decimal Qty, decimal Produced, decimal Planned, bool Completed, string? Lot);

public sealed class KitWorkOrderService : IKitWorkOrderService
{
    private readonly IKitWorkOrderRepositoryFactory _kits;
    private readonly IStockRepositoryFactory _stock;
    private readonly ILotRepositoryFactory _lots;
    private readonly IAllocationStrategyResolver _strategies;
    private readonly IInventoryPolicyRepositoryFactory? _policies;

    public KitWorkOrderService(IKitWorkOrderRepositoryFactory kits, IStockRepositoryFactory stock, ILotRepositoryFactory lots,
        IAllocationStrategyResolver strategies, IInventoryPolicyRepositoryFactory? policies = null)
    {
        _kits = kits; _stock = stock; _lots = lots; _strategies = strategies; _policies = policies;
    }

    private static TransactionScope Scope() => new(TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);

    private static string WoLock(Guid id) => $"wms:kitwo:{id:N}";
    private static string PoolLock(Guid wh, Guid product, Guid owner) => $"wms:alloc:pool:{wh:N}:{product:N}:{owner:N}";
    private static string N(decimal v) => v.ToString("0.####");

    private static async Task<KitWoWork> LoadAsync(IKitWorkOrderRepository repo, Guid wh, Guid id, CancellationToken ct) =>
        await repo.GetWorkAsync(wh, id, ct) ?? throw new InvalidOperationException("ไม่พบใบงานประกอบ");

    public async Task ReleaseAsync(Guid tenantId, Guid warehouseId, Guid id, Guid? userId, CancellationToken ct = default)
    {
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id) }
            .Concat(wo.Lines.Select(l => PoolLock(warehouseId, l.ProductId, wo.OwnerId)).Distinct().OrderBy(x => x, StringComparer.Ordinal)).ToList(), ct: ct);
        wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.Status != "Draft") throw new InvalidOperationException("ปล่อยได้เฉพาะใบงานที่ยังเป็นร่าง");
        if (wo.Lines.Count == 0) throw new InvalidOperationException("ใบงานไม่มีชิ้นส่วน");

        var shorts = new List<string>();
        var policy = _policies?.For(tenantId);
        foreach (var line in wo.Lines)
        {
            var need = line.RequiredQty - line.AllocatedQty;
            if (need <= 0) continue;
            var pol = policy is null ? EffectiveInventoryPolicy.Default : await policy.ResolveAsync(wo.OwnerId, line.ProductId, ct);
            IAllocationStrategy strategy;
            try { strategy = _strategies.Resolve(pol.AllocationStrategy); } catch (InvalidOperationException) { strategy = _strategies.Resolve(null); }
            var minExpiry = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(pol.MinRemainingShelfLifeDays);
            var candidates = await stock.GetAllocationCandidatesAsync(warehouseId, line.ProductId, wo.OwnerId, line.UomId, minExpiry, ct);
            IReadOnlyDictionary<Guid, LotDates>? lots = null;
            if (strategy.NeedsLotDates)
            {
                var ids = candidates.Where(c => c.LotId.HasValue).Select(c => c.LotId!.Value).Distinct().ToList();
                if (ids.Count > 0) lots = await stock.GetLotDatesAsync(ids, ct);
            }
            var decision = strategy.Allocate(new AllocationContext(line.Id, need, candidates, lots));
            var got = decision.Picks.Sum(p => p.Quantity);
            if (got < need) { shorts.Add($"{line.Sku} ขาด {N(need - got)}"); continue; }
            foreach (var pick in decision.Picks)
            {
                await repo.AddAllocationAsync(line.Id, pick.StockId, pick.Quantity, userId, ct);
                await stock.AdjustQuantityAllocatedAsync(pick.StockId, pick.Quantity, userId, ct);
            }
            await repo.AddLineQtyAsync(line.Id, got, 0, 0, userId, ct);
        }
        if (shorts.Count > 0) throw new InvalidOperationException("ชิ้นส่วนไม่พอ ปล่อยใบงานไม่ได้: " + string.Join(", ", shorts) + " · ลดจำนวนชุดหรือรอของเข้า");
        if (!await repo.SetReleasedAsync(id, userId, ct)) throw new InvalidOperationException("สถานะใบงานเปลี่ยนไปแล้ว ลองเปิดใหม่");
        scope.Complete();
    }

    public async Task<KitBatchResult> RecordBatchAsync(Guid tenantId, Guid warehouseId, Guid id, KitBatchRequest req, Guid? userId, CancellationToken ct = default)
    {
        if (req.Qty <= 0 || req.Qty != Math.Floor(req.Qty)) throw new ArgumentException("จำนวนชุดที่ประกอบได้ต้องเป็นจำนวนเต็มมากกว่า 0");
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id) }, ct: ct);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.Status is not ("Released" or "Picking" or "InProgress")) throw new InvalidOperationException("บันทึกผลได้เมื่อปล่อยใบงานแล้ว และยังไม่ปิด");
        var left = wo.PlannedQty - wo.ProducedQty;
        if (req.Qty > left) throw new ArgumentException($"เหลือให้ประกอบอีก {N(left)} ชุดเท่านั้น");
        var outLoc = wo.OutputLocationId ?? wo.StationLocationId ?? throw new ArgumentException("ใส่ตำแหน่งเก็บชุดที่เสร็จในใบงานก่อน");
        var last = req.Qty == left;

        // ---- consume components ----
        var trace = new List<KitGenealogyRow>();
        var lotIdsUsed = new HashSet<Guid>();
        foreach (var line in wo.Lines)
        {
            var scrap = req.Scrap is not null && req.Scrap.TryGetValue(line.Id, out var sc) ? sc : 0m;
            if (scrap < 0) throw new ArgumentException($"ของเสียของ {line.Sku} ติดลบไม่ได้");
            var reserved = line.Allocs.Sum(a => a.Left);
            var use = Math.Round(line.QtyPerKit * req.Qty, 4, MidpointRounding.AwayFromZero);
            // rounding of fractional parts (ribbon 0.012 / kit): the last batch takes whatever the reservation still holds
            if (last) use = Math.Max(0, reserved - scrap);
            var need = use + scrap;
            if (need > reserved)
                throw new InvalidOperationException($"{line.Sku}: ต้องใช้ {N(need)} แต่จองไว้เหลือ {N(reserved)} · ลดจำนวนชุดหรือของเสีย");
            var todo = need;
            foreach (var a in line.Allocs)
            {
                if (todo <= 0) break;
                var q = Math.Min(a.Left, todo);
                if (q <= 0) continue;
                await stock.AdjustQuantityAllocatedAsync(a.StockId, -q, userId, ct);
                await stock.UpsertOnHandAsync(new StockKey(a.LocationId, line.ProductId, a.LotId, a.PalletId, a.OwnerId, a.UomId), -q,
                    new StockMovementContext(StockMovementType.KitConsume, userId, "KitWorkOrderLine", line.Id, wo.WoNumber), ct);
                await repo.ConsumeAllocAsync(a.Id, q, ct);
                a.ConsumedQty += q;
                // genealogy: every component lot taken by this batch (scrap included)
                trace.Add(new KitGenealogyRow(line.ProductId, a.LotId, q));
                if (a.LotId is { } lid) lotIdsUsed.Add(lid);
                todo -= q;
            }
            await repo.AddLineQtyAsync(line.Id, 0, use, scrap, userId, ct);
        }

        // ---- kit lot + expiry ----
        Guid? lotId = null; string? lotNo = null;
        if (!string.Equals(wo.KitTracking, "None", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(wo.KitTracking))
        {
            lotNo = string.IsNullOrWhiteSpace(wo.OutputLotNo) ? wo.WoNumber : wo.OutputLotNo!.Trim();
            DateOnly? exp = wo.OutputExpiry is { } e ? DateOnly.FromDateTime(e) : null;
            if (exp is null && wo.ExpiryRule == "ShelfLife" && wo.ShelfLifeDays > 0)
                exp = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7).Date).AddDays(wo.ShelfLifeDays);
            if (exp is null && lotIdsUsed.Count > 0)
            {
                var dates = await stock.GetLotDatesAsync(lotIdsUsed.ToList(), ct);
                var exps = dates.Values.Where(d => d.ExpiryDate.HasValue).Select(d => d.ExpiryDate!.Value).ToList();
                if (exps.Count > 0) exp = exps.Min();
            }
            lotId = await _lots.For(tenantId).GetOrCreateAsync(wo.KitProductId, lotNo, DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7).Date), exp, userId, ct);
        }

        // ---- produce kit stock ----
        var outputId = Guid.NewGuid();
        var made = await stock.UpsertOnHandAsync(new StockKey(outLoc, wo.KitProductId, lotId, null, wo.OwnerId, wo.UomId), req.Qty,
            new StockMovementContext(StockMovementType.KitProduce, userId, "KitWorkOrderOutput", outputId, wo.WoNumber), ct);
        var batch = await repo.InsertOutputAsync(outputId, id, req.Qty, lotId, outLoc, made.Id, req.Note, userId, ct);
        await repo.InsertGenealogyAsync(id, outputId, lotId, trace, ct);
        if (!await repo.AddProducedAsync(id, req.Qty, userId, ct)) throw new InvalidOperationException("สถานะใบงานเปลี่ยนไปแล้ว ลองเปิดใหม่");
        if (last) await FinishAsync(repo, stock, wo, null, userId, ct);
        scope.Complete();
        return new KitBatchResult(batch, req.Qty, wo.ProducedQty + req.Qty, wo.PlannedQty, last, lotNo);
    }

    // gives back every reservation still open, then Completed
    private static async Task FinishAsync(IKitWorkOrderRepository repo, IStockRepository stock, KitWoWork wo, string? note, Guid? userId, CancellationToken ct)
    {
        foreach (var a in wo.Lines.SelectMany(l => l.Allocs).Where(a => a.Left > 0))
            await stock.AdjustQuantityAllocatedAsync(a.StockId, -a.Left, userId, ct);
        await repo.ReleaseAllocsAsync(wo.Id, userId, ct);
        if (!await repo.SetCompletedAsync(wo.Id, note, userId, ct)) throw new InvalidOperationException("สถานะใบงานเปลี่ยนไปแล้ว ลองเปิดใหม่");
    }

    public async Task CloseAsync(Guid tenantId, Guid warehouseId, Guid id, string? note, Guid? userId, CancellationToken ct = default)
    {
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id) }, ct: ct);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.Status != "InProgress") throw new InvalidOperationException("ปิดใบงานได้เมื่อประกอบไปแล้วอย่างน้อย 1 ครั้ง (ยังไม่เริ่ม ใช้ยกเลิกแทน)");
        await FinishAsync(repo, stock, wo, string.IsNullOrWhiteSpace(note) ? $"ปิดก่อนครบ ได้ {N(wo.ProducedQty)} / {N(wo.PlannedQty)}" : note, userId, ct);
        scope.Complete();
    }

    public async Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("ใส่เหตุผลที่ยกเลิก");
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id) }, ct: ct);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.ProducedQty > 0 || wo.Status is "Completed" or "Cancelled" or "InProgress")
            throw new InvalidOperationException("ยกเลิกได้เฉพาะใบงานที่ยังไม่ได้ประกอบ (ประกอบไปแล้ว ใช้ปิดใบงานแทน)");
        foreach (var a in wo.Lines.SelectMany(l => l.Allocs).Where(a => a.Left > 0))
            await stock.AdjustQuantityAllocatedAsync(a.StockId, -a.Left, userId, ct);
        await repo.ReleaseAllocsAsync(id, userId, ct);
        if (!await repo.SetCancelledAsync(id, reason.Trim(), userId, ct)) throw new InvalidOperationException("สถานะใบงานเปลี่ยนไปแล้ว ลองเปิดใหม่");
        scope.Complete();
    }
}
