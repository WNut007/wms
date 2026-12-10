using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms;

// SKU mapping: what one unit sold on a channel item means in the warehouse.
// Single = N of one product + UOM; Bundle = a list of components (gifts too).
// Saving a mapping also frees orders that were held only because the item
// had no mapping.
public interface ISkuMappingService
{
    Task<SkuItemPage> GetPageAsync(Guid tenantId, SkuItemQuery query, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, int>> GetCountsAsync(Guid tenantId, Guid ownerId, Guid? shopId, CancellationToken ct = default);
    Task<SkuItemDetail?> GetDetailAsync(Guid tenantId, Guid ownerId, Guid itemId, CancellationToken ct = default);

    Task<MappingSaveResult> SaveAsync(Guid tenantId, Guid ownerId, Guid itemId, int version, SkuMappingInput input, Guid? userId, CancellationToken ct = default);
    Task SetIgnoredAsync(Guid tenantId, Guid ownerId, Guid itemId, int version, bool ignore, Guid? userId, CancellationToken ct = default);

    // New pack / bundle SKU the Owner sells off-platform (order form, Excel import).
    Task<Guid> CreateSellerSkuAsync(Guid tenantId, Guid ownerId, string sellerSku, string name, decimal? price, Guid? userId, CancellationToken ct = default);

    // Unmapped items whose seller SKU is exactly one of the Owner's product codes /
    // Owner SKUs / barcodes → Single, base UOM, qty 1, MatchMethod AutoSku.
    Task<AutoMatchResult> AutoMatchAsync(Guid tenantId, Guid ownerId, Guid? shopId, Guid? userId, CancellationToken ct = default);
}

public sealed record SkuComponentInput(Guid ProductId, Guid UomId, decimal Quantity, bool IsGift);

public sealed record SkuMappingInput(
    string MappingType,
    Guid? ProductId,
    Guid? UomId,
    decimal? QuantityPerUnit,
    IReadOnlyList<SkuComponentInput> Components);

// OrdersReleased: OnHold → Received. HoldsClosed: UnmappedSku hold closed but
// the order still has another open hold.
public sealed record MappingSaveResult(Guid MappingId, int OrdersReleased, int HoldsClosed);

public sealed record AutoMatchResult(int Matched, int Skipped, int OrdersReleased);
