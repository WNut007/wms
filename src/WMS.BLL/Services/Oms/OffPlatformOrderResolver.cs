using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.BLL.Services.Oms;

// Turns a validated request into rows ready to insert: products resolved
// against the Owner's catalogue only, UOM + price picked, address resolved
// against master.Geo*. Shared by the order form and the Excel import, so both
// reach the same verdict on the same data. Lookups are memoised per instance
// (one Excel file asks for the same SKU many times).
public sealed class OffPlatformOrderResolver
{
    private readonly IOmsCatalogRepository _catalog;
    private readonly IGeoRepository _geo;
    private readonly ISkuMappingRepository? _skus;
    private readonly Dictionary<string, SellerSkuHit?> _sellerSkus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OwnerProductHit?> _products = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, IReadOnlyList<ProductUomOption>> _uoms = new();
    private readonly Dictionary<string, IReadOnlyList<GeoPostalMatch>> _postal = new();

    // skus: Owner-defined seller SKUs (packs / bundles) accepted besides product
    // codes. A product code, Owner SKU or barcode always wins over a seller SKU.
    public OffPlatformOrderResolver(IOmsCatalogRepository catalog, IGeoRepository geo, ISkuMappingRepository? skus = null)
    {
        _catalog = catalog;
        _geo = geo;
        _skus = skus;
    }

    public sealed class Resolved
    {
        public ChannelOrder Order { get; } = new();
        public List<NewChannelOrderLine> Lines { get; } = new();
        public List<NewChannelOrderHold> Holds { get; } = new();
        public List<OrderProblem> Problems { get; } = new();
        public bool HasErrors => Problems.Any(p => !p.IsWarning);
    }

    // strictAddress: the form must pick an exact sub-district; an import row
    // whose sub-district can't be matched becomes an OnHold order instead.
    public async Task<Resolved> ResolveAsync(OffPlatformOrderRequest r, bool strictAddress, CancellationToken ct)
    {
        var res = new Resolved();
        res.Problems.AddRange(OffPlatformOrderValidator.Validate(r, phoneRequired: strictAddress));
        if (res.HasErrors) return res;

        await ResolveLinesAsync(r, res, ct);
        await ResolveAddressAsync(r, res, strictAddress, ct);
        if (res.HasErrors) return res;

        var o = res.Order;
        var (subtotal, total, cod) = OffPlatformOrderValidator.Totals(
            res.Lines.Select(l => (l.Quantity, l.UnitPrice, l.LineDiscount)), r.ShippingFee, r.OrderDiscount, r.PaymentMethod);
        if (r.PaymentMethod == "COD" && total <= 0)
        {
            res.Problems.Add(new("PaymentMethod", "เก็บเงินปลายทางต้องมียอดมากกว่า 0"));
            return res;
        }

        o.OwnerId = r.OwnerId;
        o.OrderedAt = r.OrderedAt;
        o.PaidAt = r.PaymentMethod == "Prepaid" ? r.OrderedAt : null;
        o.ShipByDeadline = r.ShipByDeadline;
        o.PaymentMethod = r.PaymentMethod;
        o.PaymentStatus = r.PaymentMethod == "Transfer" ? "AwaitingSlip" : "NotRequired";
        o.CodAmount = cod;
        o.ItemsSubtotal = subtotal;
        o.ShippingFeeBuyer = r.ShippingFee;
        o.SellerDiscount = r.OrderDiscount;
        o.TotalAmount = total;
        o.DeliveryMethod = r.DeliveryMethod;
        o.RecipientName = r.RecipientName.Trim();
        var phone = OffPlatformOrderValidator.NormalisePhone(r.RecipientPhone);
        o.RecipientPhone = phone.Length == 0 ? null : phone;
        o.AddressLine = r.AddressLine.Trim();
        o.SellerNote = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim();
        // Bank transfer: the order waits for its slip. The hold closes when the slip is verified
        // (by the rules, or by a person on /Oms/Verify).
        if (r.PaymentMethod == "Transfer")
            res.Holds.Add(new NewChannelOrderHold("PaymentUnverified", "รอสลิปโอนเงิน"));
        o.Status = res.Holds.Count > 0 ? ChannelOrderStatus.OnHold : ChannelOrderStatus.Received;
        return res;
    }

