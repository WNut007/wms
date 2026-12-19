using WMS.Common.Inventory;

namespace WMS.BLL.Services.Inventory;

// Kitting v2 step 4: pick a reserved part from its bin to the order's kitting station. The stock moves (Move ledger pair,
// reference KitWorkOrderPick) and the reservation moves with it, so "available" stays right at both ends and the batch
// later consumes from the station. Optional: a batch still consumes a reservation that was never picked.
public sealed partial class KitWorkOrderService
{
    public async Task<decimal> PickAsync(Guid tenantId, Guid warehouseId, Guid id, Guid allocId, decimal? qty, Guid? userId, CancellationToken ct = default)
    {
        var repo = _kits.For(tenantId); var stock = _stock.For(tenantId);
        var wo = await LoadAsync(repo, warehouseId, id, ct);
        var line0 = wo.Lines.FirstOrDefault(l => l.Allocs.Any(a => a.Id == allocId)) ?? throw new InvalidOperationException("ไม่พบรายการหยิบนี้ (อาจหยิบหรือใช้ไปแล้ว)");
        using var scope = Scope();
        await stock.AcquireAppLocksAsync(new[] { WoLock(id), PoolLock(warehouseId, line0.ProductId, wo.OwnerId) }.OrderBy(x => x, StringComparer.Ordinal).ToList(), ct: ct);
        wo = await LoadAsync(repo, warehouseId, id, ct);
        if (wo.WoType != "Assemble") throw new InvalidOperationException("ใบงานแยกชุดไม่มีการหยิบชิ้นส่วน");
        if (wo.Status is not ("Released" or "Picking" or "InProgress")) throw new InvalidOperationException("หยิบได้เมื่อปล่อยใบงานแล้ว และยังไม่ปิด");
        var station = wo.StationLocationId ?? throw new InvalidOperationException("ใบงานนี้ไม่ได้กำหนดสถานีประกอบ");
        var line = wo.Lines.First(l => l.Id == line0.Id);
        var a = line.Allocs.FirstOrDefault(x => x.Id == allocId) ?? throw new InvalidOperationException("ไม่พบรายการหยิบนี้ (อาจหยิบหรือใช้ไปแล้ว)");
        if (a.LocationId == station) throw new InvalidOperationException($"{line.Sku} อยู่ที่สถานีแล้ว");
        var q = qty ?? a.Left;
        if (q <= 0 || q > a.Left) throw new ArgumentException($"{line.Sku}: หยิบได้ไม่เกิน {N(a.Left)}");

        await stock.AdjustQuantityAllocatedAsync(a.StockId, -q, userId, ct);
        var (_, dst) = await stock.TransferStockAsync(a.StockId, station, q,
            new StockMovementContext(StockMovementType.Move, userId, "KitWorkOrderPick", line.Id, wo.WoNumber), ct);
        await stock.AdjustQuantityAllocatedAsync(dst.Id, q, userId, ct);
        await repo.MoveAllocAsync(a.Id, dst.Id, q, a.LocationId, userId, ct);
        scope.Complete();
        return q;
    }
}
