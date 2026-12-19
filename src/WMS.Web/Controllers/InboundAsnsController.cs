using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// ASN page (approved mockup 33, Nut007: one ASN may cover many POs -> PO line per ASN line).
// List -> pane: header (Storer, supplier, warehouse, expected arrival, supplier DN, vehicle) + lines by LPN,
// each line picked from an open PO line (F2). Draft -> confirm (Expected) -> receive on /Inbound/Receipts (mode ASN).
[Authorize]
[Route("Inbound/Asns")]
[RequirePermission("INBOUND.RECEIVING", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class InboundAsnsController : Controller
{
    private readonly IAsnDocRepositoryFactory _docs;
    private readonly IPoDocRepositoryFactory _po;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InboundAsnsController(IAsnDocRepositoryFactory docs, IPoDocRepositoryFactory po, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _docs = docs;
        _po = po;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid UserId => _user.UserId ?? throw new InvalidOperationException("No user");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var (owners, suppliers, wh) = await _po.For(TenantId).GetLookupsAsync(ct);
        ViewBag.Owners = owners;
        ViewBag.Suppliers = suppliers;
        ViewBag.Warehouses = wh;
        ViewBag.CurrentWarehouseId = _user.WarehouseId;
        return View("~/Views/Inbound/Asns.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? status, Guid? owner, Guid? supplier, Guid? wh, int page = 1, int size = 50, CancellationToken ct = default)
    {
        var f = new AsnFilter(q, status, owner, supplier, wh, page, size);
        var repo = _docs.For(TenantId);
        var paged = await repo.GetPagedAsync(f, ct);
        var counts = await repo.GetStatusCountsAsync(f, ct);
        return Json(new { paged.Items, paged.Total, paged.Page, paged.PageSize, paged.TotalPages, counts });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var repo = _docs.For(TenantId);
        var doc = await repo.GetAsync(id, ct);
        if (doc is null) return NotFound();
        var units = await repo.GetUnitsAsync(doc.Lines.Select(l => l.ProductId), ct);
        return Json(new { doc, units });
    }

    // F2: open PO lines of the Storer + warehouse (+ supplier) still free to announce.
    [HttpGet("PoLines")]
    public async Task<IActionResult> PoLines(Guid owner, Guid wh, Guid? supplier, Guid? asn, string? q, int take = 300, CancellationToken ct = default)
    {
        var repo = _docs.For(TenantId);
        var rows = await repo.PoLinesAsync(owner, wh, supplier, asn, q, take, ct);
        var units = await repo.GetUnitsAsync(rows.Select(r => r.ProductId), ct);
        return Json(new { rows, units });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "inbound.Asns", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> Save([FromBody] AsnEdit body, CancellationToken ct) =>
        Run(async () => new { id = await _docs.For(TenantId).SaveAsync(body, UserId, ct) });

    // Save then Draft -> Expected (Ctrl+Enter on a draft).
    [HttpPost("Confirm")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> Confirm([FromBody] AsnEdit body, CancellationToken ct) =>
        Run(async () =>
        {
            var repo = _docs.For(TenantId);
            var id = await repo.SaveAsync(body, UserId, ct);
            if (body.Status == "Draft") await repo.ConfirmAsync(id, UserId, ct);
            return new { id };
        });

    public sealed record ReasonBody(string? Reason);

    [HttpPost("Cancel/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] ReasonBody body, CancellationToken ct) =>
        Run(async () => { await _docs.For(TenantId).CancelAsync(id, body.Reason, UserId, ct); return new { id }; });

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? status, Guid? owner, Guid? supplier, Guid? wh, CancellationToken ct)
    {
        var pg = await _docs.For(TenantId).GetPagedAsync(new AsnFilter(q, status, owner, supplier, wh, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("ASN");
        string[] head = { "เลขที่ ASN", "สถานะ", "Storer", "ผู้ขาย", "เลข ASN ผู้ขาย", "คลัง", "นัดถึง", "PO", "LPN", "รายการ", "จำนวน (ฐาน)", "รับแล้ว (ฐาน)" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.AsnNumber; ws.Cell(r, 2).Value = x.Status; ws.Cell(r, 3).Value = x.OwnerCode; ws.Cell(r, 4).Value = x.SupplierCode;
            ws.Cell(r, 5).Value = x.SupplierRef; ws.Cell(r, 6).Value = x.WarehouseCode; ws.Cell(r, 7).Value = x.ExpectedAt; ws.Cell(r, 8).Value = x.PoNumbers;
            ws.Cell(r, 9).Value = x.LpnCount; ws.Cell(r, 10).Value = x.LineCount; ws.Cell(r, 11).Value = x.QtyBase; ws.Cell(r, 12).Value = x.ReceivedBase;
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"asn-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    private async Task<IActionResult> Run(Func<Task<object>> work)
    {
        try { return Json(await work()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
