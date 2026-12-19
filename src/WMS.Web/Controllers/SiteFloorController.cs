using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master.Layout;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Floor plan editor (Nut007 2026-12-16: "layout first"): top view of the signed-in warehouse in metres.
// Building size, zone areas, dock doors (linked to master.WarehouseDocks), staging lanes, office, walls,
// building columns, chargers, walkways, labels. Rack runs are drawn from their saved geometry (edited on
// /Site/Layout). One Save posts the whole drawing. The Control Room 3D view renders the same plan.
[Authorize]
[RequirePermission("MASTER.WAREHOUSES", PermissionAction.View)]
public sealed class SiteFloorController : Controller
{
    private readonly ILayoutRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public SiteFloorController(ILayoutRepositoryFactory repos, ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private ILayoutRepository Repo => _repos.For(TenantId);

    [HttpGet("Site/Floor")]
    public IActionResult Index()
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Site/Floor.cshtml");
    }

    [HttpGet("Site/Floor/Data")]
    public async Task<IActionResult> Data(CancellationToken ct)
    {
        var r = Repo;
        var layout = await r.GetLayoutAsync(Wh, ct);
        var runs = await r.ListRunsAsync(Wh, null, ct);
        return Json(new
        {
            layout = new { width = layout.WidthM, length = layout.LengthM, height = layout.HeightM, saved = layout.Saved },
            zones = (await r.ListZonesAsync(Wh, ct)).Select(SiteLayoutController.ZoneJson),
            elements = await r.ListElementsAsync(Wh, ct),
            docks = await r.DocksAsync(Wh, ct),
            runs = runs.Where(x => x.IsActive).Select(x => new
            {
                id = x.Id, aisle = x.Aisle, zone = x.Zone, x = x.StartX, y = x.StartY, dir = x.Direction,
                len = x.RackCount * x.RackWidthM, depth = x.DepthM, levels = x.LevelCount, height = x.LevelCount * x.LevelHeightM,
                racks = x.RackCount, from = x.RackFrom, to = x.RackFrom + (x.RackCount - 1) * x.RackStep, generated = x.GeneratedAt != null,
            }),
        });
    }

    public sealed record PlanBody(decimal Width, decimal Length, List<SiteLayoutController.ZoneBody>? Zones, List<LayoutElement>? Elements);

    [HttpPost("Site/Floor/Save")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] PlanBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        if (b.Width <= 0 || b.Length <= 0 || b.Width > 2000 || b.Length > 2000) return BadRequest(new { error = "ขนาดอาคารไม่ถูกต้อง" });
        var r = Repo;
        var els = b.Elements ?? new();
        foreach (var e in els)
        {
            if (e.Color is { Length: > 0 } ec && !System.Text.RegularExpressions.Regex.IsMatch(ec, "^#[0-9a-fA-F]{6}$")) e.Color = null;
            if (e.X < 0 || e.Y < 0 || e.X + e.W > b.Width + 0.01m || e.Y + e.L > b.Length + 0.01m)
                return BadRequest(new { error = $"{e.Label ?? e.Kind} อยู่นอกอาคาร" });
        }
        var err = await r.SaveElementsAsync(Wh, els, _user.UserId, ct);
        if (err != null) return BadRequest(new { error = err });
        var s = await r.GetLayoutAsync(Wh, ct);
        s.WidthM = b.Width; s.LengthM = b.Length;
        await r.SaveLayoutAsync(Wh, s, _user.UserId, ct);
        foreach (var z in b.Zones ?? new())
            await r.SaveZoneFloorAsync(Wh, new LayoutZone { Id = z.Id, FloorX = z.X, FloorY = z.Y, FloorW = z.W, FloorL = z.L, Color = z.Color is { Length: 7 } c && System.Text.RegularExpressions.Regex.IsMatch(c, "^#[0-9a-fA-F]{6}$") ? c : null }, ct);
        return Json(new { ok = true });
    }
}
