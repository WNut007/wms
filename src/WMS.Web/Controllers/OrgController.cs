using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Auth;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Security.Org;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// องค์กรและสิทธิ์ (approved mockups/org-users-roles, Nut007 2026-12-17): org chart, users with scoped roles,
// roles with the 6-flag matrix. Shared by OMS and WMS: the page renders inside the shell the user came from.
//   OrgController.cs        layout choice + org chart (/Org/Units)
//   OrgController.Users.cs  /Org/Users
//   OrgController.Roles.cs  /Org/Roles
[Authorize]
[Route("Org")]
[AutoValidateAntiforgeryToken]
public sealed partial class OrgController : Controller
{
    private const string AppCookie = "org.app";

    private readonly IOrgRepositoryFactory _repos;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly IAuthService _auth;
    private readonly IMemoryCache _cache;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OrgController(IOrgRepositoryFactory repos, IChangeLogRepositoryFactory audit, IAuthService auth, IMemoryCache cache,
        ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos;
        _audit = audit;
        _auth = auth;
        _cache = cache;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private IOrgRepository Repo => _repos.For(TenantId);

    // OMS-only tenants always get the OMS shell; otherwise ?app=oms|wms (menu links) wins and is remembered.
    private string App(string? app)
    {
        var modules = HttpContext.TenantModules();
        if (!modules.Wms) return "oms";
        if (!modules.Oms) return "wms";
        if (app is "oms" or "wms")
        {
            Response.Cookies.Append(AppCookie, app, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, IsEssential = true });
            return app;
        }
        return Request.Cookies[AppCookie] == "oms" ? "oms" : "wms";
    }

    private IActionResult Page(string view, string nav, string? app)
    {
        ViewData["OrgApp"] = App(app);
        ViewData["WmsNav"] = nav;
        ViewData["OmsNav"] = "o-" + nav;
        return View("~/Views/Org/" + view + ".cshtml");
    }

    private async Task<IActionResult> Run(Func<Task<IActionResult>> f)
    {
        try { return await f(); }
        catch (OrgRuleException ex) { return BadRequest(new { error = ex.Message }); }
    }

    private void Changed() => PermissionService.InvalidateTenant(_cache, TenantId);

    private async Task<IActionResult> HistoryOf(string table, Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: table, EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    // ---------------- org chart ----------------

    [HttpGet("Units")]
    [RequirePermission("SECURITY.ORG", PermissionAction.View)]
    public async Task<IActionResult> Units(string? app, CancellationToken ct)
    {
        await Repo.SyncWarehousesAsync(_user.UserId, ct);
        ViewBag.Warehouses = await Repo.GetWarehousesAsync(ct);
        ViewBag.Users = (await Repo.GetUsersAsync(new OrgUserFilter(Status: "Active", Size: 500), ct)).Items
            .Where(u => u.UserType != "Storer").Select(u => new { u.Id, name = u.FullName ?? u.Email }).ToList();
        return Page("Units", "org", app);
    }

    [HttpGet("Units/Data")]
    [RequirePermission("SECURITY.ORG", PermissionAction.View)]
    public async Task<IActionResult> UnitsData(string? q, string? status, CancellationToken ct)
    {
        var all = await Repo.GetTreeAsync(ct);
        IEnumerable<OrgUnitRow> rows = all;
        if (!string.IsNullOrWhiteSpace(q))
        {
            // keep the matches plus every unit above them so the tree still reads
            var hits = all.Where(u => u.Code.Contains(q, StringComparison.OrdinalIgnoreCase) || u.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || (u.WarehouseCode ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            rows = all.Where(u => hits.Any(h => h.NodePath.StartsWith(u.NodePath, StringComparison.Ordinal)));
        }
        if (status == "Active") rows = rows.Where(u => u.IsActive);
        else if (status == "Inactive") rows = rows.Where(u => !u.IsActive);
        var items = TreeOrder(rows.ToList());
        return Json(new { items, total = items.Count, totalPages = 1 });
    }

    // depth-first, siblings by SortOrder then Code; each row knows whether it has children
    private static List<object> TreeOrder(List<OrgUnitRow> rows)
    {
        var kids = rows.ToLookup(r => r.ParentId);
        var ids = rows.Select(r => r.Id).ToHashSet();
        var list = new List<object>();
        void Walk(OrgUnitRow u)
        {
            var ch = kids[u.Id].OrderBy(c => c.SortOrder).ThenBy(c => c.Code).ToList();
            list.Add(new
            {
                u.Id, u.ParentId, u.UnitType, u.Code, u.Name, u.NameEn, u.WarehouseId, u.WarehouseCode, u.ManagerUserId, u.ManagerName,
                u.TaxBranchCode, u.Depth, u.SortOrder, u.IsActive, u.UserCount, childCount = ch.Count, u.NodePath,
            });
            foreach (var c in ch) Walk(c);
        }
        foreach (var r in rows.Where(r => r.ParentId is null || !ids.Contains(r.ParentId.Value)).OrderBy(r => r.Depth).ThenBy(r => r.SortOrder))
            Walk(r);
        return list;
    }

    [HttpGet("Units/Get/{id:guid}")]
    [RequirePermission("SECURITY.ORG", PermissionAction.View)]
    public async Task<IActionResult> UnitGet(Guid id, CancellationToken ct)
    {
        var u = await Repo.GetUnitAsync(id, ct);
        if (u is null) return NotFound();
        return Json(new { header = u, members = await Repo.GetUnitMembersAsync(id, ct) });
    }

    [HttpGet("Units/History/{id:guid}")]
    [RequirePermission("SECURITY.ORG", PermissionAction.View)]
    public Task<IActionResult> UnitHistory(Guid id, CancellationToken ct) => HistoryOf("security.OrgUnits", id, ct);

    [HttpPost("Units/Save")]
    [RequirePermission("SECURITY.ORG", PermissionAction.Edit)]
    public Task<IActionResult> UnitSave([FromBody] OrgUnitSave body, CancellationToken ct) => Run(async () =>
    {
        var id = await Repo.SaveUnitAsync(body, _user.UserId, ct);
        Changed();
        return Json(new { id });
    });

    [HttpPost("Units/Delete/{id:guid}")]
    [RequirePermission("SECURITY.ORG", PermissionAction.Delete)]
    public Task<IActionResult> UnitDelete(Guid id, CancellationToken ct) => Run(async () =>
    {
        await Repo.DeleteUnitAsync(id, ct);
        Changed();
        return Json(new { ok = true });
    });
}
