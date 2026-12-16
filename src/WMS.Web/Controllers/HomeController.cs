using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Dashboard;
using WMS.Web.Filters;
using WMS.Web.Models;

namespace WMS.Web.Controllers;

public class HomeController : BaseController
{
    private readonly IPermissionService _permService;
    private readonly IWmsDashboardRepositoryFactory _dash;

    public HomeController(IPermissionService permService, IWmsDashboardRepositoryFactory dash)
    {
        _permService = permService;
        _dash = dash;
    }

    // WMS home dashboard (new _WmsShellLayout design, replaces the Phase 2 mock "Control center").
    // The shell renders instantly; the board body loads from /Home/Board via htmx so the page shows
    // a skeleton while the counts run and the refresh button / 60 s auto refresh reuse the same call.
    [Authorize]
    public IActionResult Index() => View("Dashboard");

    [Authorize]
    [RequireModule(WMS.Common.Multitenancy.ProductModule.Wms)]
    public async Task<IActionResult> Board(CancellationToken ct)
    {
        if (CurrentUser.TenantId is not { } tenant || CurrentUser.WarehouseId is not { } wh)
            return PartialView("_DashboardNoWarehouse");
        var data = await _dash.For(tenant).GetAsync(wh, ct);
        return PartialView("_DashboardBoard", data);
    }

    public IActionResult Privacy() => View();

    // Sample protected endpoint — requires INVENTORY.STOCK : View. The
    // bootstrap admin holds every permission via migration 043, so this
    // endpoint is reachable as soon as login completes. Useful as a
    // smoke target for the permission filter without seeding a second
    // role.
    [RequirePermission("INVENTORY.STOCK", PermissionAction.View)]
    public async Task<IActionResult> Permissions(CancellationToken ct)
    {
        var perms = await _permService.GetForUserAsync(
            CurrentUser.UserId!.Value,
            CurrentUser.TenantId!.Value,
            ct);
        return View(perms);
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() =>
        View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
}
