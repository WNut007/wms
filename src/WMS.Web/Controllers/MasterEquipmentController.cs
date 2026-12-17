using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master.Equipment;
using WMS.DAL.Repositories.Master.Layout;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Equipment registry (Nut007 2026-12-16): forklifts, IP cameras (Zone -> Camera ID), temperature / humidity sensors,
// scanners, printers, scales and tracking cards (a card / tag bound to a device or a person sends its position).
// List -> pane -> save. Position on the floor plan = X/Y/Z here; the Control Room shows them live.
[Authorize]
[RequirePermission("MASTER.WAREHOUSES", PermissionAction.View)]
public sealed class MasterEquipmentController : Controller
{
    private readonly IEquipmentRepositoryFactory _repos;
    private readonly ILayoutRepositoryFactory _layout;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterEquipmentController(IEquipmentRepositoryFactory repos, ILayoutRepositoryFactory layout, ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos; _layout = layout; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private IEquipmentRepository Repo => _repos.For(TenantId);
    private IActionResult Bad(string m) => BadRequest(new { error = m });

    [HttpGet("Master/Equipment")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Zones = (await _layout.For(TenantId).ListZonesAsync(Wh, ct)).Select(z => new { id = z.Id, code = z.Code, name = z.Name }).ToList();
        return View("~/Views/Master/Equipment.cshtml");
    }

    internal static object Row(EquipmentRow e, DateTime now) => new
    {
        id = e.Id, type = e.Type, code = e.Code, name = e.Name, zoneId = e.ZoneId, zone = e.ZoneCode, x = e.X, y = e.Y, z = e.Z, rot = e.Rotation,
        brand = e.Brand ?? "", model = e.Model ?? "", serial = e.SerialNo ?? "", ip = e.IpAddress ?? "", stream = e.StreamUrl ?? "", nvr = e.NvrChannel ?? "",
        tag = e.TagId ?? "", unit = e.Unit ?? "", min = e.MinValue, max = e.MaxValue, warn = e.WarnMargin, status = e.Status,
        maintDue = e.MaintenanceDue?.ToString("yyyy-MM-dd"), value = e.LastValue, lastX = e.LastX, lastY = e.LastY, lat = e.LastLat, lon = e.LastLon,
        battery = e.Battery, seen = e.LastSeenAt, notes = e.Notes ?? "", state = e.State(now), moving = e.Moving, sensor = e.Sensor,
    };

    private static readonly Dictionary<string, Func<EquipmentRow, DateTime, bool>> Tabs = new()
    {
        ["all"] = (_, _) => true,
        ["move"] = (e, _) => e.Moving,
        ["cam"] = (e, _) => e.Type == "Camera",
        ["sensor"] = (e, _) => e.Sensor,
        ["alert"] = (e, n) => e.State(n) is "warn" or "error" or "offline",
        ["maint"] = (e, n) => e.Status != "Active" || (e.MaintenanceDue is DateTime d && d <= n.Date.AddDays(7)),
    };

    [HttpGet("Master/Equipment/Data")]
    public async Task<IActionResult> Data(string? tab, string? q, string? type, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var all = await Repo.ListAsync(Wh, q, ct);
        var f = Tabs.TryGetValue(tab ?? "all", out var t) ? t : Tabs["all"];
        var rows = all.Where(e => f(e, now) && (string.IsNullOrEmpty(type) || e.Type == type)).ToList();
        return Json(new
        {
            items = rows.Select(e => Row(e, now)), total = rows.Count, page = 1, pageSize = Math.Max(1, rows.Count), totalPages = 1,
            counts = Tabs.Select(x => new { status = x.Key, count = all.Count(e => x.Value(e, now)) }),
        });
    }

    [HttpGet("Master/Equipment/Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var r = Repo; var e = await r.GetAsync(Wh, id, ct);
        if (e is null) return NotFound(new { error = "ไม่พบอุปกรณ์" });
        var reads = await r.ReadingsAsync(Wh, id, DateTime.UtcNow.AddHours(-24), 300, ct);
        return Json(new { id = e.Id, head = Row(e, DateTime.UtcNow), readings = reads.Select(x => new { at = x.At, v = x.Value, x = x.X, y = x.Y, b = x.Battery }) });
    }

    public sealed record EquipBody(Guid? Id, string? Type, string? Code, string? Name, Guid? ZoneId, decimal? X, decimal? Y, decimal? Z, int Rot,
        string? Brand, string? Model, string? Serial, string? Ip, string? Stream, string? Nvr, string? Tag, string? Unit,
        decimal? Min, decimal? Max, decimal? Warn, string? Status, DateTime? MaintDue, string? Notes);

    public sealed record PlaceItem(Guid Id, decimal? X, decimal? Y, int Rot);
    public sealed record PlaceBody(List<PlaceItem>? Items);

    // Floor designer places any equipment from the master on the plan (centre X/Y in metres + rotation); null X/Y = off the plan.
    [HttpPost("Master/Equipment/Place")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Place([FromBody] PlaceBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        var items = (b.Items ?? new()).Where(i => i.Id != Guid.Empty).Take(500)
            .Select(i => (i.Id, X: i.X is decimal x ? Math.Round(Math.Max(0, x), 2) : (decimal?)null, Y: i.Y is decimal y ? Math.Round(Math.Max(0, y), 2) : (decimal?)null, Rot: ((i.Rot % 360) + 360) % 360)).ToList();
        if (items.Any(i => (i.X is null) != (i.Y is null))) return Bad("ตำแหน่งต้องมีทั้ง X และ Y");
        return Json(new { updated = await Repo.PlaceAsync(Wh, items, _user.UserId, ct) });
    }

    [HttpPost("Master/Equipment/Save")]
    [RequirePermission("MASTER.WAREHOUSES", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] EquipBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        if (b.Type is null || !EquipmentRow.Types.Contains(b.Type)) return Bad("เลือกชนิดอุปกรณ์");
        if (string.IsNullOrWhiteSpace(b.Code) || b.Code.Trim().Length > 30) return Bad("ใส่รหัสอุปกรณ์ (ไม่เกิน 30 ตัว)");
        if (string.IsNullOrWhiteSpace(b.Name)) return Bad("ใส่ชื่ออุปกรณ์");
        if (b.Type == "Camera" && b.ZoneId is null) return Bad("กล้องต้องอยู่ในโซน (โซน → รหัสกล้อง)");
        if (b.Min is decimal lo && b.Max is decimal hi && lo >= hi) return Bad("ค่าต่ำสุดต้องน้อยกว่าค่าสูงสุด");
        if (b.Stream is { Length: > 0 } s && !(s.StartsWith("rtsp://") || s.StartsWith("http://") || s.StartsWith("https://"))) return Bad("ลิงก์ภาพสดต้องขึ้นต้นด้วย rtsp:// หรือ http(s)://");
        var (id, err) = await Repo.SaveAsync(Wh, new EquipmentRow
        {
            Id = b.Id ?? Guid.Empty, Type = b.Type, Code = b.Code, Name = b.Name, ZoneId = b.ZoneId, X = b.X, Y = b.Y, Z = b.Z, Rotation = b.Rot,
            Brand = b.Brand, Model = b.Model, SerialNo = b.Serial, IpAddress = b.Ip, StreamUrl = b.Stream, NvrChannel = b.Nvr, TagId = b.Tag,
            Unit = b.Unit, MinValue = b.Min, MaxValue = b.Max, WarnMargin = b.Warn,
            Status = b.Status is "Active" or "Maintenance" or "Retired" ? b.Status : "Active", MaintenanceDue = b.MaintDue?.Date, Notes = b.Notes,
        }, _user.UserId, ct);
        return err is null ? Json(new { id }) : Bad(err);
    }
}