    private async Task ResolveLinesAsync(OffPlatformOrderRequest r, Resolved res, CancellationToken ct)
    {
        await PrefetchAsync(r, ct);
        var lineNoOf = new Dictionary<int, int>();   // request index -> resolved line number (kit components point at their kit)
        for (var i = 0; i < r.Lines.Count; i++)
        {
            var l = r.Lines[i];
            lineNoOf[i] = res.Lines.Count + 1;
            var code = (l.ProductCode ?? "").Trim();
            var hit = code.Length == 0 ? null : await FindProductAsync(r.OwnerId, code, ct);
            if (hit is null && l.ProductId is null && code.Length > 0 && await FindSellerSkuAsync(r.OwnerId, code, ct) is { } sku)
            {
                var skuPrice = l.UnitPrice ?? sku.Price;
                if (skuPrice is null)
                    res.Problems.Add(new("UnitPrice", $"SKU {sku.SellerSku} ไม่มีราคาตั้งต้น ใช้ราคา 0", IsWarning: true, LineIndex: i));
                res.Lines.Add(new NewChannelOrderLine(
                    res.Lines.Count + 1, Guid.Empty, sku.SellerSku, sku.ItemName, Guid.Empty, "",
                    l.Quantity, Math.Round(skuPrice ?? 0m, 2, MidpointRounding.AwayFromZero), l.LineDiscount,
                    sku.ItemId, sku.MappingId));
                continue;
            }
            if (hit is null || (l.ProductId is { } pid && pid != hit.ProductId))
            {
                res.Problems.Add(new("Product", $"ไม่พบสินค้า \"{code}\" ของเจ้าของสินค้านี้", LineIndex: i));
                continue;
            }

            var uoms = await GetUomsAsync(r.OwnerId, hit.ProductId, ct);
            var uom = l.UomId is { } uid ? uoms.FirstOrDefault(u => u.UomId == uid)
                : !string.IsNullOrWhiteSpace(l.UomCode) ? uoms.FirstOrDefault(u => string.Equals(u.Code, l.UomCode.Trim(), StringComparison.OrdinalIgnoreCase))
                : uoms.FirstOrDefault(u => u.IsBase);
            if (uom is null)
            {
                res.Problems.Add(new("Uom", $"หน่วย \"{l.UomCode}\" ใช้กับสินค้า {hit.Code} ไม่ได้", LineIndex: i));
                continue;
            }

            var price = l.UnitPrice ?? uom.Price ?? (hit.DefaultPrice is { } dp ? dp * uom.Factor : null);
            if (price is null)
                res.Problems.Add(new("UnitPrice", $"สินค้า {hit.Code} ไม่มีราคาตั้งต้น ใช้ราคา 0", IsWarning: true, LineIndex: i));

            res.Lines.Add(new NewChannelOrderLine(
                res.Lines.Count + 1, hit.ProductId, hit.Code, hit.Name, uom.UomId, uom.Code,
                l.Quantity, Math.Round(price ?? 0m, 2, MidpointRounding.AwayFromZero), l.LineDiscount,
                WeightKg: l.LineKind != "Kit" && uom.WeightKg is { } kg ? Math.Round(kg * l.Quantity, 3, MidpointRounding.AwayFromZero) : null,
                LotCriteria: l.LineKind == "Kit" ? null : WMS.Common.Inventory.LotCriteria.ToJson(WMS.Common.Inventory.LotCriteria.Parse(l.LotCriteria)),
                LineKind: l.LineKind is "Kit" or "Component" ? l.LineKind : "Item",
                ParentLineNumber: l.LineKind == "Component" && l.ParentIndex is { } pi && lineNoOf.TryGetValue(pi, out var pn) ? pn : null,
                BomId: l.LineKind is "Kit" or "Component" ? l.BomId : null,
                QtyPerKit: l.LineKind == "Component" ? l.QtyPerKit : null,
                PriceShare: l.LineKind == "Component" ? l.PriceShare : null));
            if (l.LineKind == "Component" && res.Lines[^1].ParentLineNumber is null)
                res.Problems.Add(new("Product", $"ชิ้นส่วน {hit.Code} ไม่มีบรรทัดชุด", LineIndex: i));
        }
    }

