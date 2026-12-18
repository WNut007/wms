using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master.Site;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Warehouse + zones / locations setup (approved mockups 201-209, migration 081).
//   /Master/Warehouses  คลังสินค้า: address (postcode-first), hours + cut-off, holidays, docks, zones + Storers stored here (read-only)
//   /Master/Locations   โซนและตำแหน่ง of the signed-in warehouse: zones view + locations view, generate AA-RR-LL-PP, bulk block / capacity
[Authorize]
[Route("Master")]
[AutoValidateAntiforgeryToken]
public sealed class MasterSiteController : Controller
{
    private const string Perm = "MASTER.WAREHOUSES";
    private readonly ISiteRepositoryFactory _site;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterSiteController(ISiteRepositoryFactory site, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _site = site;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private ISiteRepository Repo => _site.For(TenantId);
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = ex.Message }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601) { return BadRequest(new { error = "รหัสนี้มีอยู่แล้ว" }); }
    }

    private Task<IReadOnlyList<ChangeLogRow>> History(string type, Guid id, bool children, CancellationToken ct) =>
        _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: type, EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: children, PageSize: 100), ct);

    private static bool TryKey(string? id, char kind, out Guid g)
    {
        g = Guid.Empty;
        return id is { Length: > 2 } && id[0] == kind && id[1] == ':' && Guid.TryParse(id[2..], out g);
    }

    // ---------------- Warehouses ----------------
    [HttpGet("Warehouses"), RequirePermission(Perm, PermissionAction.View)]
    public IActionResult Warehouses() => View("~/Views/Master/Warehouses.cshtml");

    [HttpGet("Warehouses/Data"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> WarehousesData(string? tab, string? q, int page = 1, int size = 50, CancellationToken ct = default) =>
        Json(await Repo.GetWarehousesAsync(new SiteFilter(tab, q, page, size), ct));

    [HttpGet("Warehouses/Get/{id:guid}"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> WarehousesGet(Guid id, CancellationToken ct) =>
        await Repo.GetWarehouseAsync(id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบคลังสินค้า" });

    // children excluded: every location / zone edit would flood the warehouse history (they have their own)
    [HttpGet("Warehouses/History/{id:guid}"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> WarehousesHistory(Guid id, CancellationToken ct)
    {
        var all = await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: "master.Warehouses", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 200), ct);
        return Json(all.Where(r => r.EntityType is "master.Warehouses" or "master.WarehouseHours" or "master.WarehouseDocks").Take(100));
    }

    [HttpPost("Warehouses/Save"), RequirePermission(Perm, PermissionAction.Edit)]
    public Task<IActionResult> WarehousesSave([FromBody] WhDetail body, CancellationToken ct) =>
        Run(async () => new { id = await Repo.SaveWarehouseAsync(body, _user.UserId, ct) });

    [HttpGet("Warehouses/Export"), RequirePermission(Perm, PermissionAction.Export)]
    public async Task<IActionResult> WarehousesExport(string? tab, string? q, CancellationToken ct) =>
        Xlsx("Warehouses", new[] { "รหัส", "ชื่อ", "ประเภท", "สถานะ", "จังหวัด", "ชั้น", "พื้นที่ ตร.ม.", "โซน", "ตำแหน่ง", "ใช้ %", "ประตู", "Storer", "เวลาทำการ", "ตัดรอบ" },
            (await Repo.GetWarehousesAsync(new SiteFilter(tab, q, 1, 500), ct)).Items,
            x => new object?[] { x.Code, x.Name, x.Type, x.Status, x.Province, x.Floors, x.Area, x.Zones, x.Locs, x.Used, x.Docks, x.Storers, x.Hours, x.Cutoff });

    // ---------------- Zones + locations ----------------
    [HttpGet("Locations"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> Locations(CancellationToken ct)
    {
        var zones = _user.WarehouseId is { } w ? await Repo.GetZonePicksAsync(w, ct) : Array.Empty<SitePick>();
        ViewBag.WhLabel = _user.WarehouseId is { } wl ? await Repo.GetWarehouseLabelAsync(wl, ct) : null;
        ViewBag.ZonesJson = JsonSerializer.Serialize(zones.Select(z => new[] { z.Code, z.Name, z.Type }));
        return View("~/Views/Master/Locations.cshtml");
    }

    [HttpGet("Locations/Data"), RequirePermission(Perm, PermissionAction.View)]
    public Task<IActionResult> LocationsData(string? view, string? tab, string? q, string? zone, string? kind, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => view == "zone"
            ? await Repo.GetZonesAsync(Wh, new SiteFilter(tab, q, page, size), ct)
            : await Repo.GetLocationsAsync(Wh, new SiteFilter(tab, q, page, size, zone, kind), ct));

    [HttpGet("Locations/Get"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> LocationsGet(string id, CancellationToken ct)
    {
        var d = TryKey(id, 'Z', out var z) ? await Repo.GetZoneAsync(Wh, z, ct) : TryKey(id, 'L', out var l) ? await Repo.GetLocationAsync(Wh, l, ct) : null;
        return d is null ? NotFound(new { error = "ไม่พบโซน / ตำแหน่ง" }) : Json(d);
    }

    [HttpGet("Locations/History"), RequirePermission(Perm, PermissionAction.View)]
    public async Task<IActionResult> LocationsHistory(string id, CancellationToken ct) =>
        TryKey(id, 'Z', out var z) ? Json(await History("master.Zones", z, false, ct))
        : TryKey(id, 'L', out var l) ? Json(await History("master.Locations", l, false, ct)) : NotFound();

    // one save URL for the pane: body.kind picks zone or location
    [HttpPost("Locations/Save"), RequirePermission(Perm, PermissionAction.Edit)]
    public Task<IActionResult> LocationsSave([FromBody] JsonElement body, CancellationToken ct) =>
        Run(async () =>
        {
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var kind = body.TryGetProperty("kind", out var k) ? k.GetString() : null;
            return kind == "zone"
                ? new { id = "Z:" + await Repo.SaveZoneAsync(Wh, body.Deserialize<ZoneSave>(web) ?? throw new ArgumentException("ไม่มีข้อมูล"), _user.UserId, ct) }
                : new { id = "L:" + await Repo.SaveLocationAsync(Wh, body.Deserialize<LocSave>(web) ?? throw new ArgumentException("ไม่มีข้อมูล"), _user.UserId, ct) };
        });

    [HttpGet("Locations/Codes"), RequirePermission(Perm, PermissionAction.View)]
    public Task<IActionResult> LocationCodes(string? zone, CancellationToken ct) =>
        Run(async () => await Repo.GetLocationCodesAsync(Wh, zone ?? "", ct));

    [HttpPost("Locations/Generate"), RequirePermission(Perm, PermissionAction.Edit)]
    public Task<IActionResult> Generate([FromBody] GenRequest body, CancellationToken ct) =>
        Run(async () => new { created = await Repo.GenerateLocationsAsync(Wh, body, _user.UserId, ct) });

    [HttpPost("Locations/Bulk"), RequirePermission(Perm, PermissionAction.Edit)]
    public Task<IActionResult> Bulk([FromBody] BulkRequest body, CancellationToken ct) =>
        Run(async () => new { changed = await Repo.BulkLocationsAsync(Wh, body, _user.UserId, ct) });

    [HttpGet("Locations/Export"), RequirePermission(Perm, PermissionAction.Export)]
    public async Task<IActionResult> LocationsExport(string? tab, string? q, string? zone, string? kind, CancellationToken ct) =>
        Xlsx("Locations", new[] { "ตำแหน่ง", "โซน", "ชนิด", "สถานะ", "SKU", "ชื่อสินค้า", "Storer", "จำนวน", "จุได้", "LPN", "เต็ม %", "Lot", "เคลื่อนไหวล่าสุด" },
            (await Repo.GetLocationsAsync(Wh, new SiteFilter(tab, q, 1, 500, zone, kind), ct)).Items,
            x => new object?[] { x.Code, x.Zone, x.Kind, x.Status, x.Sku, x.Name, x.Owner, x.Qty, x.MaxQty, x.Lpn, x.Fill, x.Lot, x.LastMove });

    private FileContentResult Xlsx<T>(string sheet, string[] head, IEnumerable<T> rows, Func<T, object?[]> cells)
    {
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add(sheet);
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            var c = cells(x);
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{sheet.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }
}
