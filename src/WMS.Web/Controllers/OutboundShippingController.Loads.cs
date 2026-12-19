using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.Web.Controllers;

// Truck trips: list/pane, create dialog, scan screen, manifest, close / depart / cancel.
public sealed partial class OutboundShippingController
{
    [HttpGet("Outbound/Loads")]
    public async Task<IActionResult> Loads(CancellationToken ct)
    {
        var r = Repo; await r.EnsureShipmentsAsync(Wh, ct); await PageBagAsync(r, ct);
        return View("~/Views/Outbound/Loads.cshtml");
    }

    private static object LoadRow(LoadRowDto l) => new
    {
        id = l.Id, no = l.No, status = l.Status, dockId = l.DockId, dock = l.Dock ?? "", carrier = l.Carrier, kind = l.Kind, route = l.Route,
        plate = l.Plate ?? "", driver = l.Driver ?? "", phone = l.Phone ?? "", seal = l.Seal, cutOff = l.CutOff, createdAt = l.CreatedAt,
        startedAt = l.StartedAt, closedAt = l.ClosedAt, departedAt = l.DepartedAt, ships = l.Ships, cartons = l.Cartons, loaded = l.Loaded,
        weight = l.Weight, cod = l.Cod,
    };

    private async Task<object?> LoadDetailAsync(IShipLoadRepository r, Guid id, CancellationToken ct)
    {
        var l = await r.GetLoadAsync(Wh, id, ct);
        if (l is null) return null;
        var ships = await r.GetLoadShipsAsync(Wh, id, ct);
        var cartons = await r.GetCartonsAsync(Wh, null, id, ct);
        var ev = new List<object> { new { at = l.CreatedAt, who = l.CreatedBy, what = $"สร้างรอบรถ · {(l.Dock is null ? "ยังไม่ระบุช่องโหลด" : "ช่องโหลด " + l.Dock)} · {l.Carrier}" } };
        if (l.StartedAt is { } st) ev.Add(new { at = st, who = l.StartedBy, what = "เริ่มสแกนโหลดขึ้นรถ " + l.Plate });
        if (l.ClosedAt is { } cl) ev.Add(new { at = cl, who = l.ClosedBy, what = "ปิดรถ" + (l.Seal is null ? "" : " · ซีล " + l.Seal) });
        if (l.DepartedAt is { } dp) ev.Add(new { at = dp, who = l.DepartedBy, what = $"คนขับ {l.Driver} เซ็นรับของ รถออกจากคลัง" });
        if (l.CancelledAt is { } cc) ev.Add(new { at = cc, who = (string?)null, what = "ยกเลิกรอบรถ" + (l.CancelReason is null ? "" : ": " + l.CancelReason) });
        return new
        {
            id = l.Id, head = LoadRow(l), ships = ships.Select(ShipRow),
            cartons = cartons.Select(c => new
            {
                no = c.No, so = c.So, tracking = c.Tracking, customer = c.Customer ?? "", province = c.Province ?? "", weight = c.Weight, box = c.Box ?? "",
                loadedAt = c.LoadedAt, loadedBy = c.LoadedBy, shipId = c.ShipmentId,
            }),
            events = ev,
        };
    }

    private static readonly Dictionary<string, string[]> LTabs = new()
    {
        ["today"] = new[] { "Planned", "Loading", "Closed", "Departed" }, ["plan"] = new[] { "Planned" }, ["run"] = new[] { "Loading" },
        ["closed"] = new[] { "Closed" }, ["gone"] = new[] { "Departed" }, ["cancel"] = new[] { "Cancelled" },
    };

    [HttpGet("Outbound/Loads/Data")]
    public async Task<IActionResult> LoadData(string? tab, string? q, string? carrier, Guid? dock, int page = 1, int size = 50, CancellationToken ct = default)
    {
        size = Math.Clamp(size, 10, 200); page = Math.Max(1, page);
        var (rows, total, counts) = await Repo.ListLoadAsync(new LoadFilter(Wh, tab is not null && LTabs.TryGetValue(tab, out var st) ? st : null, q, carrier, dock, page, size), ct);
        return Json(new
        {
            items = rows.Select(LoadRow), total, page, pageSize = size, totalPages = Math.Max(1, (total + size - 1) / size),
            counts = counts.Select(c => new { status = c.Status, count = c.Count }),
        });
    }

