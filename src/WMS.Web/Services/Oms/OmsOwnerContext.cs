using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.Services.Oms;

// The Owner (customer of the 3PL) the OMS screens are working on. Picked in
// the top bar and kept in a cookie; every OMS query is scoped to it. A cookie
// naming an Owner that is gone or inactive falls back to the first active one.
// Users limited to some Storers (security.Users.AllOwners = 0, migration 20261217_060) only get theirs.
public interface IOmsOwnerContext
{
    Task<IReadOnlyList<LookupItem>> GetOwnersAsync(CancellationToken ct = default);
    Task<LookupItem?> GetCurrentAsync(CancellationToken ct = default);
    void Select(Guid ownerId);
}

public sealed class OmsOwnerContext : IOmsOwnerContext
{
    public const string CookieName = "oms.owner";

    private readonly IOmsRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly IHttpContextAccessor _http;
    private IReadOnlyList<LookupItem>? _owners;

    public OmsOwnerContext(IOmsRepositoryFactory repos, ITenantContext tenant, IHttpContextAccessor http)
    {
        _repos = repos;
        _tenant = tenant;
        _http = http;
    }

    public async Task<IReadOnlyList<LookupItem>> GetOwnersAsync(CancellationToken ct = default)
    {
        if (_owners is not null) return _owners;
        var tenantId = _tenant.RequireTenantId();
        IReadOnlyList<LookupItem> list = await _repos.Lookups(tenantId).GetActiveOwnersAsync(ct);
        var http = _http.HttpContext;
        if (http is not null && Guid.TryParse(http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var uid)
            && http.RequestServices.GetService(typeof(WMS.DAL.Repositories.Security.Org.IOrgRepositoryFactory)) is WMS.DAL.Repositories.Security.Org.IOrgRepositoryFactory org)
        {
            try
            {
                var access = await org.For(tenantId).GetAccessAsync(uid, ct);
                if (access.OwnerIds is { } ok) list = list.Where(o => ok.Contains(o.Id)).ToList();
            }
            catch (Microsoft.Data.SqlClient.SqlException) { /* tenant DB not upgraded yet: no limits */ }
        }
        return _owners = list;
    }

    public async Task<LookupItem?> GetCurrentAsync(CancellationToken ct = default)
    {
        var owners = await GetOwnersAsync(ct);
        var raw = _http.HttpContext?.Request.Cookies[CookieName];
        return (Guid.TryParse(raw, out var id) ? owners.FirstOrDefault(o => o.Id == id) : null) ?? owners.FirstOrDefault();
    }

    public void Select(Guid ownerId) =>
        _http.HttpContext?.Response.Cookies.Append(CookieName, ownerId.ToString("D"), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = _http.HttpContext.Request.IsHttps,
            MaxAge = TimeSpan.FromDays(180),
            IsEssential = true,
        });
}
