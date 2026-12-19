using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.AdjustDocs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /Inventory/Adjust (real, replaces the stock-group mockup): multi-line adjustment documents with approval.
// Data: inventory.AdjustDocs + Lines (migration 108), AdjustDocRepository, AdjustDocService (rules there).
[Authorize]
[Route("Inventory/Adjust")]
[AutoValidateAntiforgeryToken]
public sealed class InventoryAdjustController : Controller
{
    private const string P = "INVENTORY.ADJUSTMENTS";
    private readonly IAdjustDocRepositoryFactory _repo;
    private readonly IAdjustDocService _svc;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryAdjustController(IAdjustDocRepositoryFactory repo, IAdjustDocService svc, ITenantContext tenant, ICurrentUser user)
    { _repo = repo; _svc = svc; _tenant = tenant; _user = user; }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private Guid Uid => _user.UserId ?? throw new ArgumentException("ไม่พบผู้ใช้");
    private IAdjustDocRepository Repo => _repo.For(TenantId);
    private bool IsManager => _user.Roles.Any(r => r is "MANAGER" or "ADMIN");

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = ex.Message }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 547 or >= 50000)
        { return BadRequest(new { error = "ปรับยอดไม่ได้: บางรายการจะติดลบหรือน้อยกว่าที่จองให้ออเดอร์ไว้ · ตรวจคงเหลือแล้วแก้ใบใหม่" }); }
    }

    [HttpGet(""), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Owners = _user.WarehouseId is { } w ? await Repo.OwnersAsync(w, ct) : Array.Empty<AdjOwner>();
        ViewBag.LeadLimit = _svc.LeadLimit;
        return View("~/Views/Inventory/Adjust.cshtml");
    }

    [HttpGet("Data"), RequirePermission(P, PermissionAction.View)]
    public Task<IActionResult> Data(string tab = "all", string? q = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => await Repo.ListAsync(Wh, tab, q, page, size, ct));

    [HttpGet("Get/{id:guid}"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var r = Repo;
        var h = await r.GetHeadAsync(Wh, id, ct);
        if (h is null) return NotFound(new { error = "ไม่พบใบปรับยอด" });
        var lines = await r.GetLinesAsync(id, ct);
        var me = _user.UserId;
        var mine = h.CreatedBy == me || h.SubmittedBy == me;
        var value = h.Status is "Draft" or "Rejected" ? lines.Sum(l => Math.Abs(l.Delta) * l.Cost) : h.TotalValue;
        return Json(new
        {
            id, head = h, mine, limit = _svc.LeadLimit,
            canDecide = h.Status == "Pending" && !mine && (h.NeedLevel != "manager" || IsManager),
            sum = new { plus = lines.Where(l => l.Delta > 0).Sum(l => l.Delta), minus = lines.Where(l => l.Delta < 0).Sum(l => l.Delta), value },
            lines = lines.Select(l => new { l.Id, stockId = l.StockId, l.Loc, l.Sku, l.Name, l.Uom, l.Lot, l.Exp, l.Lpn, l.SystemQty, l.OnHand, l.Alloc, l.Delta, l.Notes, l.Cost }),
        });
    }

    // Adjustment document on the shared print template (per-Storer form when the Storer has one).
    [HttpGet("Print/{id:guid}"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Print(Guid id, string? paper, string? density, bool? auto,
        [FromServices] WMS.Web.Services.Printing.PrintDocService print, CancellationToken ct)
    {
        var r = Repo;
        var h = await r.GetHeadAsync(Wh, id, ct);
        if (h is null) return NotFound();
        var lines = await r.GetLinesAsync(id, ct);
        var form = await print.FormAsync(WMS.Web.Services.Printing.PrintForms.Adjust, h.OwnerId, WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(Wh, $"{Request.Scheme}://{Request.Host}/Inventory/Adjust?id={id}", null, false, auto == true, ct);
        return View("~/Views/Print/Adjust.cshtml", new WMS.Web.Services.Printing.AdjustPrintModel(form, head, h, lines));
    }

    [HttpGet("Stock"), RequirePermission(P, PermissionAction.View)]
    public Task<IActionResult> Stock(Guid owner, string? q = null, Guid? doc = null, CancellationToken ct = default) =>
        Run(async () => await Repo.StockAsync(Wh, owner, q, doc, ct));

    public sealed record LineBody(Guid StockId, decimal Delta, string? Notes);
    public sealed record SaveBody(Guid? Id, string Reason, Guid OwnerId, string? RefDoc, string? Notes, List<LineBody>? Lines);
    public sealed record ReasonBody(string? Reason);

    [HttpPost("Save"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Save([FromBody] SaveBody b, CancellationToken ct) => Run(async () =>
    {
        var h = new AdjHead { Reason = b.Reason ?? "", OwnerId = b.OwnerId, RefDoc = b.RefDoc, Notes = b.Notes };
        var lines = (b.Lines ?? new()).Select(l => new AdjLineIn(l.StockId, l.Delta, l.Notes)).ToList();
        var r = await _svc.SaveAsync(TenantId, Wh, b.Id, h, lines, Uid, ct);
        return new { id = r.Id, no = r.No, lines = r.Lines };
    });

    [HttpPost("Submit/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Submit(Guid id, CancellationToken ct) => Run(async () => new { level = await _svc.SubmitAsync(TenantId, Wh, id, Uid, ct) });

    [HttpPost("Approve/{id:guid}"), RequirePermission(P, PermissionAction.Approve)]
    public Task<IActionResult> Approve(Guid id, CancellationToken ct) => Run(async () => { await _svc.ApproveAsync(TenantId, Wh, id, Uid, _user.Roles.ToList(), ct); return new { ok = true }; });

    [HttpPost("Reject/{id:guid}"), RequirePermission(P, PermissionAction.Approve)]
    public Task<IActionResult> Reject(Guid id, [FromBody] ReasonBody b, CancellationToken ct) => Run(async () => { await _svc.RejectAsync(TenantId, Wh, id, b.Reason ?? "", Uid, ct); return new { ok = true }; });

    [HttpPost("Cancel/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct) => Run(async () => { await _svc.CancelAsync(TenantId, Wh, id, Uid, ct); return new { ok = true }; });

    [HttpGet("Export"), RequirePermission(P, PermissionAction.Export)]
    public async Task<IActionResult> Export(string tab = "all", string? q = null, CancellationToken ct = default)
    {
        if (_user.WarehouseId is not { } w) return BadRequest();
        var pg = await Repo.ListAsync(w, tab, q, 1, WMS.DAL.Common.ExportLimit.Max, ct); var rows = pg.Items;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("ใบปรับยอด");
        var head = new[] { "เลขที่", "สถานะ", "เหตุผล", "Storer", "อ้างอิง", "รายการ", "เพิ่ม", "ลด", "มูลค่า (บาท)", "ผู้ขอ", "ขอเมื่อ", "ผู้อนุมัติ", "ตัดสินเมื่อ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            var c = new object?[] { x.No, x.Status, x.Reason, x.Owner, x.RefDoc, x.Lines, x.Plus, x.Minus, x.Value, x.By, x.At.AddHours(7), x.Approver, x.DecidedAt?.AddHours(7) };
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, pg.Total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"adjust-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }
}