    private async Task ResolveAddressAsync(OffPlatformOrderRequest r, Resolved res, bool strict, CancellationToken ct)
    {
        var postal = r.PostalCode.Trim();
        var o = res.Order;
        o.PostalCode = postal;
        var matches = await FindPostalAsync(postal, ct);
        if (matches.Count == 0)
        {
            res.Problems.Add(new("PostalCode", $"ไม่พบรหัสไปรษณีย์ {postal}"));
            return;
        }

        GeoPostalMatch? pick = r.SubDistrictId is { } sid ? matches.FirstOrDefault(m => m.SubDistrictId == sid)
            : !string.IsNullOrWhiteSpace(r.SubDistrictName) ? MatchByName(matches, r.SubDistrictName)
            : matches.Count == 1 ? matches[0] : null;

        if (pick is not null)
        {
            o.SubDistrictId = pick.SubDistrictId; o.DistrictId = pick.DistrictId; o.ProvinceId = pick.ProvinceId;
            o.SubDistrict = pick.SubDistrictTh; o.District = pick.DistrictTh; o.Province = pick.ProvinceTh;
            o.AddressQuality = "Structured";
            return;
        }

        var reason = r.SubDistrictId is not null || !string.IsNullOrWhiteSpace(r.SubDistrictName)
            ? $"ตำบล \"{r.SubDistrictName}\" ไม่อยู่ในรหัสไปรษณีย์ {postal}"
            : $"รหัส {postal} มี {matches.Count} ตำบล เลือกตำบล";
        if (strict)
        {
            res.Problems.Add(new("SubDistrictId", reason));
            return;
        }

        // Keep what the postal code alone tells us; a person picks the sub-district.
        if (matches.Select(m => m.DistrictId).Distinct().Count() == 1) { o.DistrictId = matches[0].DistrictId; o.District = matches[0].DistrictTh; }
        if (matches.Select(m => m.ProvinceId).Distinct().Count() == 1) { o.ProvinceId = matches[0].ProvinceId; o.Province = matches[0].ProvinceTh; }
        o.SubDistrict = string.IsNullOrWhiteSpace(r.SubDistrictName) ? null : r.SubDistrictName.Trim();
        o.AddressQuality = "Raw";
        res.Holds.Add(new NewChannelOrderHold("InvalidAddress", reason));
        res.Problems.Add(new("SubDistrictId", reason + " · ออเดอร์จะถูกพักไว้", IsWarning: true));
    }

    internal static GeoPostalMatch? MatchByName(IReadOnlyList<GeoPostalMatch> matches, string name)
    {
        var n = StripPrefix(name);
        var found = matches.Where(m => StripPrefix(m.SubDistrictTh) == n
            || string.Equals(m.SubDistrictEn, n, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private static string StripPrefix(string s)
    {
        s = s.Trim();
        foreach (var p in new[] { "ตำบล", "แขวง", "ต.", "ต " })
            if (s.StartsWith(p, StringComparison.Ordinal)) return s[p.Length..].Trim();
        return s;
    }

    // Two queries for the whole request (products by code, then their units) instead of
    // two per line. Anything not found here falls back to the one-by-one lookups below.
    private async Task PrefetchAsync(OffPlatformOrderRequest r, CancellationToken ct)
    {
        var codes = r.Lines.Select(l => (l.ProductCode ?? "").Trim())
            .Where(c => c.Length > 0 && !_products.ContainsKey(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codes.Count < 2) return;
        foreach (var h in await _catalog.FindOwnerProductsAsync(r.OwnerId, codes, ct) ?? Array.Empty<OwnerProductKeyHit>())
            _products[h.Key] = h.ToHit();
        var ids = _products.Values.Where(h => h is not null).Select(h => h!.ProductId)
            .Where(id => !_uoms.ContainsKey(id)).Distinct().ToList();
        if (ids.Count == 0) return;
        var uoms = await _catalog.GetProductUomsAsync(r.OwnerId, ids, ct) ?? Array.Empty<ProductUomOption>();
        foreach (var g in uoms.GroupBy(u => u.ProductId))
            _uoms[g.Key] = g.ToList();
    }

    private async Task<OwnerProductHit?> FindProductAsync(Guid ownerId, string code, CancellationToken ct)
    {
        if (!_products.TryGetValue(code, out var hit))
            _products[code] = hit = await _catalog.FindOwnerProductAsync(ownerId, code, ct);
        return hit;
    }

    private async Task<SellerSkuHit?> FindSellerSkuAsync(Guid ownerId, string code, CancellationToken ct)
    {
        if (_skus is null) return null;
        if (!_sellerSkus.TryGetValue(code, out var hit))
            _sellerSkus[code] = hit = await _skus.FindSellerSkuAsync(ownerId, code, ct);
        return hit;
    }

    private async Task<IReadOnlyList<ProductUomOption>> GetUomsAsync(Guid ownerId, Guid productId, CancellationToken ct)
    {
        if (!_uoms.TryGetValue(productId, out var list))
            _uoms[productId] = list = await _catalog.GetProductUomsAsync(ownerId, productId, ct);
        return list;
    }

    private async Task<IReadOnlyList<GeoPostalMatch>> FindPostalAsync(string postal, CancellationToken ct)
    {
        if (!_postal.TryGetValue(postal, out var list))
            _postal[postal] = list = await _geo.FindByPostalCodeAsync(postal, ct);
        return list;
    }
}
