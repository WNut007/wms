using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Layout;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master.Layout;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Warehouse 3D layout (ADR-021, Nut007 OK 2026-12-16): rack runs of the signed-in warehouse -> auto-create
// locations {AA}-{RR}-{LL}-{PP} with XYZ. List -> pane -> save; "สร้างโลเคชัน" previews first (in-app modal),
// then upserts by code. Layout settings (floor size, code pattern, fill thresholds, zone floor areas) live here too.
// The read-only 3D view is ControlRoomController.
[Authorize]
[RequirePermission("MASTER.WAREHOUSES", PermissionAction.View)]
public sealed class SiteLayoutController : Controller
{
    private readonly ILayoutRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public SiteLayoutController(ILayoutRepositoryFactory repos, ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private string? WhCode => User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
    private ILayoutRepository Repo => _repos.For(TenantId);
    private IActionResult Bad(string msg) => BadRequest(new { error = msg });

    [HttpGet("Site/Layout")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var r = Repo;
        ViewBag.WarehouseCode = WhCode;
        ViewBag.Layout = await r.GetLayoutAsync(Wh, ct);
        ViewBag.Zones = (await r.ListZonesAsync(Wh, ct)).Select(ZoneJson).ToList();
        return View("~/Views/Site/Layout.cshtml");
    }

    internal static object ZoneJson(LayoutZone z) => new
    {
        id = z.Id, code = z.Code, name = z.Name, type = z.Type, x = z.FloorX, y = z.FloorY, w = z.FloorW, l = z.FloorL, color = z.Color, locations = z.Locations,
    };

    private static object RunJson(RackRunRow r) => new
    {
        id = r.Id, zoneId = r.ZoneId, zone = r.Zone, zoneName = r.ZoneName, aisle = r.Aisle, name = r.Name ?? "", startX = r.StartX, startY = r.StartY,
        direction = r.Direction, rackFrom = r.RackFrom, rackStep = r.RackStep, rackCount = r.RackCount, rackWidth = r.RackWidthM, depth = r.DepthM,
        levels = r.LevelCount, levelHeight = r.LevelHeightM, baseZ = r.BaseZ, positions = r.PositionsPerLevel, pattern = r.CodePattern ?? "",
        active = r.IsActive, generatedAt = r.GeneratedAt, updatedAt = r.UpdatedAt ?? r.CreatedAt, updatedBy = r.UpdatedBy,
        locations = r.Locations, withStock = r.WithStock, slots = r.RackCount * r.LevelCount * r.PositionsPerLevel,
        rackTo = r.RackFrom + (r.RackCount - 1) * r.RackStep,
    };

    private static readonly Dictionary<string, Func<RackRunRow, bool>> Tabs = new()
    {
        ["all"] = _ => true, ["done"] = r => r.IsActive && r.GeneratedAt != null, ["todo"] = r => r.IsActive && r.GeneratedAt == null,
        ["stock"] = r => r.IsActive && r.WithStock > 0, ["off"] = r => !r.IsActive,
    };

    [HttpGet("Site/Layout/Data")]
    public async Task<IActionResult> Data(string? tab, string? q, CancellationToken ct)
    {
        var all = await Repo.ListRunsAsync(Wh, q, ct);
        var rows = all.Where(Tabs.TryGetValue(tab ?? "all", out var f) ? f : Tabs["all"]).ToList();
        var counts = Tabs.Select(t => new { status = t.Key, count = all.Count(t.Value) });
        return Json(new { items = rows.Select(RunJson), total = rows.Count, page = 1, pageSize = Math.Max(1, rows.Count), totalPages = 1, counts });
    }

    [HttpGet("Site/Layout/Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var r = Repo; var run = await r.GetRunAsync(Wh, id, ct);
        if (run is null) return NotFound(new { error = "ไม่พบแถวชั้นวาง" });
        var locs = await r.RunLocationsAsync(Wh, id, ct);
        return Json(new
        {
            id = run.Id, head = RunJson(run),
            locs = locs.Select(l => new { id = l.Id, code = l.Code, rack = l.Bay, level = l.Level, pos = l.PositionNo, status = l.Status, active = l.IsActive, qty = l.Qty, skus = l.Skus, seq = l.PickSequence }),
        });
    }

    public sealed record RunBody(Guid? Id, Guid ZoneId, string? Aisle, string? Name, decimal StartX, decimal StartY, int Direction,
        int RackFrom, int RackStep, int RackCount, decimal RackWidth, decimal Depth, int Levels, decimal LevelHeight, decimal BaseZ,
        int Positions, string? Pattern, bool Active);

    private static RackRunSpec Spec(RunBody b, string defaultPattern) => new(
        (b.Aisle ?? "").Trim(), b.StartX, b.StartY, b.Direction, b.RackFrom, b.RackStep, b.RackCount, b.RackWidth, b.Depth,
        b.Levels, b.LevelHeight, b.BaseZ, b.Positions, string.IsNullOrWhiteSpace(b.Pattern) ? defaultPattern : b.Pattern.Trim());

    private static LayoutSlot Slot(RackSlot s) => new(s.Code, s.Aisle, s.Rack, s.Level, s.Position, s.X, s.Y, s.Z, s.Rotation, s.LengthCm, s.WidthCm, s.HeightCm);

    [HttpPost("Site/Layout/Save")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] RunBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        var r = Repo; var layout = await r.GetLayoutAsync(Wh, ct);
        var errors = RackRunGenerator.Validate(Spec(b, layout.CodePattern));
        if (errors.Count > 0) return Bad(errors[0]);
        if ((b.Name ?? "").Length > 100) return Bad("ชื่อยาวเกิน 100 ตัว");
        var (id, err) = await r.SaveRunAsync(Wh, new RackRunRow
        {
            Id = b.Id ?? Guid.Empty, ZoneId = b.ZoneId, Aisle = b.Aisle!, Name = b.Name, StartX = b.StartX, StartY = b.StartY, Direction = b.Direction,
            RackFrom = b.RackFrom, RackStep = b.RackStep, RackCount = b.RackCount, RackWidthM = b.RackWidth, DepthM = b.Depth, LevelCount = b.Levels,
            LevelHeightM = b.LevelHeight, BaseZ = b.BaseZ, PositionsPerLevel = b.Positions, CodePattern = b.Pattern, IsActive = b.Active,
        }, _user.UserId, ct);
        return err is null ? Json(new { id }) : Bad(err);
    }

    // Live preview while typing: slots for the small 3D + first / last code. With a saved id also counts
    // what "สร้างโลเคชัน" would do (new / update / conflict / orphan).
    [HttpPost("Site/Layout/Preview")]
    public async Task<IActionResult> Preview([FromBody] RunBody b, bool counts = false, CancellationToken ct = default)
    {
        var r = Repo; var layout = await r.GetLayoutAsync(Wh, ct);
        var spec = Spec(b, layout.CodePattern);
        var errors = RackRunGenerator.Validate(spec);
        if (errors.Count > 0) return Json(new { errors });
        var slots = RackRunGenerator.Generate(spec);
        GeneratePreview? pre = null;
        if (counts && b.Id is Guid id && id != Guid.Empty) pre = await r.PreviewAsync(Wh, id, slots.Select(Slot).ToList(), ct);
        return Json(new
        {
            errors = Array.Empty<string>(), total = slots.Count, first = slots[0].Code, last = slots[^1].Code,
            sample = slots.Where(s => s.Position == 1 && s.Level <= 2).Take(4).Select(s => s.Code),
            slots = slots.Select(s => new { c = s.Code, x = s.X, y = s.Y, z = s.Z, l = s.LengthCm, w = s.WidthCm, h = s.HeightCm, rot = s.Rotation }),
            preview = pre,
        });
    }

    [HttpPost("Site/Layout/Generate/{id:guid}")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Generate(Guid id, CancellationToken ct)
    {
        var r = Repo; var run = await r.GetRunAsync(Wh, id, ct);
        if (run is null) return NotFound(new { error = "ไม่พบแถวชั้นวาง" });
        if (!run.IsActive) return Bad("แถวชั้นวางนี้ปิดใช้งานอยู่");
        var layout = await r.GetLayoutAsync(Wh, ct);
        var spec = new RackRunSpec(run.Aisle, run.StartX, run.StartY, run.Direction, run.RackFrom, run.RackStep, run.RackCount, run.RackWidthM,
            run.DepthM, run.LevelCount, run.LevelHeightM, run.BaseZ, run.PositionsPerLevel, run.CodePattern ?? layout.CodePattern);
        var errors = RackRunGenerator.Validate(spec);
        if (errors.Count > 0) return Bad(errors[0]);
        try
        {
            var res = await r.ApplyAsync(Wh, id, run.ZoneId, RackRunGenerator.Generate(spec).Select(Slot).ToList(), _user.UserId, ct);
            return Json(res);
        }
        catch (InvalidOperationException e) { return Bad(e.Message); }
    }

    public sealed record LayoutBody(decimal Width, decimal Length, decimal Height, string? Pattern, int FillMid, int FillHigh, List<ZoneBody>? Zones);
    public sealed record ZoneBody(Guid Id, decimal? X, decimal? Y, decimal? W, decimal? L, string? Color);

    [HttpPost("Site/Layout/Settings")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Settings([FromBody] LayoutBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        if (b.Width <= 0 || b.Length <= 0 || b.Height <= 0 || b.Width > 2000 || b.Length > 2000 || b.Height > 100) return Bad("ขนาดคลังไม่ถูกต้อง");
        if (b.FillMid < 1 || b.FillHigh > 100 || b.FillMid >= b.FillHigh) return Bad("เกณฑ์สีต้องเป็น 1–100 และ 'เกือบเต็ม' มากกว่า 'ปานกลาง'");
        var pattern = string.IsNullOrWhiteSpace(b.Pattern) ? RackRunGenerator.DefaultPattern : b.Pattern.Trim();
        var check = RackRunGenerator.Validate(new RackRunSpec("1", 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 0, 1, pattern));
        if (check.Count > 0) return Bad(check[0]);
        var r = Repo;
        await r.SaveLayoutAsync(Wh, new LayoutSettings { WidthM = b.Width, LengthM = b.Length, HeightM = b.Height, CodePattern = pattern, FillMidPct = b.FillMid, FillHighPct = b.FillHigh }, _user.UserId, ct);
        foreach (var z in b.Zones ?? new())
        {
            var color = z.Color is { Length: > 0 } c && System.Text.RegularExpressions.Regex.IsMatch(c, "^#[0-9a-fA-F]{6}$") ? c : null;
            await r.SaveZoneFloorAsync(Wh, new LayoutZone { Id = z.Id, FloorX = z.X, FloorY = z.Y, FloorW = z.W, FloorL = z.L, Color = color }, ct);
        }
        return Json(new { ok = true });
    }
}
