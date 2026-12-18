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

    // Login "choose owner" step: active owners with their shop count, channel names and
    // orders that still need someone (Received / OnHold / CancelRequested / ReturnRequested).
    Task<IReadOnlyList<OwnerPickerRow>> GetOwnerPickerAsync(CancellationToken ct = default);
}

public sealed class OwnerPickerRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerType { get; set; } = "";
    public int ShopCount { get; set; }
    public string? Channels { get; set; }
    public int PendingOrders { get; set; }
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
    // Batch forms for saving an order in one go: exact matches by key, and the sell units of many products.
    Task<IReadOnlyList<OwnerProductKeyHit>> FindOwnerProductsAsync(Guid ownerId, IReadOnlyCollection<string> codes, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUomOption>> GetProductUomsAsync(Guid ownerId, IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
    // Every active product of the Owner with its units, capped at maxProducts (Complete = false when cut).
    Task<OwnerCatalog> GetOwnerCatalogAsync(Guid ownerId, int maxProducts, CancellationToken ct = default);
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
    // externalOnly: only warehouses run by an active external WMS connection (tenant without our WMS).
    Task<IReadOnlyList<Guid>> GetCandidateWarehousesAsync(Guid ownerId, Guid shopId, CancellationToken ct = default, bool externalOnly = false);
    // Free quantity per (warehouse, product, UOM) for this Owner.
    Task<IReadOnlyList<WarehouseQtyRow>> GetFreeStockAsync(
        Guid ownerId, IReadOnlyCollection<Guid> warehouseIds, IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
    // Free quantity per (warehouse, UOM) of one product counting only stock whose lot matches the
    // order line Lot criteria (normalized JSON); allocatable lots only, minus open demand with the same criteria.
    Task<IReadOnlyList<WarehouseQtyRow>> GetLotFreeStockAsync(
        Guid ownerId, IReadOnlyCollection<Guid> warehouseIds, Guid productId, string lotCriteria, CancellationToken ct = default);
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

// integration.* + platform shops / orders / parcels for the Shopee, Lazada and
// TikTok connectors. UI calls pass the Owner; background workers run per
// tenant and key on ShopId (the worker owns the whole tenant database).
public interface IIntegrationRepository
{
    // developer apps
    Task<IReadOnlyList<PlatformAppRow>> GetAppsAsync(CancellationToken ct = default);
    Task<PlatformAppRow?> GetActiveAppAsync(string channelCode, CancellationToken ct = default);
    Task SaveAppAsync(PlatformAppSave save, Guid? userId, CancellationToken ct = default);

    // shops + credentials
    Task<IReadOnlyList<PlatformShopRow>> GetPlatformShopsAsync(Guid? ownerId, CancellationToken ct = default);
    Task<PlatformShopRow?> GetPlatformShopAsync(Guid shopId, CancellationToken ct = default);
    Task<PlatformShopRow?> FindShopByExternalIdAsync(string channelCode, string externalShopId, CancellationToken ct = default);
    // Creates (or re-activates) the Owner's shop for this platform shop id and stores its tokens.
    // Throws InvalidOperationException when another Owner already has this platform shop.
    Task<Guid> UpsertConnectedShopAsync(Guid ownerId, string channelCode, string externalShopId, string shopName,
        ShopTokens tokens, Guid? userId, CancellationToken ct = default);
    Task<bool> SetShopStatusAsync(Guid ownerId, Guid shopId, IReadOnlyCollection<string> fromStatuses, string toStatus,
        Guid? userId, CancellationToken ct = default);
    Task<ShopCredentialRow?> GetCredentialAsync(Guid shopId, CancellationToken ct = default);
    // Disconnect: tokens are wiped, not kept around.
    Task ClearCredentialAsync(Guid shopId, CancellationToken ct = default);
    Task SaveRefreshedTokensAsync(Guid shopId, ShopTokens tokens, CancellationToken ct = default);
    // RefreshFailed; after `reauthAfter` failures (or revoked) the shop moves to ReauthRequired.
    Task MarkRefreshFailedAsync(Guid shopId, string error, bool revoked, int reauthAfter, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetShopsNeedingRefreshAsync(DateTime expiringBefore, CancellationToken ct = default);
    Task<IReadOnlyList<PlatformShopRow>> GetShopsToPollAsync(DateTime lastRunBefore, CancellationToken ct = default);
    Task TouchShopAsync(Guid shopId, bool orderSynced, bool orderReceived, CancellationToken ct = default);

    // inbox
    // Null when the dedup key is already there (webhook + polling duplicates are harmless).
    Task<long?> InsertInboundAsync(NewInboundMessage message, CancellationToken ct = default);
    Task<IReadOnlyList<InboundMessageRow>> ClaimInboundAsync(int top, CancellationToken ct = default);
    Task CompleteInboundAsync(long id, string status, string? note, CancellationToken ct = default);
    Task FailInboundAsync(long id, string error, DateTime? nextAttemptAt, CancellationToken ct = default);
    // Inbox rows stuck in Processing (worker died) go back to Pending.
    Task<int> RequeueStuckAsync(DateTime claimedBefore, CancellationToken ct = default);

    // polling cursors
    Task<SyncCursorRow?> GetCursorAsync(Guid shopId, string resource, CancellationToken ct = default);
    Task SaveCursorAsync(Guid shopId, string resource, string? cursorValue, DateTime? windowFrom, DateTime? windowTo,
        string status, string? error, CancellationToken ct = default);

    // outbound jobs
    Task<bool> EnqueueJobAsync(NewOutboundJob job, CancellationToken ct = default);
    // jobTypes: only these types (null = any).
    Task<IReadOnlyList<OutboundJobRow>> ClaimJobsAsync(int top, string worker, CancellationToken ct = default, IReadOnlyCollection<string>? jobTypes = null);
    Task CompleteJobAsync(long id, CancellationToken ct = default);
    // kind: Transient (retry at nextAttemptAt until MaxAttempts) / Permanent (dead letter).
    Task FailJobAsync(long id, string kind, string error, DateTime? nextAttemptAt, CancellationToken ct = default);
    Task<int> EnqueueLabelJobsAsync(CancellationToken ct = default);
    Task<int> EnqueueShipConfirmJobsAsync(CancellationToken ct = default);
    Task<int> RequeueStuckJobsAsync(DateTime lockedBefore, CancellationToken ct = default);

    Task LogCallsAsync(IReadOnlyCollection<ApiCallLogEntry> calls, CancellationToken ct = default);

    // platform orders
    Task<PlatformItemLink> EnsurePlatformItemAsync(Guid shopId, PlatformItemUpsert item, CancellationToken ct = default);
    Task<ExistingPlatformOrder?> FindPlatformOrderAsync(Guid shopId, string externalOrderId, CancellationToken ct = default);
    Task CreatePlatformOrderAsync(NewPlatformOrder order, IReadOnlyList<NewPlatformOrderLine> lines,
        IReadOnlyList<NewChannelOrderHold> holds, CancellationToken ct = default);
    // Ordering guard: older platform updates are ignored. Returns false when skipped.
    Task<bool> UpdatePlatformStateAsync(Guid orderId, string externalStatus, DateTime platformUpdatedAt,
        string? carrierName, CancellationToken ct = default);

    // parcels / labels / tracking
    Task<LabelJobContext?> GetLabelContextAsync(Guid fulfillmentOrderId, CancellationToken ct = default);
    Task<Guid> UpsertPlatformParcelAsync(Guid fulfillmentOrderId, string packageId, string? trackingNumber, string? carrierName,
        decimal codAmount, CancellationToken ct = default);
    Task SetParcelLabelAsync(Guid parcelId, Guid fileId, CancellationToken ct = default);
    Task SetParcelLabelFailedAsync(Guid parcelId, CancellationToken ct = default);
    Task<ParcelRow?> GetParcelAsync(Guid parcelId, CancellationToken ct = default);
    Task<bool> MarkParcelHandedOverAsync(Guid parcelId, CancellationToken ct = default);
    Task<IReadOnlyList<ParcelRow>> GetParcelsToTrackAsync(DateTime checkedBefore, int top, CancellationToken ct = default);
    Task<int> AddTrackingEventsAsync(Guid parcelId, IReadOnlyList<TrackingEventRow> events, CancellationToken ct = default);
    Task SetParcelTrackingAsync(Guid parcelId, string? trackingNumber, string? status, CancellationToken ct = default);
    Task<IReadOnlyList<ParcelRow>> GetParcelsForOrderAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default);
    Task<ParcelRow?> GetParcelForOwnerAsync(Guid ownerId, Guid parcelId, CancellationToken ct = default);
}

public interface IStockSyncRepository
{
    Task<IReadOnlyList<StockSyncShopRow>> GetPlatformShopsAsync(Guid? ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<StockSyncItemRow>> GetMappedItemsAsync(Guid shopId, CancellationToken ct = default);
    Task<IReadOnlyList<BundleComponentRow>> GetComponentsAsync(IReadOnlyCollection<Guid> mappingIds, CancellationToken ct = default);
    Task<StockSyncOwnerSettings> GetOwnerSettingsAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<StockBufferRuleRow>> GetBufferRulesAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<ShopStockAllocationRow>> GetShopAllocationsAsync(Guid shopId, CancellationToken ct = default);
    Task<IReadOnlyList<SellableQtyRow>> GetSellableAsync(Guid ownerId, IReadOnlyCollection<Guid> warehouseIds,
        IReadOnlyCollection<Guid> productIds, DateTime today, CancellationToken ct = default);
    Task SaveComputedAsync(Guid shopId, IReadOnlyList<ComputedStockLevel> levels, DateTime staleBefore, CancellationToken ct = default);
    Task<IReadOnlyList<StockPushCandidateRow>> GetPushCandidatesAsync(Guid shopId, DateTime retryBefore, int top, CancellationToken ct = default);
    Task RecordPushAsync(Guid shopId, Guid channelItemId, decimal qty, string trigger, string result,
        string? errorCode, string? errorMessage, CancellationToken ct = default);
    Task MarkBlackoutAsync(Guid shopId, CancellationToken ct = default);
    Task<PlatformBlackoutRow?> GetBlackoutAsync(Guid channelId, DateTime at, DateTime until, CancellationToken ct = default);
    Task SetItemPlatformStockAsync(Guid channelItemId, string? locationId, decimal? reportedQty, CancellationToken ct = default);

    Task<IReadOnlyList<StockLevelListRow>> GetLevelsAsync(StockLevelFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<StockSyncLogRow>> GetLogAsync(Guid ownerId, Guid channelItemId, int top, CancellationToken ct = default);
    Task<bool> SetItemSyncEnabledAsync(Guid ownerId, Guid channelItemId, bool enabled, CancellationToken ct = default);
    Task<bool> SaveShopSettingsAsync(Guid ownerId, StockShopSettingsSave save, Guid? userId, CancellationToken ct = default);
    Task SaveOwnerBufferAsync(Guid ownerId, OwnerBufferSave save, Guid? userId, CancellationToken ct = default);
    Task<int> MarkShopForPushAsync(Guid ownerId, Guid shopId, CancellationToken ct = default);
}

public interface IOmsRepositoryFactory
{
    IStockSyncRepository StockSync(Guid tenantId);
    IShippingRepository Shipping(Guid tenantId);
    IReturnsRepository Returns(Guid tenantId);
    IBillingRepository Billing(Guid tenantId);
    IOrderDraftRepository OrderDrafts(Guid tenantId);
    ITaxDocRepository TaxDocs(Guid tenantId);
    IVerificationRepository Verification(Guid tenantId);
    IIntegrationRepository Integration(Guid tenantId);
    ISkuMappingRepository SkuMappings(Guid tenantId);
    IFulfillmentRepository Fulfillment(Guid tenantId);
    IOmsLookupRepository Lookups(Guid tenantId);
    IShopRepository Shops(Guid tenantId);
    IChannelOrderRepository Orders(Guid tenantId);
    IGeoRepository Geo(Guid tenantId);
    IOmsCatalogRepository Catalog(Guid tenantId);
    IBulkJobRepository BulkJobs(Guid tenantId);
    IDispatchRepository Dispatch(Guid tenantId);
    IExternalWmsRepository ExternalWms(Guid tenantId);
}

// Carriers for off-platform orders (accounts, selection rules, booking) and COD money.
public interface IShippingRepository
{
    Task<IReadOnlyList<CarrierRow>> GetCarriersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CarrierAccountRow>> GetAccountsAsync(Guid ownerId, CancellationToken ct = default);
    Task<CarrierAccountRow?> GetAccountAsync(Guid ownerId, Guid accountId, CancellationToken ct = default);
    Task<Guid> SaveAccountAsync(CarrierAccountSave save, Guid? userId, CancellationToken ct = default);
    Task<bool> AccountCodeTakenAsync(Guid carrierId, string accountCode, Guid? exceptId, CancellationToken ct = default);
    Task<IReadOnlyList<CarrierRuleRow>> GetRulesAsync(Guid ownerId, CancellationToken ct = default);
    Task<Guid> SaveRuleAsync(CarrierRuleSave save, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteRuleAsync(Guid? ownerId, Guid ruleId, CancellationToken ct = default);

    Task<int> EnqueueCarrierLabelJobsAsync(CancellationToken ct = default);
    Task<CarrierLabelContext?> GetLabelContextAsync(Guid fulfillmentOrderId, CancellationToken ct = default);
    Task<IReadOnlyList<CarrierAccountRow>> GetSelectableAccountsAsync(Guid ownerId, CancellationToken ct = default);
    Task<CarrierAccountSecret?> GetAccountSecretAsync(Guid accountId, CancellationToken ct = default);
    Task<Guid> CreateCarrierParcelAsync(CarrierParcelCreate create, CancellationToken ct = default);
    Task SetCarrierParcelBookedAsync(Guid parcelId, string? trackingNumber, decimal? shippingCost, Guid? labelFileId, CancellationToken ct = default);
    Task SetCarrierParcelFailedAsync(Guid fulfillmentOrderId, CancellationToken ct = default);
    Task<int> SyncCarrierParcelsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CarrierParcelToTrack>> GetCarrierParcelsToTrackAsync(DateTime checkedBefore, int top, CancellationToken ct = default);
    Task<bool> UpdateCarrierParcelAsync(Guid ownerId, Guid parcelId, string? trackingNumber, string? status, CancellationToken ct = default);

    Task<IReadOnlyList<CodRow>> GetCodAsync(CodFilter filter, CancellationToken ct = default);
    Task<CodSummary> GetCodSummaryAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<RemittanceRow>> GetRemittancesAsync(Guid ownerId, int top, CancellationToken ct = default);
    Task<bool> RemittanceExistsAsync(Guid accountId, string remittanceRef, CancellationToken ct = default);
    Task<IReadOnlyList<RemittanceLineResult>> ImportRemittanceAsync(Guid accountId, string remittanceRef, DateTime remittedAt,
        IReadOnlyList<RemittanceLineInput> lines, Guid? userId, CancellationToken ct = default);

    Task<CodPayoutCandidate> GetPayoutCandidateAsync(Guid ownerId, DateTime upTo, CancellationToken ct = default);
    Task<(Guid Id, string Number)?> CreatePayoutAsync(Guid ownerId, NewCodPayout payout, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<CodPayoutRow>> GetPayoutsAsync(Guid ownerId, int top, CancellationToken ct = default);
    Task<CodPayoutRow?> GetPayoutAsync(Guid ownerId, Guid payoutId, CancellationToken ct = default);
    Task<IReadOnlyList<CodPayoutLine>> GetPayoutLinesAsync(Guid ownerId, Guid payoutId, int page, int pageSize, CancellationToken ct = default);
    Task<bool> ApprovePayoutAsync(Guid ownerId, Guid payoutId, Guid? userId, CancellationToken ct = default);
    Task<bool> MarkPayoutPaidAsync(Guid ownerId, Guid payoutId, DateTime paidAt, string paymentRef, Guid? userId, CancellationToken ct = default);
    Task<bool> VoidPayoutAsync(Guid ownerId, Guid payoutId, string reason, Guid? userId, CancellationToken ct = default);
}

public interface IReturnsRepository
{
    Task<int> CreateRtsRequestsAsync(CancellationToken ct = default);
    Task<Guid?> CreateFromOrderAsync(Guid ownerId, Guid channelOrderId, string? reason, string? trackingNumber, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<ReturnListRow>> GetListAsync(ReturnFilter filter, CancellationToken ct = default);
    Task<ReturnSummary> GetSummaryAsync(Guid ownerId, CancellationToken ct = default);
    Task<Guid?> FindAsync(Guid ownerId, string code, CancellationToken ct = default);
    Task<ReturnDetail?> GetDetailAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ReturnLocationRow>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default);
    Task<Guid?> ReceiveAsync(Guid ownerId, Guid requestId, Guid warehouseId, string? scanned, IReadOnlyList<ReturnReceiveLine> lines,
        Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<ReturnLineToRestock>> GetLinesToRestockAsync(int top, CancellationToken ct = default);
    Task MarkRestockedAsync(Guid receiptLineId, CancellationToken ct = default);
    Task<int> CompleteAsync(CancellationToken ct = default);
    Task<bool> CancelAsync(Guid ownerId, Guid id, Guid? userId, CancellationToken ct = default);
}

public interface IBillingRepository
{
    Task<BillingCollectResult> CollectAsync(DateTime sinceUtc, DateTime snapshotDate, CancellationToken ct = default);
    Task<IReadOnlyList<UnbilledSummaryRow>> GetUnbilledSummaryAsync(Guid ownerId, DateTime from, DateTime to, CancellationToken ct = default);

    Task<IReadOnlyList<RateCardRow>> GetRateCardsAsync(Guid ownerId, CancellationToken ct = default);
    Task<RateCardSet?> GetRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<RateCardSet>> GetCardsForPricingAsync(Guid ownerId, DateTime from, DateTime to, CancellationToken ct = default);
    Task<Guid?> SaveRateCardAsync(Guid ownerId, RateCardHeaderInput header, Guid? userId, CancellationToken ct = default);
    Task<bool> SetRateCardStatusAsync(Guid ownerId, Guid id, string from, string to, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<bool> SaveRateLineAsync(Guid ownerId, Guid cardId, RateCardLineInput line, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteRateLineAsync(Guid ownerId, Guid cardId, Guid lineId, CancellationToken ct = default);
    Task<bool> SaveSurchargeAsync(Guid ownerId, Guid cardId, SurchargeInput rule, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteSurchargeAsync(Guid ownerId, Guid cardId, Guid ruleId, CancellationToken ct = default);

    Task<IReadOnlyList<BillingRunRow>> GetRunsAsync(Guid ownerId, CancellationToken ct = default);
    Task<BillingRunDetail?> GetRunAsync(Guid ownerId, Guid runId, int topCharges, CancellationToken ct = default);
    Task<IReadOnlyList<ChargeLineRow>> GetChargeLinesAsync(Guid ownerId, Guid runId, int skip, int take, CancellationToken ct = default);
    Task<Guid> GetOrCreateRunAsync(Guid ownerId, DateTime from, DateTime to, Guid? userId, CancellationToken ct = default);
    Task<BillingCalcOutcome?> CalculateAsync(Guid ownerId, Guid runId, Guid? userId, BillingPricer price, CancellationToken ct = default);
    Task<bool> ConfirmRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default);
    Task<bool> VoidRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default);
    Task<bool> AddManualChargeAsync(Guid ownerId, Guid runId, string description, decimal quantity, decimal unitPrice, Guid? userId,
        CancellationToken ct = default);
    Task<bool> DeleteManualChargeAsync(Guid ownerId, Guid runId, long chargeId, CancellationToken ct = default);

    Task<Guid?> CreateInvoiceAsync(Guid ownerId, Guid runId, InvoiceInput input, Guid? userId, InvoiceGrouper group,
        CancellationToken ct = default);
    Task<bool> SetInvoiceStatusAsync(Guid ownerId, Guid invoiceId, string from, string to, Guid? userId, CancellationToken ct = default);
    Task<bool> VoidInvoiceAsync(Guid ownerId, Guid invoiceId, Guid? userId, CancellationToken ct = default);
    Task<InvoiceDetail?> GetInvoiceAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default);

    Task<IReadOnlyList<BillingCreditNoteRow>> GetCreditNotesAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default);
    Task<BillingCreditNoteRow?> GetCreditNoteAsync(Guid ownerId, Guid creditNoteId, CancellationToken ct = default);
    Task<(Guid Id, string Number)?> CreateCreditNoteAsync(Guid ownerId, Guid invoiceId, NewBillingCreditNote note, Guid? userId,
        CancellationToken ct = default);
    Task<bool> VoidCreditNoteAsync(Guid ownerId, Guid creditNoteId, string reason, Guid? userId, CancellationToken ct = default);
}

// Order entry grid: drafts saved line by line, and the Owner's delivery points.
public interface IOrderDraftRepository
{
    Task<Guid> CreateDraftAsync(Guid ownerId, string? headerJson, Guid? userId, CancellationToken ct = default);
    Task<OrderDraftRow?> GetDraftAsync(Guid ownerId, Guid draftId, CancellationToken ct = default);
    Task<IReadOnlyList<OrderDraftSummary>> GetOpenDraftsAsync(Guid ownerId, Guid? userId, int top, CancellationToken ct = default);
    Task<bool> SaveHeaderAsync(Guid ownerId, Guid draftId, string? headerJson, Guid? userId, CancellationToken ct = default);
    Task<bool> SetStatusAsync(Guid ownerId, Guid draftId, string from, string to, string? resultJson, Guid? userId, CancellationToken ct = default);
    Task<bool> AppendResultAsync(Guid ownerId, Guid draftId, string resultJson, Guid? userId, CancellationToken ct = default);

    Task<OrderDraftLinePage> GetLinesPageAsync(Guid ownerId, Guid draftId, string? search, bool newestFirst, int skip, int take, CancellationToken ct = default);
    // ids null = every line not deleted, in line-number order.
    Task<IReadOnlyList<OrderDraftLineRow>> GetLinesAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long>? ids, CancellationToken ct = default, bool withKitParts = false);
    Task<OrderDraftTotals> GetTotalsAsync(Guid ownerId, Guid draftId, CancellationToken ct = default);
    Task<long?> AddLineAsync(Guid ownerId, Guid draftId, NewOrderDraftLine line, long? beforeLineId, Guid? userId, CancellationToken ct = default);
    Task<int> SetValuesAsync(Guid ownerId, Guid draftId, IReadOnlyList<OrderDraftLineValues> values, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<long>> DuplicateAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, Guid? userId, CancellationToken ct = default);
    Task<int> SetDeletedAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, bool deleted, Guid? userId, CancellationToken ct = default);
    Task<bool> MoveAsync(Guid ownerId, Guid draftId, long lineId, long? beforeLineId, Guid? userId, CancellationToken ct = default);
    // Virtual kit: Kit line + its component lines (right below it) in one statement. Kit line id; null when the draft is not Open.
    Task<long?> AddKitAsync(Guid ownerId, Guid draftId, NewOrderDraftLine kit, Guid bomId, IReadOnlyList<NewKitComponentLine> components,
        long? beforeLineId, Guid? userId, CancellationToken ct = default);
    // Active BOM of a virtual kit product of this Owner; null when the product is not a virtual kit.
    Task<KitBom?> GetVirtualKitAsync(Guid ownerId, Guid productId, CancellationToken ct = default);

    // Code and name of a product; ownership is checked by the caller through the Owner's unit list.
    Task<ProductCodeName?> GetProductInfoAsync(Guid productId, CancellationToken ct = default);
    Task<IReadOnlyList<DeliveryPointRow>> GetDeliveryPointsAsync(Guid ownerId, bool activeOnly, CancellationToken ct = default);
    Task<DeliveryPointRow?> GetDeliveryPointAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<Guid?> SaveDeliveryPointAsync(Guid ownerId, DeliveryPointInput point, Guid? userId, CancellationToken ct = default);
}

// Buyer tax documents (taxdoc schema) and our own issuer profile for billing invoices.
public interface ITaxDocRepository
{
    Task<OwnerDocProfileRow?> GetProfileAsync(Guid ownerId, CancellationToken ct = default);
    Task<bool> SaveProfileAsync(Guid ownerId, OwnerDocProfileInput profile, Guid? userId, CancellationToken ct = default);
    Task<IssuerProfileRow?> GetIssuerAsync(CancellationToken ct = default);
    Task<bool> SaveIssuerAsync(IssuerProfileRow profile, Guid? userId, CancellationToken ct = default);

    Task<DocOrder?> GetOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<BuyerDocumentRow>> GetForOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<(IReadOnlyList<BuyerDocumentRow> Rows, int Total)> GetPagedAsync(Guid ownerId, TaxDocFilter filter, CancellationToken ct = default);
    Task<BuyerDocumentDetail?> GetDocumentAsync(Guid ownerId, Guid documentId, CancellationToken ct = default);
    Task<(Guid Id, string Number)> IssueAsync(Guid ownerId, NewBuyerDocument doc, Guid? userId, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid ownerId, Guid documentId, string reason, Guid? userId, CancellationToken ct = default);
    Task<TaxDocCounts> GetCountsAsync(Guid ownerId, CancellationToken ct = default);

    Task<IReadOnlyList<BuyerInvoiceRequestRow>> GetRequestsAsync(Guid ownerId, string? status, Guid? orderId, CancellationToken ct = default);
    Task<BuyerInvoiceRequestRow?> GetRequestAsync(Guid ownerId, Guid requestId, CancellationToken ct = default);
    Task<Guid> SaveRequestAsync(Guid ownerId, BuyerInvoiceRequestInput request, Guid? userId, CancellationToken ct = default);
    Task<bool> SetRequestStatusAsync(Guid ownerId, Guid requestId, string from, string to, Guid? userId, CancellationToken ct = default);
    Task<byte[]?> GetRequestTaxIdAsync(Guid ownerId, Guid requestId, CancellationToken ct = default);
    // Public buyer form: the random token is the only key.
    Task<TaxQrTarget?> FindQrAsync(string token, CancellationToken ct = default);
}

// Item 9: slip + order verification. Every query filters by OwnerId except the tenant-wide job sweeps,
// which only return (OwnerId, Id) pairs that the caller then reads back owner-scoped.
public interface IVerificationRepository
{
    // rules (tenant-wide ones have OwnerId NULL)
    Task<IReadOnlyList<VerificationRuleRow>> GetRulesAsync(Guid ownerId, CancellationToken ct = default);
    Task<int> InsertDefaultRulesAsync(Guid ownerId, IReadOnlyList<NewVerificationRule> rules, Guid? userId, CancellationToken ct = default);
    Task AddRuleAsync(NewVerificationRule rule, Guid? userId, CancellationToken ct = default);
    Task<bool> UpdateRuleAsync(Guid ownerId, VerificationRuleUpdate rule, Guid? userId, CancellationToken ct = default);

    // receiving bank accounts
    Task<IReadOnlyList<OwnerBankAccountRow>> GetAccountsAsync(Guid ownerId, bool activeOnly, CancellationToken ct = default);
    Task AddAccountAsync(Guid ownerId, string bankCode, string accountName, byte[] numberEncrypted, string last4, Guid? userId, CancellationToken ct = default);
    Task<bool> SetAccountActiveAsync(Guid ownerId, Guid accountId, bool active, Guid? userId, CancellationToken ct = default);

    // slips
    Task InsertSlipAsync(NewPaymentSlip slip, Guid? userId, CancellationToken ct = default);
    Task<PaymentSlipRow?> GetSlipAsync(Guid ownerId, Guid slipId, CancellationToken ct = default);
    Task<IReadOnlyList<PaymentSlipRow>> GetSlipsForOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<(IReadOnlyList<PaymentSlipRow> Rows, int Total)> GetSlipPageAsync(Guid ownerId, SlipFilter filter, CancellationToken ct = default);
    Task<Guid?> FindSlipByHashAsync(Guid ownerId, byte[] sha256, Guid exceptSlipId, CancellationToken ct = default);
    Task<Guid?> FindSlipByRefAsync(Guid ownerId, string reference, Guid exceptSlipId, CancellationToken ct = default);
    Task<bool> SaveReadingAsync(Guid ownerId, Guid slipId, SlipReadingInput reading, Guid? userId, CancellationToken ct = default);
    Task<bool> SetSlipStatusAsync(Guid ownerId, Guid slipId, string matchStatus, Guid? duplicateOf, CancellationToken ct = default);
    Task<bool> ReviewSlipAsync(Guid ownerId, Guid slipId, string decision, string? note, int expectedVersion, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<OwnerSlipRef>> GetUnreadSlipsAsync(int limit, CancellationToken ct = default);

    // orders
    Task<OrderVerifyFactsRow?> GetOrderFactsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<VerifyLineRow>> GetLinesAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<int> CountPriorRefusalsAsync(Guid ownerId, Guid orderId, string? phone, int lookbackDays, CancellationToken ct = default);
    Task<IReadOnlyList<OwnerOrderRef>> GetUncheckedOrdersAsync(int limit, CancellationToken ct = default);
    Task SetVerificationStatusAsync(Guid ownerId, Guid orderId, string status, CancellationToken ct = default);
    Task<bool> SetPaymentStatusAsync(Guid ownerId, Guid orderId, string status, Guid? userId, CancellationToken ct = default);
    Task<(IReadOnlyList<FlaggedOrderRow> Rows, int Total)> GetFlaggedPageAsync(Guid ownerId, string? search, int page, int pageSize, CancellationToken ct = default);
    Task<VerifyCounts> GetCountsAsync(Guid ownerId, CancellationToken ct = default);

    // results (the audit trail of every check)
    Task InsertResultsAsync(Guid orderId, IReadOnlyList<NewVerificationResult> results, CancellationToken ct = default);
    Task<IReadOnlyList<VerificationResultRow>> GetResultsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<int> OverrideResultsAsync(Guid ownerId, Guid orderId, Guid? slipId, string note, Guid? userId, CancellationToken ct = default);

    // holds: open one hold of this reason (Received -> OnHold) / close holds of this reason (last one closed -> Received)
    Task<bool> HoldAsync(Guid ownerId, Guid orderId, string reasonCode, string? detail, Guid? userId, CancellationToken ct = default);
    Task<bool> ResolveHoldAsync(Guid ownerId, Guid orderId, string reasonCode, string note, Guid? userId, CancellationToken ct = default);
}

