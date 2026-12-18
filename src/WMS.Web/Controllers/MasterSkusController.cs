using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master.PackKeys;
using WMS.DAL.Repositories.Master.Skus;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// SKU master (approved mockups 17-20): list -> right side pane (compact / full). The page is one
// Alpine app; list, record, save and history are small JSON calls.
[Authorize]
[Route("Master/Skus")]
[RequirePermission("MASTER.PRODUCTS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class MasterSkusController : Controller
{
    private readonly ISkuRepositoryFactory _skus;
    private readonly IPackKeyRepositoryFactory _packKeys;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterSkusController(ISkuRepositoryFactory skus, IPackKeyRepositoryFactory packKeys,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _skus = skus;
        _packKeys = packKeys;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Lookups = await _skus.For(TenantId).GetLookupsAsync(ct);
        ViewBag.PackKeys = (await _packKeys.For(TenantId).GetPagedAsync(new PackKeyFilter(PageSize: 500), ct)).Items;
        return View("~/Views/Master/Skus.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, Guid? owner, Guid? packKey, string? status, int page = 1, int size = 50,
        CancellationToken ct = default) =>
        Json(await _skus.For(TenantId).GetPagedAsync(new SkuFilter(q, owner, packKey, status, page, size), ct));

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var sku = await _skus.For(TenantId).GetAsync(id, ct);
        return sku is null ? NotFound() : Json(sku);
    }

    // BOM tab entry row: the Storer's active SKUs (not the kit itself) + their Pack Key units.
    [HttpGet("Components")]
    public async Task<IActionResult> Components(Guid owner, Guid? exclude, string? q, int take = 30, CancellationToken ct = default)
    {
        var (rows, units) = await _skus.For(TenantId).FindComponentsAsync(owner, exclude, q, take, ct);
        return Json(new { rows, units });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "master.Products", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("MASTER.PRODUCTS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] SkuEdit body, CancellationToken ct)
    {
        try
        {
            var id = await _skus.For(TenantId).SaveAsync(body, _user.UserId, ct);
            return Json(new { id });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, Guid? owner, Guid? packKey, string? status, CancellationToken ct)
    {
        var rows = (await _skus.For(TenantId).GetPagedAsync(new SkuFilter(q, owner, packKey, status, 1, 500), ct)).Items;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("SKU");
        string[] head = { "SKU", "ชื่อสินค้า (ไทย)", "ชื่อสินค้า (อังกฤษ)", "Storer", "Pack Key", "หน่วยฐาน", "ติดตาม", "บาร์โค้ด", "สถานะ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.Code; ws.Cell(r, 2).Value = x.Name; ws.Cell(r, 3).Value = x.NameEn ?? ""; ws.Cell(r, 4).Value = x.OwnerCode;
            ws.Cell(r, 5).Value = x.PackKeyCode; ws.Cell(r, 6).Value = x.BaseUomCode; ws.Cell(r, 7).Value = x.TrackingMethod;
            ws.Cell(r, 8).Value = x.BarcodeCount; ws.Cell(r, 9).Value = x.Status;
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"sku-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }
}
