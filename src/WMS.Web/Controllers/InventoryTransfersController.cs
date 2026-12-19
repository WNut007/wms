using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inventory.TransferDocs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Transfer document page (approved mockups 12 / 13 / 23): list -> right pane (compact / full),
// header box + OMS-style line grid + F2 stock picker. Saving a Draft goes through
// ITransferDocRepository; every workflow step after that (submit, approve, dispatch, receive,
// cancel, lost) goes through the existing ITransferOrderService so stock + audit rules stay in one place.
[Authorize]
[Route("Inventory/Transfers")]
[RequirePermission("INVENTORY.TRANSFERS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class InventoryTransfersController : Controller
{
    public static readonly (string Code, string Label)[] Reasons =
    {
        ("Replenish", "เติมสต็อกสาขา (Replenish)"), ("Rebalance", "ปรับสมดุลสต็อก (Rebalance)"),
        ("CustomerOrder", "ตามออเดอร์ลูกค้า"), ("Other", "อื่น ๆ"),
    };

    private readonly ITransferDocRepositoryFactory _docs;
    private readonly ITransferOrderService _svc;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryTransfersController(ITransferDocRepositoryFactory docs, ITransferOrderService svc,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _docs = docs;
        _svc = svc;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid UserId => _user.UserId ?? throw new InvalidOperationException("No user");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var (wh, owners) = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.Warehouses = wh;
        ViewBag.Owners = owners;
        ViewBag.CurrentWarehouseId = _user.WarehouseId;
        return View("~/Views/Inventory/Transfers.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? status, Guid? owner, Guid? from, Guid? to,
        int page = 1, int size = 50, CancellationToken ct = default)
    {
        var f = new TransferDocFilter(q, status, owner, from, to, page, size);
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

    [HttpGet("Locations/{warehouseId:guid}")]
    public async Task<IActionResult> Locations(Guid warehouseId, CancellationToken ct) =>
        Json(await _docs.For(TenantId).GetLocationsAsync(warehouseId, ct));

    // F2 stock picker + scan box. Only the Storer's stock in the source warehouse.
    [HttpGet("Stock")]
    public async Task<IActionResult> Stock(Guid warehouse, Guid owner, string? q, Guid? zone, string? loc,
        bool blocked = false, bool lpn = false, Guid? exclude = null, int take = 200, CancellationToken ct = default)
    {
        var (rows, units) = await _docs.For(TenantId).PickStockAsync(
            new StockPickFilter(warehouse, owner, q, zone, loc, blocked, lpn, exclude, take), ct);
        return Json(new { rows, units });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "inventory.TransferOrders", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Add)]
    public Task<IActionResult> Save([FromBody] TransferDocEdit body, CancellationToken ct) =>
        Run(async () => new { id = await _docs.For(TenantId).SaveDraftAsync(body, UserId, ct) });

    // Save (if Draft) then Draft -> Submitted in one click (Ctrl+Enter).
    [HttpPost("Submit")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Add)]
    public Task<IActionResult> Submit([FromBody] TransferDocEdit body, CancellationToken ct) =>
        Run(async () =>
        {
            var id = await _docs.For(TenantId).SaveDraftAsync(body, UserId, ct);
            await _svc.SubmitAsync(TenantId, id, UserId, ct);
            return new { id };
        });

    public sealed record ActionBody(string? Reason, List<LineQty>? Lines);
    public sealed record LineQty(Guid LineId, decimal Qty);

    [HttpPost("Approve/{id:guid}")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Approve)]
    public Task<IActionResult> Approve(Guid id, CancellationToken ct) =>
        Run(async () => { await _svc.ApproveAsync(TenantId, id, UserId, ct); return new { id }; });

    [HttpPost("Dispatch/{id:guid}")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Edit)]
    public Task<IActionResult> Dispatch(Guid id, [FromBody] ActionBody body, CancellationToken ct) =>
        Run(async () =>
        {
            var lines = (body.Lines ?? new()).Where(l => l.Qty > 0).Select(l => new DispatchLineRequest(l.LineId, l.Qty)).ToList();
            if (lines.Count == 0) throw new InvalidOperationException("ใส่จำนวนที่ส่งออกอย่างน้อย 1 รายการ");
            await _svc.DispatchAsync(TenantId, id, lines, UserId, ct);
            return new { id };
        });

    [HttpPost("Receive/{id:guid}")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Edit)]
    public Task<IActionResult> Receive(Guid id, [FromBody] ActionBody body, CancellationToken ct) =>
        Run(async () =>
        {
            var lines = (body.Lines ?? new()).Select(l => new ReceiveLineRequest(l.LineId, l.Qty)).ToList();
            await _svc.ReceiveAsync(TenantId, id, lines, UserId, ct);
            return new { id };
        });

    [HttpPost("Cancel/{id:guid}")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] ActionBody body, CancellationToken ct) =>
        Run(async () => { await _svc.CancelAsync(TenantId, id, body.Reason ?? "", UserId, ct); return new { id }; });

    [HttpPost("Lost/{id:guid}")]
    [RequirePermission("INVENTORY.TRANSFERS", PermissionAction.Edit)]
    public Task<IActionResult> Lost(Guid id, [FromBody] ActionBody body, CancellationToken ct) =>
        Run(async () => { await _svc.MarkLostAsync(TenantId, id, body.Reason ?? "", UserId, ct); return new { id }; });

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? status, Guid? owner, Guid? from, Guid? to, CancellationToken ct)
    {
        var pg = await _docs.For(TenantId).GetPagedAsync(new TransferDocFilter(q, status, owner, from, to, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Transfers");
        string[] head = { "เลขที่", "สถานะ", "จากคลัง", "ไปคลัง", "Storer", "เหตุผล", "วันส่ง", "คาดว่าถึง", "รายการ", "จำนวน (หน่วยฐาน)", "สร้างโดย", "สร้างเมื่อ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.TransferNumber; ws.Cell(r, 2).Value = x.Status; ws.Cell(r, 3).Value = x.FromWarehouseCode;
            ws.Cell(r, 4).Value = x.ToWarehouseCode; ws.Cell(r, 5).Value = x.OwnerCode; ws.Cell(r, 6).Value = x.Reason;
            ws.Cell(r, 7).Value = x.ShipDate; ws.Cell(r, 8).Value = x.ExpectedDate; ws.Cell(r, 9).Value = x.LineCount;
            ws.Cell(r, 10).Value = x.TotalBase; ws.Cell(r, 11).Value = x.RequestedByName; ws.Cell(r, 12).Value = x.RequestedAt;
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"transfers-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    private async Task<IActionResult> Run(Func<Task<object>> work)
    {
        try { return Json(await work()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = Thai(ex.Message) });
        }
    }

    // Service messages are English; map the common ones for the operator.
    private static string Thai(string m) =>
        m.Contains("self-approved", StringComparison.OrdinalIgnoreCase)
            || (m.Contains("approver", StringComparison.OrdinalIgnoreCase) && m.Contains("requester", StringComparison.OrdinalIgnoreCase))
            ? "ผู้อนุมัติต้องไม่ใช่คนเดียวกับผู้สร้างใบโอน"
        : m.Contains("insufficient", StringComparison.OrdinalIgnoreCase) || m.Contains("negative", StringComparison.OrdinalIgnoreCase)
            ? "สต็อกต้นทางไม่พอ (อาจถูกหยิบหรือย้ายไปแล้ว)"
        : m.Contains("reason is required", StringComparison.OrdinalIgnoreCase) ? "ใส่เหตุผล"
        : m.StartsWith("Cannot ", StringComparison.Ordinal) || m.Contains("concurrent", StringComparison.OrdinalIgnoreCase)
            ? "ทำรายการนี้ไม่ได้ในสถานะปัจจุบัน (ใบโอนอาจถูกเปลี่ยนไปแล้ว ลองเปิดใหม่)"
        : m;
}
