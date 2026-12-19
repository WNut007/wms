using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Outbound;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Outbound orders on the new WMS shell (replaces the legacy /SalesOrders pages): list by work
// stage (KPI strip), right pane / full form, multi-select actions and batch allocation by
// criteria. Allocation / pick generation / cancel reuse the existing BLL services per order.
[Authorize]
[Route("Outbound/Orders")]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed partial class OutboundOrdersController : Controller
{
    private readonly ISoDocRepositoryFactory _docs;
    private readonly IAllocationService _alloc;
    private readonly IPickTaskService _pick;
    private readonly ISalesOrderService _so;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IAllocRoundRepositoryFactory _rounds;
    private readonly IAllocationRoundService _roundSvc;
    private readonly IConfiguration _config;
    private readonly IShipLoadRepositoryFactory _ship;

    public OutboundOrdersController(ISoDocRepositoryFactory docs, IAllocationService alloc, IPickTaskService pick, ISalesOrderService so,
        ITenantContext tenant, ICurrentUser user, IAllocRoundRepositoryFactory rounds, IAllocationRoundService roundSvc, IConfiguration config,
        IShipLoadRepositoryFactory ship)
    {
        _docs = docs; _alloc = alloc; _pick = pick; _so = so; _tenant = tenant; _user = user;
        _rounds = rounds; _roundSvc = roundSvc; _config = config; _ship = ship;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid UserId => _user.UserId ?? throw new InvalidOperationException("No user");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Lookups = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.LiveThreshold = LiveThreshold;
        return View("~/Views/Outbound/Orders.cshtml");
    }

    private SoFilter Filter(string? q, string? tab, Guid? owner, string? channel, string? carrier, string? due, int page, int size, string? sort) =>
        new(q, string.IsNullOrEmpty(tab) || tab == "all" ? "active" : tab, owner, channel, carrier, due, _user.WarehouseId, page, size, sort);

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? tab, Guid? owner, string? channel, string? carrier, string? due,
        int page = 1, int size = 50, string? sort = null, CancellationToken ct = default)
    {
        var f = Filter(q, tab, owner, channel, carrier, due, page, size, sort);
        var repo = _docs.For(TenantId);
        var paged = await repo.GetPagedAsync(f, ct);
        var counts = await repo.GetStatusCountsAsync(f, ct);
        return Json(new { paged.Items, paged.Total, paged.Page, paged.PageSize, paged.TotalPages, counts });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, [FromServices] WMS.BLL.Services.Inventory.ILotAttributeRulesService lotRules, CancellationToken ct)
    {
        var d = await _docs.For(TenantId).GetAsync(id, ct);
        if (d is null) return NotFound(new { error = "ไม่พบออเดอร์นี้" });
        // Column labels for the lot keys used on this order, from each product's lot template.
        foreach (var g in d.Lines.Where(l => l.Lot.Count > 0).GroupBy(l => (l.OwnerId, l.ProductId)))
        {
            var fields = await lotRules.GetFieldsAsync(TenantId, g.Key.OwnerId, g.Key.ProductId, ct);
            foreach (var key in g.SelectMany(l => l.Lot.Keys).Distinct())
                d.LotLabels.TryAdd(key, fields.FirstOrDefault(f => f.FieldKey == key)?.Label ?? WMS.Common.Inventory.LotCriteria.DefaultLabel(key));
        }
        return Json(d);
    }

    // Popover on a line's "free" figure: the lots that match its lot criteria (struck = cannot be allocated, with why).
    [HttpGet("LotMatches/{lineId:guid}")]
    public async Task<IActionResult> LotMatches(Guid lineId, CancellationToken ct) =>
        Json(await _docs.For(TenantId).GetLotMatchesAsync(lineId, ct));

    public sealed record BatchBody(Guid? OwnerId, string? Channel, string? Carrier, DateTime? ShipByUntil, bool OverdueOnly,
        string? OrderType, string? Sku, int? MinPriority, string? Order, bool FullOnly, Guid? ShopId = null, string? Province = null, string? FullMode = null);

    [HttpPost("BatchPreview")]
    public async Task<IActionResult> BatchPreview([FromBody] BatchBody b, CancellationToken ct)
    {
        if (_user.WarehouseId is not { } wh) return BadRequest(new { error = "เลือกคลังก่อน" });
        var res = await _docs.For(TenantId).PreviewBatchAsync(new SoBatchCriteria(wh, b.OwnerId, b.Channel, b.Carrier,
            b.ShipByUntil?.ToUniversalTime(), b.OverdueOnly, b.OrderType, b.Sku, b.MinPriority, b.Order, b.FullOnly, 500, b.ShopId,
            string.IsNullOrWhiteSpace(b.Province) ? null : b.Province, b.FullMode), ct);
        return Json(res);
    }

    public sealed record IdsBody(List<Guid> Ids, bool FullOnly = false, string? Reason = null);
    public sealed record ActResult(Guid Id, bool Ok, string Message);

    // One order at a time, each in its own transaction (the services own their scopes), so one
    // failure never rolls back the others. The client shows the per-order results.
    private async Task<IActionResult> Each(List<Guid> ids, Func<Guid, Task<string>> run)
    {
        var res = new List<ActResult>();
        foreach (var id in ids.Distinct().Take(500))
        {
            try { res.Add(new ActResult(id, true, await run(id))); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { res.Add(new ActResult(id, false, e.Message)); }
        }
        return Json(new { ok = res.Count(r => r.Ok), failed = res.Count(r => !r.Ok), results = res });
    }

    [HttpPost("Allocate")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Allocate([FromBody] IdsBody b, CancellationToken ct) => Each(b.Ids, async id =>
    {
        var r = await _alloc.AllocateAsync(TenantId, id, null, UserId, ct);
        return r.IsFullyAllocated ? "จัดสรรครบ" : $"จัดสรรได้ {r.FullyAllocatedLineCount}/{r.LineCount} รายการ";
    });

    public sealed record ReleaseBody(Guid Id, List<Guid> AllocationIds, string? Reason);

    // Delete chosen allocations (allocation tab): frees the stock and recomputes the order status.
    [HttpPost("ReleaseAllocations")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> ReleaseAllocations([FromBody] ReleaseBody b, [FromServices] IAllocationReleaseService svc, CancellationToken ct)
    {
        try
        {
            var r = await svc.ReleaseAsync(TenantId, b.Id, b.AllocationIds ?? new(), b.Reason, UserId, ct);
            return Json(new { ok = true, released = r.Released, quantity = r.ReleasedQuantity, status = r.Status });
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { ok = false, error = e.Message });
        }
    }

    [HttpPost("GeneratePick")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> GeneratePick([FromBody] IdsBody b, CancellationToken ct) => Each(b.Ids, async id =>
    {
        var r = await _pick.GenerateAsync(TenantId, id, UserId, ct);
        return "สร้างใบหยิบ " + r.PickNumber;
    });

    [HttpPost("Cancel")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Cancel([FromBody] IdsBody b, CancellationToken ct) => Each(b.Ids, async id =>
        await _so.CancelAsync(TenantId, id, UserId, ct) ? "ยกเลิกแล้ว" : "ยกเลิกไปแล้วก่อนหน้า");

    public sealed record ShipBody(List<Guid> Ids, string Method, string? Receiver, string? Note);

    // Packed orders handed over without a truck trip: customer pick-up, carrier collecting at the counter, own delivery.
    // Orders already in a load must ship with that load (or be taken out of it first).
    [HttpPost("ShipDirect")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> ShipDirect([FromBody] ShipBody b, CancellationToken ct)
    {
        var wh = _user.WarehouseId ?? Guid.Empty;
        var r = _ship.For(TenantId);
        var res = new List<ActResult>();
        foreach (var id in b.Ids.Distinct().Take(500))
        {
            var (no, err) = await r.ShipDirectAsync(wh, id, b.Method, b.Receiver, b.Note, UserId, ct);
            res.Add(new ActResult(id, err is null, err ?? "ส่งมอบแล้ว · " + no));
        }
        return Json(new { ok = res.Count(x => x.Ok), failed = res.Count(x => !x.Ok), results = res });
    }

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? tab, Guid? owner, string? channel, string? carrier, string? due,
        string? sort, string? ids, CancellationToken ct)
    {
        var pg = await _docs.For(TenantId).GetPagedAsync(Filter(q, tab, owner, channel, carrier, due, 1, WMS.DAL.Common.ExportLimit.Max, sort), ct); var rows = pg.Items; var total = pg.Total;
        if (!string.IsNullOrWhiteSpace(ids))
        {
            var set = ids.Split(',').Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).ToHashSet();
            rows = rows.Where(r => set.Contains(r.Id)).ToList(); total = rows.Count;
        }
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Orders");
        string[] head = { "เลขที่ SO", "สถานะ", "ช่องทาง", "ร้าน", "เลขออเดอร์ช่องทาง", "Storer", "ผู้รับ", "สั่งเมื่อ", "ส่งภายใน", "รายการ", "ชิ้น (ฐาน)", "จัดสรร (ฐาน)", "หยิบแล้ว (ฐาน)", "ขนส่ง" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var n = 2;
        foreach (var x in rows)
        {
            ws.Cell(n, 1).Value = x.SoNumber; ws.Cell(n, 2).Value = x.Status; ws.Cell(n, 3).Value = x.ChannelName; ws.Cell(n, 4).Value = x.ShopName;
            ws.Cell(n, 5).Value = x.ChannelOrderNo; ws.Cell(n, 6).Value = x.OwnerCode; ws.Cell(n, 7).Value = x.CustomerName;
            ws.Cell(n, 8).Value = x.OrderDate; ws.Cell(n, 9).Value = x.ShipByDeadline?.AddHours(7); ws.Cell(n, 10).Value = x.LineCount;
            ws.Cell(n, 11).Value = x.Ordered; ws.Cell(n, 12).Value = x.Allocated; ws.Cell(n, 13).Value = x.Picked; ws.Cell(n, 14).Value = x.Carrier;
            n++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, n, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"outbound-orders-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }
}