    [HttpGet("Outbound/Loads/Get/{id:guid}")]
    public async Task<IActionResult> LoadGet(Guid id, CancellationToken ct)
    {
        var d = await LoadDetailAsync(Repo, id, ct);
        return d is null ? NotFound(new { error = "ไม่พบรอบรถ" }) : Json(d);
    }

    // "16:00" (warehouse time, UTC+7) today -> UTC.
    private static DateTime? CutOffUtc(string? hhmm)
    {
        if (string.IsNullOrWhiteSpace(hhmm) || !TimeSpan.TryParseExact(hhmm, @"hh\:mm", CultureInfo.InvariantCulture, out var t)) return null;
        return Local(DateTime.UtcNow).Date.Add(t).AddHours(-7);
    }

    private static string CarrierOf(string? kind, string? carrier) => kind == "route" ? ShipLoadRepository.OwnTruck : (carrier ?? "").Trim();

    [HttpGet("Outbound/Loads/Preview")]
    public async Task<IActionResult> LoadPreview(string? kind, string? carrier, string? cut, string? take, CancellationToken ct)
    {
        var c = CarrierOf(kind, carrier);
        var x = c == "" ? new List<ShipRowDto>() : (await Repo.ReadyForAsync(Wh, c, take == "cut" ? CutOffUtc(cut) : null, ct)).ToList();
        if (take == "none") x.Clear();
        return Json(new { ships = x.Count, cartons = x.Sum(s => s.Cartons), weight = x.Sum(s => s.Weight), cod = x.Sum(s => s.Cod), rows = x.Take(50).Select(ShipRow) });
    }

    [HttpGet("Outbound/Loads/Open")]
    public async Task<IActionResult> OpenLoads(string? carrier, CancellationToken ct) =>
        Json((await Repo.OpenLoadsAsync(Wh, carrier, ct)).Select(LoadRow));

    public sealed record CreateLoadBody(string? Kind, string? Carrier, string? Route, Guid? DockId, string? Plate, string? Driver, string? Phone, string? Cut, string? Take);

    [HttpPost("Outbound/Loads/Create")]
    public async Task<IActionResult> LoadCreate([FromBody] CreateLoadBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        var kind = b.Kind == "route" ? "route" : "carrier";
        var carrier = CarrierOf(kind, b.Carrier);
        if (carrier == "") return Bad("เลือกขนส่ง");
        if (kind == "route" && string.IsNullOrWhiteSpace(b.Route)) return Bad("ใส่เส้นทางของรถบริษัท");
        var l = new LoadRowDto { Kind = kind, Carrier = carrier, Route = kind == "route" ? b.Route : null, DockId = b.DockId, Plate = b.Plate, Driver = b.Driver, Phone = b.Phone, CutOff = CutOffUtc(b.Cut) };
        var id = await Repo.CreateLoadAsync(Wh, l, b.Take is "cut" or "none" ? b.Take : "all", UserId, ct);
        return Json(new { id, no = l.No });
    }

    public sealed record LoadSaveBody(Guid Id, Guid? DockId, string? Plate, string? Driver, string? Phone, string? Seal);

    [HttpPost("Outbound/Loads/Save")]
    public async Task<IActionResult> LoadSave([FromBody] LoadSaveBody b, CancellationToken ct)
    {
        var err = await Repo.UpdateLoadAsync(Wh, b.Id, b.DockId, b.Plate, b.Driver, b.Phone, b.Seal, UserId, ct);
        return err is null ? Json(new { id = b.Id }) : Bad(err);
    }

    public sealed record LoadActBody(Guid Id, Guid? ShipId, string? Code, string? Seal, string? Reason);

    [HttpPost("Outbound/Loads/Remove")]
    public async Task<IActionResult> LoadRemove([FromBody] LoadActBody b, CancellationToken ct)
    {
        if (b.ShipId is not { } sid) return Bad("เลือกออเดอร์");
        var err = await Repo.RemoveFromLoadAsync(Wh, b.Id, sid, UserId, ct);
        return err is null ? Json(new { ok = true }) : Bad(err);
    }

