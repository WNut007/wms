using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Stock;

// Pure arithmetic for "how many may this shop sell". No I/O, so every rule is unit-tested.
//
//   free      = sellable on hand - allocated - demand not allocated yet   (from SQL, per product + UOM)
//   buffered  = free - buffer qty - free x buffer % - free x pre-blackout %
//   shop      = Shared: buffered · Percentage: buffered x % · Fixed: min(value, buffered)
//   item      = Single: floor(shop / qty per unit) · Bundle: min over non-gift components of floor(shop / component qty)
public static class StockSyncCalculator
{
    // Most specific active rule wins: shop + product, product, shop, Owner-wide.
    public static StockBufferRuleRow? PickRule(IReadOnlyList<StockBufferRuleRow> rules, Guid shopId, Guid productId) =>
        rules.FirstOrDefault(r => r.ShopId == shopId && r.ProductId == productId)
        ?? rules.FirstOrDefault(r => r.ShopId is null && r.ProductId == productId)
        ?? rules.FirstOrDefault(r => r.ShopId == shopId && r.ProductId is null)
        ?? rules.FirstOrDefault(r => r.ShopId is null && r.ProductId is null);

    public static decimal ShopQuantity(decimal free, StockBufferRuleRow? rule, StockSyncOwnerSettings owner,
        string shopMode, decimal? shopPct, ShopStockAllocationRow? productAllocation, decimal preBlackoutPct)
    {
        if (free <= 0) return 0;
        var bufferQty = rule is null ? owner.DefaultBufferQty : rule.BufferQty ?? 0;
        var bufferPct = rule is null ? owner.DefaultBufferPct : rule.BufferPct ?? 0;
        var q = free - Math.Max(0, bufferQty) - free * Clamp(bufferPct) / 100m - free * Clamp(preBlackoutPct) / 100m;
        if (q <= 0) return 0;

        // A per-product allocation overrides the shop-wide mode.
        if (productAllocation is not null)
            return productAllocation.Mode == "Fixed"
                ? Math.Min(Math.Max(0, productAllocation.Value), q)
                : q * Clamp(productAllocation.Value) / 100m;
        return shopMode == "Percentage" ? q * Clamp(shopPct ?? 100m) / 100m : q;
    }

    public static int ItemQuantity(StockSyncItemRow item, IReadOnlyList<BundleComponentRow> components,
        Func<Guid, Guid, decimal> shopQty)
    {
        if (item.MappingType == "Single")
        {
            if (item.ProductId is not { } p || item.UomId is not { } u || item.QuantityPerUnit is not > 0) return 0;
            return Units(shopQty(p, u), item.QuantityPerUnit.Value);
        }
        var parts = components.Where(c => !c.IsGift && c.Quantity > 0).ToList();
        if (parts.Count == 0) return 0;
        return parts.Min(c => Units(shopQty(c.ProductId, c.UomId), c.Quantity));
    }

    private static int Units(decimal available, decimal per)
    {
        if (available <= 0 || per <= 0) return 0;
        var n = Math.Floor(available / per);
        return n > int.MaxValue ? int.MaxValue : (int)n;
    }

    private static decimal Clamp(decimal pct) => Math.Min(100m, Math.Max(0m, pct));
}
