using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms;

public sealed class SkuMappingService : ISkuMappingService
{
    public const int MaxComponents = 30;
    public const string ConcurrencyMessage = "รายการนี้ถูกแก้ไขระหว่างนั้น รีเฟรชแล้วลองใหม่";
    private const int AutoMatchBatch = 500;
    private static readonly Regex SkuPattern = new(@"^[A-Za-z0-9][A-Za-z0-9\-_./+]{0,99}$", RegexOptions.Compiled);

    private readonly IOmsRepositoryFactory _repos;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<SkuMappingService> _logger;

    public SkuMappingService(IOmsRepositoryFactory repos, IChannelOrderService orders, ILogger<SkuMappingService> logger)
    {
        _repos = repos;
        _orders = orders;
        _logger = logger;
    }

    public Task<SkuItemPage> GetPageAsync(Guid tenantId, SkuItemQuery query, CancellationToken ct = default) =>
        _repos.SkuMappings(tenantId).GetPageAsync(query, ct);

    public Task<IReadOnlyDictionary<string, int>> GetCountsAsync(Guid tenantId, Guid ownerId, Guid? shopId, CancellationToken ct = default) =>
        _repos.SkuMappings(tenantId).GetCountsAsync(ownerId, shopId, ct);

    public Task<SkuItemDetail?> GetDetailAsync(Guid tenantId, Guid ownerId, Guid itemId, CancellationToken ct = default) =>
        _repos.SkuMappings(tenantId).GetDetailAsync(ownerId, itemId, ct);

    public async Task<MappingSaveResult> SaveAsync(
        Guid tenantId, Guid ownerId, Guid itemId, int version, SkuMappingInput input, Guid? userId, CancellationToken ct = default)
    {
        var mapping = await ValidateAsync(tenantId, ownerId, input, "Manual", ct);
        var repo = _repos.SkuMappings(tenantId);
        if (await repo.GetDetailAsync(ownerId, itemId, ct) is null) throw new KeyNotFoundException();
        var id = await repo.SaveMappingAsync(ownerId, itemId, version, mapping, userId, ct)
                 ?? throw new InvalidOperationException(ConcurrencyMessage);

        var (released, closed) = await ResolveWaitingAsync(tenantId, ownerId, new[] { itemId }, userId, ct);
        return new MappingSaveResult(id, released, closed);
    }

    public async Task SetIgnoredAsync(Guid tenantId, Guid ownerId, Guid itemId, int version, bool ignore, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.SkuMappings(tenantId);
        var detail = await repo.GetDetailAsync(ownerId, itemId, ct) ?? throw new KeyNotFoundException();
        if (ignore && detail.Item.WaitingOrders > 0)
            throw new InvalidOperationException($"มี {detail.Item.WaitingOrders} ออเดอร์รอสินค้านี้อยู่ จับคู่ก่อน หรือยกเลิกออเดอร์เหล่านั้น");
        if (!await repo.SetIgnoredAsync(ownerId, itemId, version, ignore, userId, ct))
            throw new InvalidOperationException(ConcurrencyMessage);
    }

    public async Task<Guid> CreateSellerSkuAsync(
        Guid tenantId, Guid ownerId, string sellerSku, string name, decimal? price, Guid? userId, CancellationToken ct = default)
    {
        sellerSku = (sellerSku ?? "").Trim();
        name = (name ?? "").Trim();
        if (!SkuPattern.IsMatch(sellerSku))
            throw new ArgumentException("SKU ใช้ได้ A-Z 0-9 และ - _ . / + ยาวไม่เกิน 100 ตัวอักษร ไม่มีเว้นวรรค", nameof(sellerSku));
        if (name.Length is 0 or > 500)
            throw new ArgumentException("ระบุชื่อสินค้า (ไม่เกิน 500 ตัวอักษร)", nameof(name));
        if (price is < 0 or > 10_000_000)
            throw new ArgumentException("ราคาไม่ถูกต้อง", nameof(price));
        // A product code / Owner SKU / barcode always resolves to the product
        // first, so a seller SKU with the same text would never be used.
        if (await _repos.Catalog(tenantId).FindOwnerProductAsync(ownerId, sellerSku, ct) is { } p)
            throw new ArgumentException($"\"{sellerSku}\" ซ้ำกับสินค้า {p.Code} อยู่แล้ว ตั้ง SKU ใหม่", nameof(sellerSku));

        var shop = await _repos.Shops(tenantId).EnsureOffPlatformShopAsync(ownerId, "MANUAL", userId, ct);
        return await _repos.SkuMappings(tenantId).CreateSellerSkuAsync(
            ownerId, shop.Id, sellerSku, name, price is null ? null : Math.Round(price.Value, 2), userId, ct);
    }

