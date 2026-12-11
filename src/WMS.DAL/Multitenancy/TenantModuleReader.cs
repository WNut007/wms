using Dapper;
using Microsoft.Extensions.Caching.Memory;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Multitenancy;

// Module flags from master.Tenants with a 5-minute absolute cache. An unknown
// tenant has no modules.
public sealed class TenantModuleReader : ITenantModuleReader
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly IMasterConnectionFactory _master;
    private readonly IMemoryCache _cache;

    public TenantModuleReader(IMasterConnectionFactory master, IMemoryCache cache)
    {
        _master = master;
        _cache = cache;
    }

    public async Task<TenantModules> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        var key = CacheKey(tenantId);
        if (_cache.TryGetValue<TenantModules>(key, out var cached) && cached is not null)
            return cached;

        using var conn = _master.CreateConnection();
        var row = await conn.QuerySingleOrDefaultAsync<(bool Wms, bool Oms, bool Billing)?>(new CommandDefinition(
            "SELECT ModuleWms, ModuleOms, ModuleBilling FROM master.Tenants WHERE Id = @id",
            new { id = tenantId },
            cancellationToken: ct));
        var modules = row is { } r ? new TenantModules(r.Wms, r.Oms, r.Billing) : TenantModules.None;
        _cache.Set(key, modules, CacheTtl);
        return modules;
    }

    public void Invalidate(Guid tenantId) => _cache.Remove(CacheKey(tenantId));

    private static string CacheKey(Guid tenantId) => $"tenant-modules:{tenantId:N}";
}
