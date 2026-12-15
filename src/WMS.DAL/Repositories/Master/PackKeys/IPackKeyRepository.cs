using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Master.PackKeys;

public interface IPackKeyRepository
{
    Task<PagedResult<PackKeyListRow>> GetPagedAsync(PackKeyFilter filter, CancellationToken ct = default);
    Task<PackKeyDetail?> GetByIdAsync(Guid id, CancellationToken ct = default);
    // Pack Key picker on the SKU form: shared keys + this Storer's, active only.
    Task<IReadOnlyList<PackKeyPickItem>> GetPickerAsync(Guid? ownerId, CancellationToken ct = default);
    // Creates or updates the header and replaces the levels. Refuses (InvalidOperationException)
    // to change the base unit, or to change / drop a unit that open documents still use.
    Task<Guid> SaveAsync(PackKeySave save, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUnitRow>> GetProductUnitsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
    Task<IReadOnlyList<ProductBarcodeRow>> GetBarcodesAsync(Guid productId, CancellationToken ct = default);
    // Replaces the product's barcodes. One primary at most; Barcode is globally unique
    // (a clash throws InvalidOperationException naming the SKU that has it).
    Task ReplaceBarcodesAsync(Guid productId, IReadOnlyList<ProductBarcodeRow> barcodes, Guid? userId, CancellationToken ct = default);
}

public interface IPackKeyRepositoryFactory
{
    IPackKeyRepository For(Guid tenantId);
}
