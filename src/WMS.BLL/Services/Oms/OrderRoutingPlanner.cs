using WMS.Common.Inventory;

namespace WMS.BLL.Services.Oms;

// Decides which warehouse(s) ship a channel order. Pure: the caller loads the
// order's warehouse-level lines, the candidate warehouses in priority order and
// the free quantity per (warehouse, product, UOM); the planner returns one or
// more fulfilment parts or a hold. No I/O, so every rule is unit-tested.
//
// Rules (docs/oms/README.md "Orders"):
//   1. The first warehouse, in priority order, that can ship every line → one part.
//   2. Otherwise, when the shop allows split shipments and the mode is AutoSplit,
//      fill greedily warehouse by warehouse → several parts, as long as the total
//      covers the order. Lines are split by quantity when needed.
//   3. Otherwise the order is held: AwaitingSplitDecision when a split would cover
//      it (HoldForDecision mode), SplitNotAllowed when the shop does not accept
//      split shipments, InsufficientStock when even all warehouses together fall short.
public static class OrderRoutingPlanner
{
    public const string AutoSplit = "AutoSplit";
    public const string HoldForDecision = "HoldForDecision";

    public static RoutingPlan Plan(
        IReadOnlyList<RoutingLine> lines,
        IReadOnlyList<Guid> warehousesByPriority,
        IReadOnlyDictionary<WarehouseStockKey, decimal> available,
        string incompleteStockMode,
        bool splitAllowed)
    {
        if (lines.Count == 0)
            return RoutingPlan.Hold("Other", "ออเดอร์ไม่มีรายการสินค้า");
        if (warehousesByPriority.Count == 0)
            return RoutingPlan.Hold("InsufficientStock", "ยังไม่ได้กำหนดคลังให้เจ้าของสินค้ารายนี้");

        var need = Demand(lines);

        // Rule 1: a single warehouse that covers everything.
        foreach (var wh in warehousesByPriority)
        {
            if (need.All(n => Free(available, wh, n.Key) >= n.Value))
                return RoutingPlan.Route(new[] { new RoutingPart(wh, lines.ToList()) }, "SingleWarehouse");
        }

        var total = need.ToDictionary(n => n.Key, n => warehousesByPriority.Sum(wh => Free(available, wh, n.Key)));
        var shortfall = need.Where(n => total[n.Key] < n.Value).ToList();
        if (shortfall.Count > 0)
        {
            var detail = string.Join(", ", shortfall.Select(s =>
                $"{LineLabel(lines, s.Key)} ขาด {Fmt(s.Value - total[s.Key])}"));
            return RoutingPlan.Hold("InsufficientStock", Cut(detail));
        }

        if (!splitAllowed)
            return RoutingPlan.Hold("SplitNotAllowed", "ไม่มีคลังเดียวที่มีครบ และร้านนี้ไม่รับการแยกส่ง");
        if (incompleteStockMode != AutoSplit)
            return RoutingPlan.Hold("AwaitingSplitDecision", "ไม่มีคลังเดียวที่มีครบ ต้องตัดสินใจว่าจะแยกส่งหรือรอ");

        // Rule 2: greedy split in priority order, line by line.
        var left = available.ToDictionary(kv => kv.Key, kv => kv.Value);
        var parts = new List<RoutingPart>();
        foreach (var wh in warehousesByPriority)
        {
            var taken = new List<RoutingLine>();
            foreach (var line in lines)
            {
                var remaining = line.Quantity - parts.SelectMany(p => p.Lines)
                    .Where(l => l.SourceKey == line.SourceKey).Sum(l => l.Quantity)
                    - taken.Where(l => l.SourceKey == line.SourceKey).Sum(l => l.Quantity);
                if (remaining <= 0) continue;
                var key = new WarehouseStockKey(wh, line.ProductId, line.UomId);
                var free = left.GetValueOrDefault(key);
                // a line with Lot criteria also draws on the stock whose lot matches
                var lotKey = line.LotCriteria is null ? (WarehouseStockKey?)null : key with { Lot = line.LotCriteria };
                if (lotKey is { } lk) free = Math.Min(free, left.GetValueOrDefault(lk));
                var qty = Math.Min(free, remaining);
                if (qty <= 0) continue;
                left[key] = left.GetValueOrDefault(key) - qty;
                if (lotKey is { } lk2) left[lk2] = left.GetValueOrDefault(lk2) - qty;
                taken.Add(line with { Quantity = qty });
            }
            if (taken.Count > 0) parts.Add(new RoutingPart(wh, taken));
        }
        return RoutingPlan.Route(parts, "AutoSplit");
    }

    // Every line counts against its product (Lot = null); a line with Lot criteria also
    // counts against the pool of stock whose lot matches those criteria.
    private static Dictionary<(Guid ProductId, Guid UomId, string? Lot), decimal> Demand(IReadOnlyList<RoutingLine> lines)
    {
        var need = new Dictionary<(Guid ProductId, Guid UomId, string? Lot), decimal>();
        foreach (var l in lines)
        {
            var k = (l.ProductId, l.UomId, (string?)null);
            need[k] = need.GetValueOrDefault(k) + l.Quantity;
            if (l.LotCriteria is null) continue;
            var lk = (l.ProductId, l.UomId, (string?)l.LotCriteria);
            need[lk] = need.GetValueOrDefault(lk) + l.Quantity;
        }
        return need;
    }

    private static decimal Free(IReadOnlyDictionary<WarehouseStockKey, decimal> available, Guid wh, (Guid ProductId, Guid UomId, string? Lot) k) =>
        Math.Max(0, available.GetValueOrDefault(new WarehouseStockKey(wh, k.ProductId, k.UomId, k.Lot)));

    private static string LineLabel(IReadOnlyList<RoutingLine> lines, (Guid ProductId, Guid UomId, string? Lot) k)
    {
        var code = lines.First(l => l.ProductId == k.ProductId && l.UomId == k.UomId).ProductCode;
        return k.Lot is null ? code : $"{code} (Lot {LotCriteria.Describe(LotCriteria.Parse(k.Lot))})";
    }

    private static string Fmt(decimal d) => d.ToString("0.####");
    private static string Cut(string s) => s.Length > 500 ? s[..500] : s;
}

// Lot = normalized Lot criteria JSON (LotCriteria.ToJson) for the pool of stock whose lot
// matches; null = all stock of the product.
public readonly record struct WarehouseStockKey(Guid WarehouseId, Guid ProductId, Guid UomId, string? Lot = null);

// One warehouse-level line: a channel order line resolved through its SKU mapping
// (bundles already exploded). SourceKey identifies the line across split parts.
public sealed record RoutingLine(
    Guid ChannelOrderLineId,
    Guid ProductId,
    Guid UomId,
    string ProductCode,
    decimal Quantity,
    Guid? FromBundleSkuMappingId,
    string? LotCriteria = null)
{
    public (Guid, Guid, Guid) SourceKey => (ChannelOrderLineId, ProductId, UomId);
}

public sealed record RoutingPart(Guid WarehouseId, IReadOnlyList<RoutingLine> Lines);

public sealed record RoutingPlan(
    IReadOnlyList<RoutingPart> Parts, string? Strategy, string? HoldReason, string? HoldDetail)
{
    public bool IsHold => HoldReason is not null;
    public static RoutingPlan Route(IReadOnlyList<RoutingPart> parts, string strategy) => new(parts, strategy, null, null);
    public static RoutingPlan Hold(string reason, string detail) => new(Array.Empty<RoutingPart>(), null, reason, detail);
}
