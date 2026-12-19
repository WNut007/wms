using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Master.PackKeys;
using WMS.DAL.Repositories.Master.Skus;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Pack Key master (approved mockup 21): list -> side pane with the unit-levels grid.
[Authorize]
[Route("Master/PackKeys")]
[RequirePermission("MASTER.PRODUCTS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class MasterPackKeysController : Controller
{
    private readonly IPackKeyRepositoryFactory _packKeys;
    private readonly ISkuRepositoryFactory _skus;
    private readonly IUomRepositoryFactory _uoms;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterPackKeysController(IPackKeyRepositoryFactory packKeys, ISkuRepositoryFactory skus, IUomRepositoryFactory uoms,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _packKeys = packKeys;
        _skus = skus;
        _uoms = uoms;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Owners = (await _skus.For(TenantId).GetLookupsAsync(ct)).Owners;
        ViewBag.Uoms = await _uoms.For(TenantId).GetActiveAsync(ct);
        return View("~/Views/Master/PackKeys.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, Guid? owner, bool shared = false, string? status = null, int page = 1,
        int size = 50, CancellationToken ct = default) =>
        Json(await _packKeys.For(TenantId).GetPagedAsync(new PackKeyFilter(q, owner, shared, status, page, size), ct));

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var d = await _packKeys.For(TenantId).GetByIdAsync(id, ct);
        return d is null ? NotFound() : Json(d);
    }

    [HttpGet("Skus/{id:guid}")]
    public async Task<IActionResult> Skus(Guid id, CancellationToken ct) =>
        Json((await _skus.For(TenantId).GetPagedAsync(new SkuFilter(PackKeyId: id, PageSize: 200), ct)));

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "master.PackKeys", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("MASTER.PRODUCTS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] PackKeySave body, CancellationToken ct)
    {
        try
        {
            var id = await _packKeys.For(TenantId).SaveAsync(body, _user.UserId, ct);
            return Json(new { id });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return BadRequest(new { error = $"รหัส Pack Key {body.Code} มีอยู่แล้ว" });
        }
    }

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, Guid? owner, bool shared = false, string? status = null, CancellationToken ct = default)
    {
        var pg = await _packKeys.For(TenantId).GetPagedAsync(new PackKeyFilter(q, owner, shared, status, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("Pack Key");
        string[] head = { "รหัส", "ชื่อ", "ใช้กับ", "หน่วยฐาน", "ระดับหน่วย", "SKU ที่ใช้", "สถานะ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.Code; ws.Cell(r, 2).Value = x.Name; ws.Cell(r, 3).Value = x.OwnerCode ?? "ใช้ร่วม";
            ws.Cell(r, 4).Value = x.BaseUomCode; ws.Cell(r, 5).Value = x.LevelSummary; ws.Cell(r, 6).Value = x.SkuCount; ws.Cell(r, 7).Value = x.Status;
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"packkey-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }
}
