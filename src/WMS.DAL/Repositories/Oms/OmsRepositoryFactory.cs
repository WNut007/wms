using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Oms;

// One factory for the OMS slice instead of one per repository: each call hands
// out a repository bound to a fresh connection for that tenant's DB.
public sealed class OmsRepositoryFactory : IOmsRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;

    public OmsRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;

    public IOmsLookupRepository Lookups(Guid tenantId) => new OmsLookupRepository(_connections.CreateConnection(tenantId));
    public IShopRepository Shops(Guid tenantId) => new ShopRepository(_connections.CreateConnection(tenantId));
    public IChannelOrderRepository Orders(Guid tenantId) => new ChannelOrderRepository(_connections.CreateConnection(tenantId));
    public IGeoRepository Geo(Guid tenantId) => new GeoRepository(_connections.CreateConnection(tenantId));
    public IOmsCatalogRepository Catalog(Guid tenantId) => new OmsCatalogRepository(_connections.CreateConnection(tenantId));
    public IFulfillmentRepository Fulfillment(Guid tenantId) => new FulfillmentRepository(_connections.CreateConnection(tenantId));
    public ISkuMappingRepository SkuMappings(Guid tenantId) => new SkuMappingRepository(_connections.CreateConnection(tenantId));
    public IIntegrationRepository Integration(Guid tenantId) => new IntegrationRepository(_connections.CreateConnection(tenantId));
    public IStockSyncRepository StockSync(Guid tenantId) => new StockSyncRepository(_connections.CreateConnection(tenantId));
    public IShippingRepository Shipping(Guid tenantId) => new ShippingRepository(_connections.CreateConnection(tenantId));
    public IReturnsRepository Returns(Guid tenantId) => new ReturnsRepository(_connections.CreateConnection(tenantId));
    public IBillingRepository Billing(Guid tenantId) => new BillingRepository(_connections.CreateConnection(tenantId));
    public IOrderDraftRepository OrderDrafts(Guid tenantId) => new OrderDraftRepository(_connections.CreateConnection(tenantId));
    public ITaxDocRepository TaxDocs(Guid tenantId) => new TaxDocRepository(_connections.CreateConnection(tenantId));
    public IVerificationRepository Verification(Guid tenantId) => new VerificationRepository(_connections.CreateConnection(tenantId));
    public IDispatchRepository Dispatch(Guid tenantId) => new DispatchRepository(_connections.CreateConnection(tenantId));
    public IExternalWmsRepository ExternalWms(Guid tenantId) => new ExternalWmsRepository(_connections.CreateConnection(tenantId));
    public IBulkJobRepository BulkJobs(Guid tenantId) => new BulkJobRepository(_connections.CreateConnection(tenantId));
}
