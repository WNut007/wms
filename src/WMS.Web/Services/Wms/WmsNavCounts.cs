using Microsoft.Extensions.Caching.Memory;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Dashboard;

namespace WMS.Web.Services.Wms;

/// <summary>
/// Pills on the WMS left menu (work waiting per warehouse). Runs only the dashboard KPI counts (not the charts) and caches it
/// 60 s per tenant + warehouse so page loads don't each run it. Failures show no pills, never break the page.
/// </summary>
public sealed class WmsNavCounts
{
    private readonly IMemoryCache _cache;
    private readonly IWmsDashboardRepositoryFactory _dash;
    private readonly ICurrentUser _user;
    private readonly ILogger<WmsNavCounts> _log;

    public WmsNavCounts(IMemoryCache cache, IWmsDashboardRepositoryFactory dash, ICurrentUser user, ILogger<WmsNavCounts> log)
    {
        _cache = cache; _dash = dash; _user = user; _log = log;
    }

    public async Task<WmsDashKpis?> GetAsync(CancellationToken ct = default)
    {
        if (_user.TenantId is not { } t || _user.WarehouseId is not { } w) return null;
        try
        {
            return await _cache.GetOrCreateAsync($"wms:nav:{t:N}:{w:N}", async e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                return await _dash.For(t).GetKpisAsync(w, ct);
            });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "WMS nav counts failed");
            return null;
        }
    }
}
