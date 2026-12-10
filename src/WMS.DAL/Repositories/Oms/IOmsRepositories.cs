using WMS.DAL.Common;
using WMS.Domain.Entities.Oms;

namespace WMS.DAL.Repositories.Oms;

// OMS repositories. Every factory binds to one tenant DB (tenant = the 3PL
// operator); every method that reads or writes business rows takes the OwnerId
// and filters by it, so a caller cannot read another Owner's orders by Id.

public interface IOmsLookupRepository
{
    Task<IReadOnlyList<LookupItem>> GetActiveOwnersAsync(CancellationToken ct = default);
    Task<LookupItem?> GetOwnerAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<ShopOption>> GetShopsAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<LookupItem>> GetChannelsAsync(CancellationToken ct = default);
}

public interface IShopRepository
{
    Task<Shop?> GetAsync(Guid ownerId, Guid shopId, CancellationToken ct = default);

    // The Owner's shop on an off-platform channel (MANUAL or IMPORT). Created
    // Active on first use: ShopCode = {MN|IM}-{OwnerCode}.
    Task<Shop> EnsureOffPlatformShopAsync(Guid ownerId, string channelCode, Guid? userId, CancellationToken ct = default);

    // Part C3a: the shop's placeholder customer (header CustomerId for sales orders
    // created from this shop), created on first call. Returns its id.
    Task<Guid> EnsureDefaultCustomerAsync(Guid ownerId, Guid shopId, Guid? userId, CancellationToken ct = default);
}

public interface IChannelOrderRepository
{
    Task<ChannelOrderPage> GetPageAsync(ChannelOrderQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<StatusCount>> GetStatusCountsAsync(Guid ownerId, CancellationToken ct = default);
    Task<ChannelOrderDetail?> GetDetailAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);

    // Inserts header + lines (+ shop items / SKU mappings for new product+UOM pairs)
    // + holds + the first status-history row in one transaction. When
    // order.ExternalOrderId is empty a number {prefix}-{yyMM}-{00000} is assigned
    // under a range lock. Returns the order number.
    Task<string> CreateAsync(
        ChannelOrder order,
        IReadOnlyList<NewChannelOrderLine> lines,
        IReadOnlyList<NewChannelOrderHold> holds,
        string numberPrefix,
        Guid? userId,
        CancellationToken ct = default);

    Task<IReadOnlySet<string>> GetExistingExternalIdsAsync(
        Guid ownerId, Guid shopId, IReadOnlyCollection<string> externalOrderIds, CancellationToken ct = default);

    // Excel update mode: ExternalOrderId → Status across all of the Owner's shops.
    Task<IReadOnlyDictionary<string, string>> GetStatusByExternalIdsAsync(
        Guid ownerId, IReadOnlyCollection<string> externalOrderIds, CancellationToken ct = default);

    // Atomic status flip guarded by fromStatus + Version; writes a history row.
    // Returns false when the row moved meanwhile (another user, another tab).
    Task<bool> ChangeStatusAsync(
        Guid ownerId, Guid orderId, string fromStatus, string toStatus, int expectedVersion,
        string source, string? note, Guid? userId, CancellationToken ct = default);

    Task<Guid> AddHoldAsync(Guid ownerId, Guid orderId, string reasonCode, string? detail, Guid? userId, CancellationToken ct = default);
    Task<int> CloseOpenHoldsAsync(Guid ownerId, Guid orderId, string status, string resolutionAction, Guid? userId, CancellationToken ct = default);
    Task<bool> SetCancelInfoAsync(Guid ownerId, Guid orderId, string reason, string cancelledBy, CancellationToken ct = default);

    // Excel update mode: only non-null fields are written. Matches by
    // (OwnerId, ExternalOrderId); returns false when no such order.
    Task<bool> UpdateFieldsAsync(Guid ownerId, OrderUpdateFields fields, Guid? userId, CancellationToken ct = default);
}

public interface IGeoRepository
{
    Task<IReadOnlyList<GeoPostalMatch>> FindByPostalCodeAsync(string postalCode, CancellationToken ct = default);
    Task<GeoPostalMatch?> GetBySubDistrictAsync(string postalCode, Guid subDistrictId, CancellationToken ct = default);
}

