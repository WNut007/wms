using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using WMS.Web.Services.Inbound;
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
    private readonly IReceiptDocRepositoryFactory _receipts;
    private readonly IMemoryCache _cache;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InboundPurchaseOrdersController(IPoDocRepositoryFactory docs, IReceiptDocRepositoryFactory receipts, IMemoryCache cache,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _docs = docs;
        _receipts = receipts;
        _cache = cache;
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

    // Virtual kit picked in an inbound entry row: its active BOM components (+ their units) to explode into.
    // Shared by PO, ASN and receipt pages.
    [HttpGet("KitParts")]
    public async Task<IActionResult> KitParts(Guid owner, Guid kit, CancellationToken ct = default)
    {
        var repo = _docs.For(TenantId);
        var parts = await repo.GetKitPartsAsync(owner, kit, ct);
        if (parts.Count == 0) return BadRequest(new { error = "ชุดเสมือนนี้ยังไม่มี BOM ที่ใช้งาน · ตั้ง BOM ที่หน้า SKU ก่อน" });
        var units = await repo.GetUnitsAsync(parts.Select(p => p.ProductId), ct);
        return Json(new { parts, units });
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

    // PO pane hint (mockup 36): posted blind receipts of this Storer + warehouse with SKUs of this PO not linked yet.
    [HttpGet("Unlinked/{id:guid}")]
    public async Task<IActionResult> Unlinked(Guid id, CancellationToken ct) =>
        Json(await _receipts.For(TenantId).UnlinkedForPoAsync(id, ct));

    // ---------- Excel import (mockups 31 / 32): check first, then apply ----------

    [HttpGet("ImportTemplate")]
    public IActionResult ImportTemplate() =>
        File(PoImport.Template(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "po-import-template.xlsx");

    private string CacheKey(string token) => $"po-import:{TenantId:N}:{UserId:N}:{token}";

    [HttpPost("ImportCheck")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Add)]
    [RequestSizeLimit(11 * 1024 * 1024)]
    public Task<IActionResult> ImportCheck(IFormFile? file, bool confirm = false, bool replace = false, CancellationToken ct = default) =>
        Run(async () =>
        {
            if (file is null || file.Length == 0) throw new InvalidOperationException("เลือกไฟล์ .xlsx หรือ .csv");
            if (file.Length > 10 * 1024 * 1024) throw new InvalidOperationException("ไฟล์ใหญ่เกิน 10 MB");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".xlsx" or ".csv")) throw new InvalidOperationException("รองรับเฉพาะ .xlsx หรือ .csv");
            List<PoImport.Row> rows;
            await using (var st = file.OpenReadStream())
            {
                try { rows = PoImport.Parse(st, file.FileName); }
                catch (InvalidOperationException) { throw; }
                catch (Exception) { throw new InvalidOperationException("อ่านไฟล์ไม่ได้ · ใช้เทมเพลตนำเข้า PO (.xlsx)"); }
            }
            if (rows.Count == 0) throw new InvalidOperationException("ไฟล์ไม่มีข้อมูล");
            var refs = await _docs.For(TenantId).ImportRefsAsync(rows.Select(r => r.Get("sku")), rows.Select(r => r.Get("ref")), ct);
            var c = PoImport.Check(rows, refs, confirm, replace, Path.GetFileName(file.FileName));
            var token = Guid.NewGuid().ToString("N");
            _cache.Set(CacheKey(token), c, TimeSpan.FromMinutes(30));
            return new
            {
                token, c.FileName, c.RowCount, c.Pos, problems = c.Problems.Take(500), problemCount = c.Problems.Count,
                importPos = c.Docs.Count, importLines = c.Docs.Sum(d => d.Lines.Count),
            };
        });

    [HttpGet("ImportProblems/{token}")]
    public IActionResult ImportProblems(string token) =>
        _cache.TryGetValue(CacheKey(token), out PoImport.Checked? c) && c is not null
            ? File(PoImport.ProblemFile(c), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "po-import-problems.xlsx")
            : NotFound();

    public sealed record ImportApplyBody(string Token, bool Confirm);

    [HttpPost("ImportApply")]
    [RequirePermission("INBOUND.PURCHASE_ORDERS", PermissionAction.Add)]
    public Task<IActionResult> ImportApply([FromBody] ImportApplyBody body, CancellationToken ct) =>
        Run(async () =>
        {
            if (!_cache.TryGetValue(CacheKey(body.Token), out PoImport.Checked? c) || c is null)
                throw new InvalidOperationException("ผลตรวจหมดอายุ · เลือกไฟล์ใหม่อีกครั้ง");
            _cache.Remove(CacheKey(body.Token));
            var repo = _docs.For(TenantId);
            var ok = new List<Guid>();
            var failed = new List<string>();
            foreach (var d in c.Docs)
            {
                try
                {
                    var id = await repo.SaveAsync(d, UserId, ct);
                    if (body.Confirm) await repo.ConfirmAsync(id, UserId, ct);
                    ok.Add(id);
                }
                catch (InvalidOperationException ex) { failed.Add($"{d.ExternalRef}: {ex.Message}"); }
            }
            return new { imported = ok.Count, lines = c.Docs.Where(d => d.Id is null || ok.Contains(d.Id.Value)).Sum(d => d.Lines.Count), failed, ids = ok };
        });

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? status, Guid? owner, Guid? supplier, Guid? wh, string? source, CancellationToken ct)
    {
        var pg = await _docs.For(TenantId).GetPagedAsync(new PoDocFilter(q, status, owner, supplier, wh, source, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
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
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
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
