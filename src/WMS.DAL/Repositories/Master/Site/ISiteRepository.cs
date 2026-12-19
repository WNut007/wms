using WMS.DAL.Repositories.Master.Parties;

namespace WMS.DAL.Repositories.Master.Site;

public interface ISiteRepository
{
    Task<PartyPage<WhListRow>> GetWarehousesAsync(SiteFilter f, CancellationToken ct = default);
    Task<WhDetail?> GetWarehouseAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveWarehouseAsync(WhDetail body, Guid? userId, CancellationToken ct = default);

    Task<string?> GetWarehouseLabelAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<SitePick>> GetZonePicksAsync(Guid warehouseId, CancellationToken ct = default);
    Task<PartyPage<ZoneListRow>> GetZonesAsync(Guid warehouseId, SiteFilter f, CancellationToken ct = default);
    Task<PartyPage<LocListRow>> GetLocationsAsync(Guid warehouseId, SiteFilter f, CancellationToken ct = default);
    Task<SiteDetail?> GetZoneAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<SiteDetail?> GetLocationAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<Guid> SaveZoneAsync(Guid warehouseId, ZoneSave body, Guid? userId, CancellationToken ct = default);
    Task<Guid> SaveLocationAsync(Guid warehouseId, LocSave body, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetLocationCodesAsync(Guid warehouseId, string zone, CancellationToken ct = default);
    Task<int> GenerateLocationsAsync(Guid warehouseId, GenRequest g, Guid? userId, CancellationToken ct = default);
    Task<int> BulkLocationsAsync(Guid warehouseId, BulkRequest b, Guid? userId, CancellationToken ct = default);
}

public interface ISiteRepositoryFactory
{
    ISiteRepository For(Guid tenantId);
}