    public async Task<AutoMatchResult> AutoMatchAsync(Guid tenantId, Guid ownerId, Guid? shopId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.SkuMappings(tenantId);
        var catalog = _repos.Catalog(tenantId);
        var items = await repo.GetUnmappedAsync(ownerId, shopId, AutoMatchBatch, ct);
        var matched = new List<Guid>();
        var skipped = 0;
        foreach (var item in items)
        {
            var hit = string.IsNullOrWhiteSpace(item.SellerSku) ? null : await catalog.FindOwnerProductAsync(ownerId, item.SellerSku, ct);
            if (hit is null) { skipped++; continue; }
            var mapping = new NewSkuMapping("Single", hit.ProductId, hit.BaseUomId, 1m, Array.Empty<NewSkuComponent>(), "AutoSku");
            if (await repo.SaveMappingAsync(ownerId, item.Id, item.Version, mapping, userId, ct) is null) { skipped++; continue; }
            matched.Add(item.Id);
        }
        var (released, _) = await ResolveWaitingAsync(tenantId, ownerId, matched, userId, ct);
        return new AutoMatchResult(matched.Count, skipped, released);
    }

    // Orders held only on UnmappedSku whose lines now all map go back to Received.
    private async Task<(int Released, int HoldsClosed)> ResolveWaitingAsync(
        Guid tenantId, Guid ownerId, IReadOnlyCollection<Guid> itemIds, Guid? userId, CancellationToken ct)
    {
        if (itemIds.Count == 0) return (0, 0);
        var repo = _repos.SkuMappings(tenantId);
        int released = 0, closed = 0;
        foreach (var chunk in itemIds.Chunk(500))
        {
            foreach (var o in await repo.GetWaitingOrdersAsync(ownerId, chunk, ct))
            {
                try
                {
                    switch (await repo.ResolveUnmappedHoldAsync(ownerId, o.OrderId, o.Version, userId, ct))
                    {
                        case UnmappedHoldOutcome.Released: released++; break;
                        case UnmappedHoldOutcome.HoldClosed: closed++; break;
                    }
                }
                catch (Exception ex)
                {
                    // The mapping is saved; a failed order stays OnHold and is
                    // picked up again by the next save or a manual release.
                    _logger.LogWarning(ex, "Resolving UnmappedSku hold failed for order {OrderId}", o.OrderId);
                }
            }
        }
        if (released + closed > 0) _orders.InvalidateCounts(tenantId, ownerId);
        return (released, closed);
    }

    private async Task<NewSkuMapping> ValidateAsync(Guid tenantId, Guid ownerId, SkuMappingInput input, string matchMethod, CancellationToken ct)
    {
        var catalog = _repos.Catalog(tenantId);
        async Task CheckUomAsync(Guid productId, Guid uomId, string what)
        {
            var uoms = await catalog.GetProductUomsAsync(ownerId, productId, ct);
            if (uoms.Count == 0) throw new ArgumentException($"{what}: ไม่ใช่สินค้าของเจ้าของสินค้านี้");
            if (uoms.All(u => u.UomId != uomId)) throw new ArgumentException($"{what}: หน่วยนี้ใช้กับสินค้านี้ไม่ได้");
        }

        switch (input.MappingType)
        {
            case "Single":
                if (input.ProductId is not { } pid || pid == Guid.Empty || input.UomId is not { } uid || uid == Guid.Empty)
                    throw new ArgumentException("เลือกสินค้าและหน่วย");
                if (input.QuantityPerUnit is not { } q || q <= 0 || q > 100_000)
                    throw new ArgumentException("จำนวนต่อ 1 ชิ้นที่ขายต้องมากกว่า 0");
                await CheckUomAsync(pid, uid, "สินค้า");
                return new NewSkuMapping("Single", pid, uid, q, Array.Empty<NewSkuComponent>(), matchMethod);

            case "Bundle":
                var comps = input.Components ?? Array.Empty<SkuComponentInput>();
                if (comps.Count == 0) throw new ArgumentException("ชุดสินค้าต้องมีอย่างน้อย 1 รายการ");
                if (comps.Count > MaxComponents) throw new ArgumentException($"ชุดสินค้ามีได้ไม่เกิน {MaxComponents} รายการ");
                if (comps.All(c => c.IsGift)) throw new ArgumentException("ชุดสินค้าต้องมีสินค้าหลักอย่างน้อย 1 รายการ (ไม่ใช่ของแถมทั้งหมด)");
                if (comps.GroupBy(c => (c.ProductId, c.UomId)).Any(g => g.Count() > 1))
                    throw new ArgumentException("มีสินค้าและหน่วยซ้ำกันในชุด รวมเป็นรายการเดียว");
                for (var i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c.ProductId == Guid.Empty || c.UomId == Guid.Empty) throw new ArgumentException($"รายการที่ {i + 1}: เลือกสินค้าและหน่วย");
                    if (c.Quantity <= 0 || c.Quantity > 100_000) throw new ArgumentException($"รายการที่ {i + 1}: จำนวนต้องมากกว่า 0");
                    await CheckUomAsync(c.ProductId, c.UomId, $"รายการที่ {i + 1}");
                }
                return new NewSkuMapping("Bundle", null, null, null,
                    comps.Select(c => new NewSkuComponent(c.ProductId, c.UomId, c.Quantity, c.IsGift)).ToList(), matchMethod);

            default:
                throw new ArgumentException("ประเภทการจับคู่ไม่ถูกต้อง");
        }
    }
}
