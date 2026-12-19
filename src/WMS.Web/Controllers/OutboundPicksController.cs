using WMS.Web.Services.Wms;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.BLL.Services.Outbound.Picking;
using WMS.BLL.Strategies.Outbound;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Serials;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Pick jobs (Nut007 2026-12-16): one order or many orders picked in one walk, lines in location sequence,
// sorted to totes. Built from allocated orders with a Picking Strategy; the job records the strategy used.
//   GET  /Outbound/Picks                 page
//   GET  Data / Get/{id}                 list + pane
//   GET  Sources                         channels / carriers of orders waiting for a pick job (dialog filters)
//   GET  Preview  POST Create            generate dialog
//   POST Assign / Cancel / Confirm / Reallocate
//   GET  Print/{id}?mode=batch|order&brk=true   printable pick sheet
[Authorize]
[Route("Outbound/Picks")]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed partial class OutboundPicksController : Controller
{
    private readonly IPickWaveRepositoryFactory _repo;
    private readonly IPickWaveService _svc;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly ISerialScanService _serials;
    private readonly ISerialScanRepositoryFactory _serialRepo;

    public OutboundPicksController(IPickWaveRepositoryFactory repo, IPickWaveService svc, ITenantContext tenant, ICurrentUser user,
        ISerialScanService serials, ISerialScanRepositoryFactory serialRepo, WMS.Web.Services.Printing.PrintDocService print)
    {
        _repo = repo; _svc = svc; _tenant = tenant; _user = user; _serials = serials; _serialRepo = serialRepo; _print = print;
    }

    private readonly WMS.Web.Services.Printing.PrintDocService _print;

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private Guid UserId => _user.UserId ?? Guid.Empty;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Pickers = (await repo.GetPickersAsync(ct)).Select(p => new { id = p.Id, name = p.Name }).ToList();
        ViewBag.Zones = Wh == Guid.Empty ? new List<string>() : (await repo.GetZonesAsync(Wh, ct)).ToList();
        return View("~/Views/Outbound/Picks.cshtml");
    }

    private static string MethodText(string m) => m switch
    {
        "single" => "ใบเดียว · หยิบแล้วแพ็กต่อเลย",
        "zone" => "แยกโซน · รวมที่จุดพักก่อนแพ็ก",
        _ => "รวมหลายออเดอร์ · คัดแยกลงตะกร้าขณะหยิบ",
    };

    private static object Row(WaveRow w) => new
    {
        id = w.Id, no = w.WaveNumber, type = w.Method, status = w.State, pickerId = w.AssignedTo, picker = w.AssignedName,
        orders = w.Orders, lines = w.Lines, qty = w.Qty, picked = w.Picked, locs = w.Locs, zones = w.Zones ?? "",
        channels = (w.Channels ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('|'))
            .Select(x => new { code = x[0], name = x.Length > 1 ? x[1] : x[0] }),
        carriers = (w.Carriers ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries),
        shipBy = w.ShipBy, firstSo = w.FirstSo, customer = w.Customer,
        createdAt = w.CreatedAt, startedAt = w.StartedAt, finishedAt = w.FinishedAt,
        short_ = w.ShortLines, strategy = w.StrategyCode ?? "STD", strategyName = w.StrategyName ?? "ค่าเริ่มต้นระบบ",
        shortMode = w.ShortMode, printMode = w.PrintMode, breakByOrder = w.BreakByOrder, route = w.Route, source = w.Source,
    };

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? tab, string? q, string? type, string? picker, string? zone, string? sort, int page = 1, int size = 50, CancellationToken ct = default)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        var repo = _repo.For(TenantId);
        var (r, counts) = await repo.ListWithCountsAsync(new WaveListFilter(Wh, tab, q, type, picker, zone, sort, page, size), ct);
        return Json(new
        {
            items = r.Items.Select(Row), total = r.Total, page = r.Page, pageSize = r.PageSize, totalPages = r.TotalPages,
            counts = counts.Select(c => new { status = c.Status, count = c.Count }),
        });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var w = await repo.GetAsync(id, Wh, ct);
        if (w is null) return NotFound(new { error = "ไม่พบงานหยิบ" });
        var tasks = await repo.GetTasksAsync(id, ct);
        var lines = WaveBuilder.Route(await repo.GetLinesAsync(id, ct), w.Route).ToList();
        var merged = Merge(lines);
        var sn = (await _serials.WaveNeedsAsync(TenantId, id, ct)).ToDictionary(n => n.LineId);

        var ev = new List<(DateTime At, string? Who, string What)>
        {
            (w.CreatedAt, w.Source == "round" ? "ระบบ (หลังรอบจัดสรร)" : w.CreatedByName, "สร้างงานหยิบ · " + MethodText(w.Method) + " · กลยุทธ์ " + (w.StrategyCode ?? "ค่าเริ่มต้นระบบ")),
        };
        if (w.AssignedAt is { } aa && w.AssignedName is not null) ev.Add((aa, null, "มอบหมายให้ " + w.AssignedName));
        if (w.StartedAt is { } s) ev.Add((s, w.AssignedName, "เริ่มหยิบ"));
        foreach (var t in tasks.Where(t => t.CompletedAt is not null))
            ev.Add((t.CompletedAt!.Value, t.CompletedByName, t.SoNumber + (t.Status == "Picked" ? " หยิบครบ" : " หยิบไม่ครบ")));
        if (w.CancelledAt is { } ca) ev.Add((ca, null, "ยกเลิก: " + w.CancelReason));

        return Json(new
        {
            id = w.Id, head = Row(w), method = MethodText(w.Method), note = w.CancelReason is null ? null : "ยกเลิก: " + w.CancelReason,
            lines = merged.Select(m => new
            {
                seq = m.Seq, loc = m.Loc, zone = m.Zone, code = m.Code, name = m.Name, unit = m.Unit, lot = m.Lot, exp = m.Exp,
                qty = m.Qty, picked = m.Picked, status = m.Status, reason = m.Reason,
                splits = m.Rows.Select(l => new
                {
                    tote = l.Tote ?? "", so = l.SoNumber, qty = l.ExpectedQuantity, picked = l.PickedQuantity ?? 0, lineId = l.LineId,
                    sn = sn.TryGetValue(l.LineId, out var x) ? new { have = x.Have, need = x.Expected, paste = x.AllowPaste, check = x.Check } : null,
                }),
            }),
            orders = tasks.Select(t => new
            {
                tote = t.Tote ?? "", so = t.SoNumber, soId = t.SalesOrderId, status = t.Status, channelCode = t.ChannelCode ?? "", channelName = t.ChannelName ?? "",
                customer = t.Customer ?? "", carrier = t.Carrier ?? "", shipBy = t.ShipBy, lines = t.Lines, qty = t.Qty, picked = t.Picked,
            }),
            events = ev.OrderByDescending(e => e.At).Select(e => new { at = e.At, who = e.Who ?? "", what = e.What }),
        });
    }

    // One pick point = one location + product + lot in route order; orders (totes) split under it.
    private sealed record Merged(int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, DateTime? Exp,
        decimal Qty, decimal Picked, string Status, string? Reason, List<WaveLineRow> Rows);

    private static List<Merged> Merge(List<WaveLineRow> routed)
    {
        var res = new List<Merged>();
        foreach (var g in routed.GroupBy(l => (l.LocationId, l.ProductId, l.LotId)))
        {
            var rows = g.ToList();
            var f = rows[0];
            var qty = rows.Sum(r => r.ExpectedQuantity);
            var picked = rows.Sum(r => r.PickedQuantity ?? 0);
            var status = rows.All(r => r.LineStatus == "Pending") ? "Pending"
                : rows.All(r => r.LineStatus == "Skipped") ? "Skipped"
                : rows.Any(r => r.LineStatus == "Pending") ? "Pending"
                : picked < qty ? "Short" : "Picked";
            res.Add(new Merged(res.Count + 1, f.LocationCode, f.ZoneCode ?? "", f.ProductCode, f.ProductName, f.UomCode ?? "", f.LotNumber, f.ExpiryDate,
                qty, picked, status, rows.Select(r => r.ShortPickReason).FirstOrDefault(x => x is not null), rows));
        }
        return res;
    }

    // Printable pick sheet on the shared print form (ตั้งค่า › แบบฟอร์มพิมพ์ · default compact half A4).
    // mode=batch: whole job in location sequence (brk -> a heading per order); mode=order: one page per order.
    // paper / density override the saved form for this print only. Per-Storer form when the job has one Storer.
    [HttpGet("Print/{id:guid}")]
    public async Task<IActionResult> Print(Guid id, string? mode, bool? brk, string? lang, string? paper, string? density, bool? auto, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var w = await repo.GetAsync(id, Wh, ct);
        if (w is null) return NotFound();
        var tasks = await repo.GetTasksAsync(id, ct);
        var raw = await repo.GetLinesAsync(id, ct);
        var forced = ProductNames.Pick(lang);
        foreach (var r in raw) r.ProductName = ProductNames.Doc(r.ProductName, r.ProductNameEn, forced ?? r.DocLanguage);
        var merged = Merge(WaveBuilder.Route(raw, w.Route).ToList());
        var lines = merged.SelectMany(m => m.Rows.Select(l => new PickSheetLine(m.Seq, m.Loc, m.Zone, m.Code, m.Name, m.Unit, m.Lot, m.Exp,
            l.Tote ?? "", l.SoNumber, l.ExpectedQuantity))).ToList();
        var sheet = new PickSheet(w.WaveNumber, (mode ?? w.PrintMode) == "order" ? "order" : "batch", brk ?? w.BreakByOrder, MethodText(w.Method),
            (w.StrategyCode ?? "STD") + " · " + (w.StrategyName ?? "ค่าเริ่มต้นระบบ"), w.AssignedName, w.CreatedAt,
            tasks.Where(t => t.Status != "Cancelled" || w.Status == "Cancelled")
                .Select(t => new PickSheetOrder(t.Tote ?? "", t.SoNumber, t.ChannelName ?? "", t.Customer ?? "", t.Carrier ?? "", t.ShipBy)).ToList(),
            merged.Select(m => new PickSheetMerged(m.Seq, m.Loc, m.Zone, m.Code, m.Name, m.Unit, m.Lot, m.Exp, m.Qty,
                string.Join("  ", m.Rows.Select(r => (string.IsNullOrEmpty(r.Tote) ? "" : r.Tote + " ×") + r.ExpectedQuantity.ToString("0.##"))))).ToList(),
            lines, User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value, forced);
        var owners = raw.Select(r => r.OwnerId).Distinct().ToList();
        var form = await _print.FormAsync(WMS.Web.Services.Printing.PrintForms.Pick, owners.Count == 1 ? owners[0] : null,
            WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await _print.HeaderAsync(Wh == Guid.Empty ? null : Wh, null, forced, false, auto == true, ct);
        return View("~/Views/Print/Pick.cshtml", new WMS.Web.Services.Printing.PickPrintModel(form, head, sheet));
    }

    [HttpGet("Sources")]
    public async Task<IActionResult> Sources(CancellationToken ct)
    {
        var c = await _repo.For(TenantId).GetCandidatesAsync(new WaveCandidateFilter(Wh, null, null, null, null, null, 5000), ct);
        return Json(new
        {
            orders = c.Count,
            channels = c.Where(x => x.ChannelCode is not null).GroupBy(x => x.ChannelCode!).Select(g => new { code = g.Key, name = g.First().ChannelName ?? g.Key, n = g.Count() }).OrderBy(x => x.name),
            carriers = c.Where(x => !string.IsNullOrEmpty(x.Carrier)).GroupBy(x => x.Carrier!).Select(g => new { name = g.Key, n = g.Count() }).OrderBy(x => x.name),
        });
    }

    public sealed record GenBody(Guid? StrategyId, string? Method, int? MaxOrders, int? MaxQty, bool? ByCarrier, bool? NoCross,
        string? Channel, string? Carrier, DateTime? Until, string? Kind, List<Guid>? Ids, Guid? PickerId);

    private WaveRequest Req(GenBody b) => new(Wh, b.StrategyId, string.IsNullOrEmpty(b.Method) ? null : b.Method, b.MaxOrders, b.MaxQty, b.ByCarrier, b.NoCross,
        b.Channel, b.Carrier, b.Until?.ToUniversalTime(), b.Kind, b.Ids, b.PickerId);

    [HttpPost("Preview")]
    public async Task<IActionResult> Preview([FromBody] GenBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        try
        {
            var p = await _svc.PreviewAsync(TenantId, Req(b), ct);
            var rows = p.Plans.Take(30).Select((x, i) => new
            {
                no = $"(ใหม่) {i + 1}", type = x.Method, orders = x.Orders.Count, qty = x.Qty, locs = x.Lines,
                zones = x.Zone ?? string.Join(",", x.Orders.SelectMany(o => (o.Zones ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct().OrderBy(z => z)),
                carrier = x.Carrier ?? (x.Orders.Select(o => o.Carrier).Distinct().Count() == 1 ? x.Orders[0].Carrier ?? "—" : "หลายขนส่ง"),
                strategy = x.Strategy.Code,
            });
            return Json(new { orders = p.Orders, lines = p.Lines, qty = p.Qty, jobs = p.Plans.Count, rows });
        }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPost("Create")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Create([FromBody] GenBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        try
        {
            var made = await _svc.CreateAsync(TenantId, Req(b), UserId, ct);
            return Json(new { jobs = made.Count, orders = made.Sum(m => m.Orders), first = made.FirstOrDefault()?.Id, numbers = made.Select(m => m.WaveNumber) });
        }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    public sealed record AssignBody(List<Guid> Ids, Guid? PickerId);

    [HttpPost("Assign")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Assign([FromBody] AssignBody b, CancellationToken ct) =>
        Json(new { n = await _repo.For(TenantId).AssignAsync(b.Ids ?? new(), Wh, b.PickerId, ct) });

    public sealed record CancelBody(List<Guid> Ids, string? Reason);

    [HttpPost("Cancel")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Cancel([FromBody] CancelBody b, CancellationToken ct)
    {
        int ok = 0; var errors = new List<string>();
        foreach (var id in b.Ids ?? new())
        {
            try { await _svc.CancelAsync(TenantId, Wh, id, string.IsNullOrWhiteSpace(b.Reason) ? "ยกเลิกจากหน้าหยิบสินค้า" : b.Reason, UserId, ct); ok++; }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { errors.Add(e.Message); }
        }
        if (ok == 0 && errors.Count > 0) return BadRequest(new { error = errors[0] });
        return Json(new { n = ok, errors });
    }

    public sealed record IdBody(Guid Id);

    [HttpPost("Confirm")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Confirm([FromBody] IdBody b, CancellationToken ct)
    {
        // Serial SKUs: every unit needs its serial before the whole job is confirmed as picked.
        var miss = (await _serials.WaveNeedsAsync(TenantId, b.Id, ct)).Where(n => n.Have < n.Expected).ToList();
        if (miss.Count > 0)
            return BadRequest(new { error = "ยังยิง Serial ไม่ครบ: " + string.Join(", ", miss.Take(5).Select(n => $"{n.ProductCode} {n.Have}/{n.Expected:0.##}"))
                + (miss.Count > 5 ? $" และอีก {miss.Count - 5} รายการ" : "") });
        try { return Json(new { n = await _svc.ConfirmAllAsync(TenantId, Wh, b.Id, UserId, ct) }); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPost("Reallocate")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Reallocate([FromBody] IdBody b, CancellationToken ct)
    {
        try { return Json(new { n = await _svc.ReallocateShortAsync(TenantId, Wh, b.Id, UserId, ct) }); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }
}

public sealed record PickSheet(string No, string Mode, bool Break, string Method, string Strategy, string? Picker, DateTime CreatedAt,
    List<PickSheetOrder> Orders, List<PickSheetMerged> Merged, List<PickSheetLine> Lines, string? Wh, string? Lang = null);
public sealed record PickSheetOrder(string Tote, string So, string Channel, string Customer, string Carrier, DateTime? ShipBy);
public sealed record PickSheetMerged(int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, DateTime? Exp, decimal Qty, string Totes);
public sealed record PickSheetLine(int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, DateTime? Exp, string Tote, string So, decimal Qty);
