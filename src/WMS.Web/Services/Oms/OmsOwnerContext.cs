using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.Services.Oms;

// The Owner (customer of the 3PL) the OMS screens are working on. Picked in
// the top bar and kept in a cookie; every OMS query is scoped to it. A cookie
// naming an Owner that is gone or inactive falls back to the first active one.
// TODO: once owner-portal users exist, restrict the list to the user's Owners.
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

    public async Task<IReadOnlyList<LookupItem>> GetOwnersAsync(CancellationToken ct = default) =>
        _owners ??= await _repos.Lookups(_tenant.RequireTenantId()).GetActiveOwnersAsync(ct);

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
