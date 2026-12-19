using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Kitting;

namespace WMS.BLL.Services.Inventory;

// De-kit (WoType Disassemble, BOM step 5): take N whole kits apart and put the parts back into stock.
//   line 0   = the kit, reserved at Release like any component; a batch consumes N kits (KitConsume)
//   lines 1+ = parts returned: BOM qty x N each (KitProduce at the output location); damaged parts typed as scrap
//              are not put back. A lot-tracked part goes back to the lot it was built from (KitGenealogy of the kit
//              lots consumed), else to OutputLotNo / the order number.
public sealed partial class KitWorkOrderService
{
    private async Task<KitBatchResult> DisassembleBatchAsync(Guid tenantId, IKitWorkOrderRepository repo, IStockRepository stock, KitWoWork wo,
        KitBatchRequest req, Guid outLoc, bool last, Guid? userId, CancellationToken ct)
    {
        var kitLine = wo.Lines.FirstOrDefault(l => l.LineNo == 0) ?? throw new InvalidOperationException("ใบงานแยกชุดไม่มีบรรทัดชุดสินค้า");
        var parts = wo.Lines.Where(l => l.LineNo != 0).ToList();

        // ---- scrap (damaged parts) per line: never more than what comes out of the kits ----
        var back = new Dictionary<Guid, (decimal Out, decimal Scrap)>();
        foreach (var l in parts)
        {
            var scrap = req.Scrap is not null && req.Scrap.TryGetValue(l.Id, out var sc) ? sc : 0m;
            if (scrap < 0) throw new ArgumentException($"ของเสียของ {l.Sku} ติดลบไม่ได้");
            var outQty = Math.Round(l.QtyPerKit * req.Qty, 4, MidpointRounding.AwayFromZero);
            if (scrap > outQty) throw new ArgumentException($"{l.Sku}: ของเสีย {N(scrap)} มากกว่าที่ได้จากชุด {N(outQty)}");
            back[l.Id] = (outQty, scrap);
        }

        await SerialGateAsync(tenantId, wo, req.Qty, parts.ToDictionary(l => l.Id, l => (back[l.Id].Out - back[l.Id].Scrap, back[l.Id].Scrap))
            .Append(new KeyValuePair<Guid, (decimal, decimal)>(kitLine.Id, (req.Qty, 0m))).ToDictionary(kv => kv.Key, kv => kv.Value), ct);

        // ---- take the kits: reserved first, more from free kit stock if the reservation ran short ----
        var reserved = kitLine.Allocs.Sum(a => a.Left);
        if (req.Qty > reserved)
        {
            var want = req.Qty - reserved;
            var got = await AllocateAsync(tenantId, repo, stock, wo.WarehouseId, wo.OwnerId, kitLine, want, all: true, userId, ct);
            if (got < want) throw new InvalidOperationException($"ชุด {wo.KitCode} ที่จองไว้เหลือ {N(reserved)} และในคลังว่างไม่พอเติม (ขาด {N(want - got)})");
            wo = await LoadAsync(repo, wo.WarehouseId, wo.Id, ct);
            kitLine = wo.Lines.First(l => l.LineNo == 0);
        }
        var kitLots = new HashSet<Guid>();
        Guid? firstKitLot = null;
        var todo = req.Qty;
        foreach (var a in kitLine.Allocs)
        {
            if (todo <= 0) break;
            var q = Math.Min(a.Left, todo);
            if (q <= 0) continue;
            await stock.AdjustQuantityAllocatedAsync(a.StockId, -q, userId, ct);
            await stock.UpsertOnHandAsync(new StockKey(a.LocationId, kitLine.ProductId, a.LotId, a.PalletId, a.OwnerId, a.UomId), -q,
                new StockMovementContext(StockMovementType.KitConsume, userId, "KitWorkOrderLine", kitLine.Id, wo.WoNumber), ct);
            await repo.ConsumeAllocAsync(a.Id, q, ct);
            a.ConsumedQty += q;
            if (a.LotId is { } kl) { kitLots.Add(kl); firstKitLot ??= kl; }
            todo -= q;
        }
        await repo.AddLineQtyAsync(kitLine.Id, 0, req.Qty, 0, userId, ct);

        // ---- parts back to stock ----
        var outputId = Guid.NewGuid();
        var trace = new List<KitGenealogyRow>();
        Guid? anyStock = null;
        var backLots = new Dictionary<Guid, Guid?>();
        var lots = _lots.For(tenantId);
        foreach (var l in parts)
        {
            var (outQty, scrap) = back[l.Id];
            var put = outQty - scrap;
            if (put > 0)
            {
                Guid? lotId = null;
                if (!string.IsNullOrWhiteSpace(l.Tracking) && !string.Equals(l.Tracking, "None", StringComparison.OrdinalIgnoreCase))
                    lotId = await repo.GenealogyLotAsync(kitLots, l.ProductId, ct)
                        ?? await lots.GetOrCreateAsync(l.ProductId, string.IsNullOrWhiteSpace(wo.OutputLotNo) ? wo.WoNumber : wo.OutputLotNo!.Trim(),
                            DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7).Date), wo.OutputExpiry is { } e ? DateOnly.FromDateTime(e) : null, userId, ct);
                var row = await stock.UpsertOnHandAsync(new StockKey(outLoc, l.ProductId, lotId, null, wo.OwnerId, l.UomId), put,
                    new StockMovementContext(StockMovementType.KitProduce, userId, "KitWorkOrderLine", l.Id, wo.WoNumber), ct);
                anyStock ??= row.Id;
                backLots[l.Id] = lotId;
                trace.Add(new KitGenealogyRow(l.ProductId, lotId, put));
            }
            await repo.AddLineQtyAsync(l.Id, 0, put, scrap, userId, ct);
        }
        if (anyStock is null) throw new InvalidOperationException("ทุกชิ้นส่วนเป็นของเสีย ไม่มีอะไรคืนเข้าสต็อก · ใช้ปรับสต็อกตัดชุดแทน");

        // output row = the kits taken apart (lot = kit lot), genealogy = parts returned per lot
        var batch = await repo.InsertOutputAsync(outputId, wo.Id, req.Qty, firstKitLot, outLoc, anyStock.Value, req.Note, userId, ct);
        await repo.InsertGenealogyAsync(wo.Id, outputId, firstKitLot, trace, ct);
        await repo.InsertBillingAsync(outputId, "KitDisassemble", userId, ct);
        await ApplySerialsAsync(tenantId, wo, outputId, outLoc, null, backLots, userId, ct);
        if (!await repo.AddProducedAsync(wo.Id, req.Qty, userId, ct)) throw new InvalidOperationException("สถานะใบงานเปลี่ยนไปแล้ว ลองเปิดใหม่");
        if (last) await FinishAsync(repo, stock, wo, null, userId, ct);
        return new KitBatchResult(batch, req.Qty, wo.ProducedQty + req.Qty, wo.PlannedQty, last, null);
    }
}