    [HttpPost("Outbound/Loads/Scan")]
    public async Task<IActionResult> LoadScanPost([FromBody] LoadActBody b, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(b.Code)) return Json(new { kind = "err", title = "สแกนว่าง", detail = "" });
        var r = Repo; var res = await r.ScanAsync(Wh, b.Id, b.Code, UserId, ct);
        return Json(new { kind = res.Kind, title = res.Title, detail = res.Detail, carton = res.CartonNo, so = res.So, added = res.Added, load = await LoadDetailAsync(r, b.Id, ct) });
    }

    [HttpPost("Outbound/Loads/Unscan")]
    public async Task<IActionResult> LoadUnscan([FromBody] LoadActBody b, CancellationToken ct)
    {
        var r = Repo; var res = await r.UnscanAsync(Wh, b.Id, b.Code ?? "", UserId, ct);
        return Json(new { kind = res.Kind, title = res.Title, detail = res.Detail, carton = res.CartonNo, load = await LoadDetailAsync(r, b.Id, ct) });
    }

    [HttpPost("Outbound/Loads/Close")]
    public async Task<IActionResult> LoadClose([FromBody] LoadActBody b, CancellationToken ct)
    {
        var (removed, err) = await Repo.CloseLoadAsync(Wh, b.Id, b.Seal, UserId, ct);
        return err is null ? Json(new { removed }) : Bad(err);
    }

    [HttpPost("Outbound/Loads/Depart")]
    public async Task<IActionResult> LoadDepart([FromBody] LoadActBody b, CancellationToken ct)
    {
        var err = await Repo.DepartAsync(Wh, b.Id, UserId, ct);
        return err is null ? Json(new { ok = true }) : Bad(err);
    }

    [HttpPost("Outbound/Loads/Cancel")]
    public async Task<IActionResult> LoadCancel([FromBody] LoadActBody b, CancellationToken ct)
    {
        var err = await Repo.CancelLoadAsync(Wh, b.Id, b.Reason, UserId, ct);
        return err is null ? Json(new { ok = true }) : Bad(err);
    }

    [HttpGet("Outbound/Loads/Scan/{id:guid}")]
    public async Task<IActionResult> Scan(Guid id, CancellationToken ct)
    {
        var d = await LoadDetailAsync(Repo, id, ct);
        if (d is null) return NotFound();
        ViewBag.WarehouseCode = WhCode;
        ViewBag.Load = System.Text.Json.JsonSerializer.Serialize(d, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return View("~/Views/Outbound/LoadScan.cshtml");
    }

    [HttpGet("Outbound/Loads/Manifest/{id:guid}")]
    public async Task<IActionResult> Manifest(Guid id, string? paper, string? density, bool? auto,
        [FromServices] WMS.Web.Services.Printing.PrintDocService print, CancellationToken ct)
    {
        var r = Repo; var l = await r.GetLoadAsync(Wh, id, ct);
        if (l is null) return NotFound();
        var ships = (await r.GetLoadShipsAsync(Wh, id, ct)).ToDictionary(s => s.Id);
        var cartons = await r.GetCartonsAsync(Wh, null, id, ct);
        var m = new LoadManifest(l.No, WhCode, l.Dock ?? "—", l.Carrier + (l.Route is null ? "" : " · " + l.Route), l.Plate ?? "—", l.Driver ?? "—", l.Phone ?? "", l.Seal,
            l.CutOff, l.ClosedAt ?? DateTime.UtcNow,
            cartons.Select(c => new LoadManifestLine(c.No, c.So, c.Tracking ?? "", c.Customer ?? "", c.Province ?? "", c.Weight,
                ships.TryGetValue(c.ShipmentId, out var s) ? s.Cod : 0, c.LoadedAt != null)).ToList());
        // A load mixes Storers, so the manifest uses the warehouse standard form only.
        var form = await print.FormAsync(WMS.Web.Services.Printing.PrintForms.Manifest, null, WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(Wh == Guid.Empty ? null : Wh, $"{Request.Scheme}://{Request.Host}/Outbound/Loads/Scan/{id}", null, false, auto == true, ct);
        return View("~/Views/Print/Manifest.cshtml", new WMS.Web.Services.Printing.ManifestPrintModel(form, head, m));
    }
}
