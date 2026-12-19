using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Kitting;
using WMS.DAL.Repositories.Master;

namespace WMS.BLL.Services.Inventory;

// Kitting v2 partial reservation: a work order can be released for only the whole kits free stock covers now
// ("จองเท่าที่มี n ชุด"), and topped up later ("จองเพิ่ม") while it stays open. Reservations are always whole kits:
// a line holds Target(K) = its RequiredQty scaled to K kits (scrap allowance included), never a loose remainder.
public sealed partial class KitWorkOrderService
{
    // lines that hold a reservation: assemble = every part, de-kit = the kit itself (line 0)
    private static IEnumerable<KitWoLineWork> ReserveLines(KitWoWork wo) => wo.Lines.Where(l => wo.WoType != "Disassemble" || l.LineNo == 0);

    /// <summary>Quantity a line must hold (consumed + scrapped + still reserved) to cover <paramref name="kits"/> kits of the order.</summary>
    internal static decimal Target(KitWoWork wo, KitWoLineWork l, decimal kits)
    {
        if (kits >= wo.PlannedQty) return l.RequiredQty;
        if (wo.WoType == "Disassemble") return Math.Round(l.QtyPerKit * kits, 4, MidpointRounding.AwayFromZero);
        var t = l.RequiredQty * kits / wo.PlannedQty;
        return l.RequiredQty == Math.Floor(l.RequiredQty) ? Math.Ceiling(t - 0.000001m) : Math.Round(t, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>Whole kits the order's reservations cover now (kits already made included).</summary>
    internal static decimal Covered(KitWoWork wo)
    {
        var lines = ReserveLines(wo).ToList();
        if (lines.Count == 0) return 0;
        var k = wo.PlannedQty;
        while (k > 0 && lines.Any(l => Target(wo, l, k) > l.AllocatedQty + 0.00001m)) k--;
        return Math.Max(k, wo.ProducedQty);
    }

    // free stock per (product, unit): one SKU on two lines (a part also inside a sub-kit) shares the same pool
    private static (Guid, Guid) Key(KitWoLineWork l) => (l.ProductId, l.UomId);

    private async Task<Dictionary<(Guid, Guid), decimal>> FreeAsync(Guid tenantId, IStockRepository stock, KitWoWork wo, CancellationToken ct)
    {
        var policy = _policies?.For(tenantId);
        var free = new Dictionary<(Guid, Guid), decimal>();
        foreach (var l in ReserveLines(wo))
        {
            if (free.ContainsKey(Key(l))) continue;
            var pol = policy is null ? EffectiveInventoryPolicy.Default : await policy.ResolveAsync(wo.OwnerId, l.ProductId, ct);
            var minExpiry = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(pol.MinRemainingShelfLifeDays);
            var c = await stock.GetAllocationCandidatesAsync(wo.WarehouseId, l.ProductId, wo.OwnerId, l.UomId, minExpiry, ct);
            free[Key(l)] = c.Sum(s => Math.Max(0, s.QuantityOnHand - s.QuantityAllocated));
        }
        return free;
    }

    // can `kits` be covered by what the lines hold + free stock (lines sharing a SKU draw on one pool)?
    private static bool Fits(KitWoWork wo, IEnumerable<KitWoLineWork> lines, IReadOnlyDictionary<(Guid, Guid), decimal> free, decimal kits) =>
        lines.GroupBy(Key).All(g => g.Sum(l => Math.Max(0, Target(wo, l, kits) - l.AllocatedQty)) <= free.GetValueOrDefault(g.Key) + 0.00001m);

    /// <summary>Largest whole-kit total (<= planned) the current reservations + free stock can cover.</summary>
    private static decimal Reachable(KitWoWork wo, IReadOnlyDictionary<(Guid, Guid), decimal> free)
    {
        var lines = ReserveLines(wo).ToList();
        var k = wo.PlannedQty;
        while (k > 0 && !Fits(wo, lines, free, k)) k--;
        return k;
    }

    // reserve every reservable line up to Target(kits); a short line throws and the caller's scope rolls back
    private async Task ReserveToAsync(Guid tenantId, IKitWorkOrderRepository repo, IStockRepository stock, KitWoWork wo, decimal kits, Guid? userId, CancellationToken ct)
    {
        var shorts = new List<string>();
        foreach (var line in ReserveLines(wo))
        {
            var need = Target(wo, line, kits) - line.AllocatedQty;
            if (need <= 0) continue;
            var got = await AllocateAsync(tenantId, repo, stock, wo.WarehouseId, wo.OwnerId, line, need, all: true, userId, ct);
            if (got < need) shorts.Add($"{line.Sku} ขาด {N(need - got)}");
        }
        if (shorts.Count > 0)
            throw new InvalidOperationException((wo.WoType == "Disassemble" ? "ชุดในคลังไม่พอ: " : "ชิ้นส่วนไม่พอ: ") + string.Join(", ", shorts) + " · ลดจำนวนชุดหรือรอของเข้า");
    }

    public async Task<KitReservePlan> PlanAsync(Guid tenantId, Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        var free = await FreeAsync(tenantId, stock, wo, ct);
        var covered = wo.Status == "Draft" ? 0 : Covered(wo);
        var reach = Reachable(wo, free);
        // per SKU: one row per product, the kits that SKU alone allows (shortest one sets "reachable")
        var all = ReserveLines(wo).ToList();
        var lines = all.GroupBy(Key).Select(g =>
        {
            var k = wo.PlannedQty;
            while (k > 0 && !Fits(wo, g, free, k)) k--;
            return new KitReservePlanLine(g.First().Id, g.First().Sku, g.Sum(l => Target(wo, l, wo.PlannedQty)), g.Sum(l => l.AllocatedQty), free[g.Key], k);
        }).ToList();
        return new KitReservePlan(wo.PlannedQty, wo.ProducedQty, covered, Math.Max(reach, covered), lines);
    }

    public async Task<decimal> TopUpAsync(Guid tenantId, Guid warehouseId, Guid id, Guid? userId, CancellationToken ct = default)
    {
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id) }
            .Concat(wo.Lines.Select(l => PoolLock(warehouseId, l.ProductId, wo.OwnerId)).Distinct().OrderBy(x => x, StringComparer.Ordinal)).ToList(), ct: ct);
        wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.Status is not ("Released" or "Picking" or "InProgress")) throw new InvalidOperationException("จองเพิ่มได้เมื่อปล่อยใบงานแล้ว และยังไม่ปิด");
        var covered = Covered(wo);
        if (covered >= wo.PlannedQty) throw new InvalidOperationException("ใบงานนี้จองครบแล้ว");
        var reach = Reachable(wo, await FreeAsync(tenantId, stock, wo, ct));
        if (reach <= covered)
            throw new InvalidOperationException((wo.WoType == "Disassemble" ? "ยังไม่มีชุดว่างพอจองเพิ่ม" : "ของว่างยังไม่พอจองเพิ่มแม้แต่ 1 ชุด") + $" (จองไว้ {N(covered)} / {N(wo.PlannedQty)} ชุด)");
        await ReserveToAsync(tenantId, repo, stock, wo, reach, userId, ct);
        scope.Complete();
        return reach - covered;
    }
}

public sealed record KitReservePlanLine(Guid LineId, string Sku, decimal Need, decimal Allocated, decimal Free, decimal Kits);
public sealed record KitReservePlan(decimal Planned, decimal Produced, decimal Covered, decimal Reachable, IReadOnlyList<KitReservePlanLine> Lines);
