using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// PO document page (approved mockups 26 / 27 / 27b): list -> pane, header + OMS-style grid,
// quantities ordered / received / remaining in base + Pack Key units, linked receipts.
// Receiving itself happens on /Inbound/Receipts (the "receive this PO" button opens it).
[Authorize]
[Route("Inbound/PurchaseOrders")]
[RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class InboundPurchaseOrdersController : Controller
{
    private readonly IPoDocRepositoryFactory _docs;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InboundPurchaseOrdersController(IPoDocRepositoryFactory docs, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _docs = docs;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid UserId => _user.UserId ?? throw new InvalidOperationException("No user");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var (owners, suppliers, wh) = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.Owners = owners;
        ViewBag.Suppliers = suppliers;
        ViewBag.Warehouses = wh;
        ViewBag.CurrentWarehouseId = _user.WarehouseId;
        return View("~/Views/Inbound/PurchaseOrders.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? status, Guid? owner, Guid? supplier, Guid? wh, string? source,
        int page = 1, int size = 50, CancellationToken ct = default)
    {
        var f = new PoDocFilter(q, status, owner, supplier, wh, source, page, size);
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
        var receipts = await repo.GetReceiptsAsync(id, ct);
        return Json(new { doc, units, receipts });
    }

    // F2 product search + scan box (code / name / barcode), Storer's SKUs only.
    [HttpGet("Products")]
    public async Task<IActionResult> Products(Guid owner, string? q, int take = 50, CancellationToken ct = default)
    {
        var repo = _docs.For(TenantId);
        var rows = await repo.FindProductsAsync(owner, q, take, ct);
        var units = await repo.GetUnitsAsync(rows.Select(r => r.ProductId), ct);
        return Json(new { rows, units });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "inbound.PurchaseOrders", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Add)]
    public Task<IActionResult> Save([FromBody] PoDocEdit body, CancellationToken ct) =>
        Run(async () => new { id = await _docs.For(TenantId).SaveAsync(body, UserId, ct) });

    // Save then Draft -> Open (Ctrl+Enter on a draft).
    [HttpPost("Confirm")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Add)]
    public Task<IActionResult> Confirm([FromBody] PoDocEdit body, CancellationToken ct) =>
        Run(async () =>
        {
            var repo = _docs.For(TenantId);
            var id = await repo.SaveAsync(body, UserId, ct);
            await repo.ConfirmAsync(id, UserId, ct);
            return new { id };
        });

    public sealed record ReasonBody(string? Reason);

    [HttpPost("Cancel/{id:guid}")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] ReasonBody body, CancellationToken ct) =>
        Run(async () => { await _docs.For(TenantId).CancelAsync(id, body.Reason, UserId, ct); return new { id }; });

    [HttpPost("ShortClose/{id:guid}")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> ShortClose(Guid id, [FromBody] ReasonBody body, CancellationToken ct) =>
        Run(async () => { await _docs.For(TenantId).ShortCloseAsync(id, body.Reason ?? "", UserId, ct); return new { id }; });

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? status, Guid? owner, Guid? supplier, Guid? wh, string? source, CancellationToken ct)
    {
        var rows = (await _docs.For(TenantId).GetPagedAsync(new PoDocFilter(q, status, owner, supplier, wh, source, 1, 500), ct)).Items;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("PO");
        string[] head = { "เลขที่ PO", "สถานะ", "Storer", "ผู้ขาย", "ชื่อผู้ขาย", "คลังรับ", "วันที่สั่ง", "นัดส่ง", "ที่มา", "เลข PO ผู้ขาย", "รายการ", "สั่ง (ฐาน)", "รับแล้ว (ฐาน)", "ค้างรับ (ฐาน)" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.PoNumber; ws.Cell(r, 2).Value = x.Status; ws.Cell(r, 3).Value = x.OwnerCode; ws.Cell(r, 4).Value = x.SupplierCode;
            ws.Cell(r, 5).Value = x.SupplierName; ws.Cell(r, 6).Value = x.WarehouseCode; ws.Cell(r, 7).Value = x.OrderDate; ws.Cell(r, 8).Value = x.ExpectedDate;
            ws.Cell(r, 9).Value = x.Source; ws.Cell(r, 10).Value = x.ExternalRef; ws.Cell(r, 11).Value = x.LineCount; ws.Cell(r, 12).Value = x.OrderedBase;
            ws.Cell(r, 13).Value = x.ReceivedBase; ws.Cell(r, 14).Value = Math.Max(0, x.OrderedBase - x.ReceivedBase);
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"po-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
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
