using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master.Layout;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Control Room phase 1 (ADR-021): read-only 3D view of the signed-in warehouse. Bins coloured by fill,
// search a location (code prefix) or SKU (code / name / barcode) and the camera flies there, click a bin
// for its stock. Owner filter narrows stock and fill to one Storer (3PL).
[Authorize]
[RequirePermission("INVENTORY.STOCK", PermissionAction.View)]
public sealed class ControlRoomController : Controller
{
    private readonly ILayoutRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public ControlRoomController(ILayoutRepositoryFactory repos, ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private ILayoutRepository Repo => _repos.For(TenantId);

    [HttpGet("ControlRoom")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Owners = (await Repo.OwnersWithStockAsync(Wh, ct)).Select(o => new { id = o.Id, code = o.Code, name = o.Name }).ToList();
        return View("~/Views/Site/ControlRoom.cshtml");
    }

    [HttpGet("ControlRoom/Scene")]
    public async Task<IActionResult> Scene(Guid? owner, CancellationToken ct)
    {
        var s = await Repo.SceneAsync(Wh, owner, ct);
        return Json(new
        {
            layout = new { width = s.Layout.WidthM, length = s.Layout.LengthM, height = s.Layout.HeightM, mid = s.Layout.FillMidPct, high = s.Layout.FillHighPct, saved = s.Layout.Saved },
            zones = s.Zones.Select(SiteLayoutController.ZoneJson),
            locs = s.Locations.Select(l => new
            {
                id = l.Id, c = l.Code, z = l.ZoneId, x = l.X, y = l.Y, h0 = l.Z, rot = l.Rot, l = l.L, w = l.W, h = l.H,
                st = l.Status, q = l.Qty, k = l.Skus, f = l.Fill,
            }),
        });
    }

    [HttpGet("ControlRoom/Search")]
    public async Task<IActionResult> Search(string? q, Guid? owner, CancellationToken ct) =>
        Json(string.IsNullOrWhiteSpace(q) ? Array.Empty<SearchHit>() : await Repo.SearchAsync(Wh, q, owner, ct));

    [HttpGet("ControlRoom/Bin/{id:guid}")]
    public async Task<IActionResult> Bin(Guid id, Guid? owner, CancellationToken ct)
    {
        var b = await Repo.BinAsync(Wh, id, owner, ct);
        return b is null ? NotFound(new { error = "ไม่พบโลเคชัน" }) : Json(b);
    }
}
