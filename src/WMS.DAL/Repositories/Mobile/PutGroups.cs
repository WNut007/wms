namespace WMS.DAL.Repositories.Mobile;

// The putaway queue as work units, shared by /Inventory/Putaway (desk) and /M/Put (scan app):
//   p:{palletId}            an LPN, all its stock (unchanged)
//   s:{stockId}             one loose stock row; Qty may be less than OnHand when the rest belongs to a kit group
//   k:{receiptId}:{kitId}   a virtual kit received on one receipt: n whole kits = MIN(part qty / QtyPerKit) over every part
//                           of that kit on that receipt. Putting it away moves n x per of each part to one bin; whatever
//                           is left over (part of a kit, or extra parts) stays as single s: rows to put away one by one.
// A kit whose parts are not all still waiting (one was already put away on its own) has 0 whole kits -> only single rows.
public sealed record PutLine(MStockRow Row, decimal Qty);

public sealed class PutGroup
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "stock"; // lpn | stock | kit
    public Guid? LpnId { get; init; } public string? Lpn { get; init; } public Guid? Stock { get; init; }
    public Guid? KitProductId { get; init; } public string? KitCode { get; init; } public string? KitName { get; init; } public int Kits { get; init; }
    public string? Receipt { get; init; }
    public List<PutLine> Lines { get; init; } = new();
    public MStockRow F => Lines[0].Row;
    public decimal Qty => Lines.Sum(l => l.Qty);
    public int Mins => (int)(DateTime.UtcNow - Lines.Min(l => l.Row.Since)).TotalMinutes;
    public int Skus => Lines.Select(l => l.Row.ProductId).Distinct().Count();
    public bool IsKit => Kind == "kit";
}

public static class PutGroups
{
    public static async Task<List<PutGroup>> LoadAsync(IMobileScanRepository repo, Guid warehouseId, CancellationToken ct = default)
    {
        var rows = await repo.PutQueueAsync(warehouseId, ct);
        var loose = rows.Where(r => r.PalletId is null).Select(r => r.StockId).ToList();
        var (links, parts) = await repo.PutKitsAsync(loose, ct);
        return Build(rows, links, parts);
    }

    public static List<PutGroup> Build(IReadOnlyList<MStockRow> rows, IReadOnlyList<MKitLink> links, IReadOnlyList<MKitPart> parts)
    {
        var order = rows.Select((r, i) => (r.StockId, i)).ToDictionary(x => x.StockId, x => x.i);
        var groups = new List<PutGroup>();
        foreach (var g in rows.Where(r => r.PalletId is not null).GroupBy(r => r.PalletId!.Value))
        {
            var f = g.First();
            groups.Add(new PutGroup { Id = "p:" + g.Key, Kind = "lpn", LpnId = g.Key, Lpn = f.PalletNumber, Lines = g.Select(r => new PutLine(r, r.OnHand)).ToList() });
        }

        var link = links.ToDictionary(l => l.StockId);
        var left = rows.Where(r => r.PalletId is null).ToDictionary(r => r.StockId, r => r.OnHand);
        foreach (var kg in rows.Where(r => r.PalletId is null && link.ContainsKey(r.StockId)).GroupBy(r => (link[r.StockId].HeaderId, link[r.StockId].KitProductId)))
        {
            var need = parts.Where(p => p.HeaderId == kg.Key.HeaderId && p.KitProductId == kg.Key.KitProductId && p.QtyPerKit > 0).ToList();
            if (need.Count == 0) continue;
            var kits = need.Min(p => Math.Floor(kg.Where(r => r.ProductId == p.ProductId).Sum(r => r.OnHand) / p.QtyPerKit));
            if (kits < 1) continue;
            var lines = new List<PutLine>();
            foreach (var p in need)
            {
                var want = kits * p.QtyPerKit;
                foreach (var r in kg.Where(r => r.ProductId == p.ProductId))
                {
                    if (want <= 0) break;
                    var take = Math.Min(want, left[r.StockId]);
                    if (take <= 0) continue;
                    lines.Add(new PutLine(r, take)); left[r.StockId] -= take; want -= take;
                }
            }
            var l0 = link[kg.First().StockId];
            groups.Add(new PutGroup
            {
                Id = $"k:{kg.Key.HeaderId:N}:{kg.Key.KitProductId:N}", Kind = "kit", KitProductId = kg.Key.KitProductId, KitCode = l0.KitCode, KitName = l0.KitName,
                Kits = (int)kits, Receipt = l0.ReceivingNumber, Lines = lines.OrderBy(x => order[x.Row.StockId]).ToList(),
            });
        }

        foreach (var r in rows.Where(r => r.PalletId is null && left[r.StockId] > 0))
            groups.Add(new PutGroup { Id = "s:" + r.StockId, Kind = "stock", Stock = r.StockId, Receipt = link.GetValueOrDefault(r.StockId)?.ReceivingNumber, Lines = new() { new PutLine(r, left[r.StockId]) } });

        return groups.OrderBy(g => g.Lines.Min(l => l.Row.Since)).ThenBy(g => g.Lines.Min(l => order[l.Row.StockId])).ToList();
    }
}