public interface IOmsCatalogRepository
{
    // Multi-column search limited to the Owner's active products: prefix on
    // product code, owner SKU and barcode, contains on name. Top N.
    Task<IReadOnlyList<OwnerProductHit>> SearchOwnerProductsAsync(Guid ownerId, string term, int top, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUomOption>> GetProductUomsAsync(Guid ownerId, Guid productId, CancellationToken ct = default);
    // Exact match on product code, owner SKU or barcode (Excel import).
    Task<OwnerProductHit?> FindOwnerProductAsync(Guid ownerId, string codeOrSku, CancellationToken ct = default);
}

public interface IBulkJobRepository
{
    Task CreateAsync(BulkJob job, Guid? userId, CancellationToken ct = default);
    Task<BulkJob?> GetAsync(Guid jobId, CancellationToken ct = default);
    Task<IReadOnlyList<BulkJob>> GetRecentAsync(Guid? ownerId, int top, CancellationToken ct = default);
    Task SaveValidationAsync(Guid jobId, int total, int ok, int warnings, int errors, IReadOnlyList<BulkJobRow> rows, string? errorFileUrl, CancellationToken ct = default);
    Task<IReadOnlyList<BulkJobRowView>> GetRowsAsync(Guid jobId, int top, CancellationToken ct = default);
    Task<bool> SetStatusAsync(Guid jobId, string fromStatus, string toStatus, Guid? userId, CancellationToken ct = default);
    // Validated → Applying, recording the user's choice for bad rows. False when not Validated.
    Task<bool> StartApplyAsync(Guid jobId, string onError, Guid? userId, CancellationToken ct = default);
    Task FinishAsync(Guid jobId, string status, int appliedRows, CancellationToken ct = default);
}

// Routing channel orders into WMS (oms.FulfillmentOrders). Writes need an
// ambient TransactionScope: they run together with the WMS sales order create.
public interface IFulfillmentRepository
{
    Task<RoutingOrderRow?> GetRoutingOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<RoutingLineRow>> GetRoutingLinesAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    // Warehouse ids in routing priority order.
    Task<IReadOnlyList<Guid>> GetCandidateWarehousesAsync(Guid ownerId, Guid shopId, CancellationToken ct = default);
    // Free quantity per (warehouse, product, UOM) for this Owner.
    Task<IReadOnlyList<WarehouseQtyRow>> GetFreeStockAsync(
        Guid ownerId, IReadOnlyCollection<Guid> warehouseIds, IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
    Task AcquireRoutingLockAsync(Guid ownerId, CancellationToken ct = default);
    Task<(Guid Id, string Number)> CreateAsync(
        Guid ownerId, Guid channelOrderId, Guid warehouseId, string deliveryMethod, decimal codAmount,
        string routingStrategy, IReadOnlyList<NewFulfillmentLine> lines, Guid? userId, CancellationToken ct = default);
    Task<bool> LinkSalesOrderAsync(
        Guid ownerId, Guid fulfillmentOrderId, Guid salesOrderId, DateTime? shipByDeadline, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<FulfillmentOrderView>> GetByChannelOrderAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default);
    // Tenant-wide: fulfilment orders follow their sales order, channel orders
    // follow their fulfilment orders. Returns channel orders moved.
    Task<int> SyncFromWmsAsync(CancellationToken ct = default);
}

// Channel item → warehouse product mapping (single or bundle), effective-dated.
public interface ISkuMappingRepository
{
    Task<SkuItemPage> GetPageAsync(SkuItemQuery query, CancellationToken ct = default);
    // Unmapped (incl. Suggested) / Mapped / Ignored / all.
    Task<IReadOnlyDictionary<string, int>> GetCountsAsync(Guid ownerId, Guid? shopId, CancellationToken ct = default);
    Task<SkuItemDetail?> GetDetailAsync(Guid ownerId, Guid itemId, CancellationToken ct = default);
    // Closes the current mapping and inserts the new one. Null when the item's Version moved.
    Task<Guid?> SaveMappingAsync(Guid ownerId, Guid itemId, int expectedVersion, NewSkuMapping mapping, Guid? userId, CancellationToken ct = default);
    Task<bool> SetIgnoredAsync(Guid ownerId, Guid itemId, int expectedVersion, bool ignore, Guid? userId, CancellationToken ct = default);
    // New Owner-defined SKU on an off-platform shop, Unmapped. Throws when the SKU exists.
    Task<Guid> CreateSellerSkuAsync(Guid ownerId, Guid shopId, string sellerSku, string name, decimal? price, Guid? userId, CancellationToken ct = default);
    Task<SellerSkuHit?> FindSellerSkuAsync(Guid ownerId, string sellerSku, CancellationToken ct = default);
    Task<IReadOnlyList<SellerSkuHit>> SearchSellerSkusAsync(Guid ownerId, string term, int top, CancellationToken ct = default);
    Task<IReadOnlyList<UnmappedItemRow>> GetUnmappedAsync(Guid ownerId, Guid? shopId, int top, CancellationToken ct = default);
    // OnHold orders with an open UnmappedSku hold and a line on one of these items.
    Task<IReadOnlyList<WaitingOrderRow>> GetWaitingOrdersAsync(Guid ownerId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default);
    // When every line now maps: pin mappings on the lines, close the UnmappedSku
    // hold, and if no hold is left move OnHold → Received.
    Task<UnmappedHoldOutcome> ResolveUnmappedHoldAsync(Guid ownerId, Guid orderId, int expectedVersion, Guid? userId, CancellationToken ct = default);
}

public interface IOmsRepositoryFactory
{
    ISkuMappingRepository SkuMappings(Guid tenantId);
    IFulfillmentRepository Fulfillment(Guid tenantId);
    IOmsLookupRepository Lookups(Guid tenantId);
    IShopRepository Shops(Guid tenantId);
    IChannelOrderRepository Orders(Guid tenantId);
    IGeoRepository Geo(Guid tenantId);
    IOmsCatalogRepository Catalog(Guid tenantId);
    IBulkJobRepository BulkJobs(Guid tenantId);
}
