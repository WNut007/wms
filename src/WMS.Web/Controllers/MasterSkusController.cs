using ClosedXML.Excel;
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
    private readonly IInventoryPolicyRepositoryFactory _policies;

    public MasterSkusController(ISkuRepositoryFactory skus, IPackKeyRepositoryFactory packKeys,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user, IInventoryPolicyRepositoryFactory policies)
    {
        _policies = policies;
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
        if (sku is null) return NotFound();
        sku.SerialInherit = await InheritAsync(sku.OwnerId, ct);
        return Json(sku);
    }

    // Serial rules a SKU gets from its Storer / the warehouse default when it leaves a field blank.
    [HttpGet("SerialInherit/{ownerId:guid}")]
    public async Task<IActionResult> SerialInherit(Guid ownerId, CancellationToken ct) => Json(await InheritAsync(ownerId, ct));

    private async Task<SerialPolicy> InheritAsync(Guid ownerId, CancellationToken ct)
    {
        var repo = _policies.For(TenantId);
        var rows = new List<InventoryPolicyRow>();
        if (await repo.GetScopeAsync(ownerId, null, ct) is { IsActive: true } o) rows.Add(o);
        if (await repo.GetScopeAsync(null, null, ct) is { IsActive: true } d) rows.Add(d);
        return EffectiveInventoryPolicy.MergeSerial(rows);
    }

    private static string? Pick(string? v, params string[] ok)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        if (!ok.Contains(v)) throw new ArgumentException("ค่า Serial ไม่ถูกต้อง: " + v);
        return v;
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
            var sIn = Pick(body.SerialInbound, "None", "Optional", "Required");
            var sOut = Pick(body.SerialOutbound, "None", "Pick", "Pack", "PickPack");
            var sChk = Pick(body.SerialCheck, "None", "Warn", "Strict");
            var sLvl = Pick(body.SerialPerLevel, "Base", "Case");
            var sLeg = Pick(body.SerialLegacy, "Scan", "Exempt");
            if (body.SerialMinLen is { } mn && body.SerialMaxLen is { } mx && mn > mx)
                throw new ArgumentException("ความยาว Serial ต่ำสุดมากกว่าสูงสุด");
            if (!string.IsNullOrWhiteSpace(body.SerialPattern))
            {
                try { _ = new System.Text.RegularExpressions.Regex(body.SerialPattern); }
                catch (ArgumentException) { throw new ArgumentException("รูปแบบ Serial (regex) ไม่ถูกต้อง"); }
            }

            // Turning on Required receive or Strict check while stock is on hand: those units have no serial yet,
            // so ask each time what to do with them (scan them later, or let them pass as old stock).
            var inherit = await InheritAsync(body.OwnerId, ct);
            var cur = body.Id is { } cid ? await _skus.For(TenantId).GetAsync(cid, ct) : null;
            var wasIn = cur?.SerialInbound ?? inherit.Inbound;
            var wasChk = cur?.SerialCheck ?? inherit.Check;
            var nowIn = sIn ?? inherit.Inbound;
            var nowChk = sChk ?? inherit.Check;
            var tightened = (nowIn == "Required" && wasIn != "Required") || (nowChk == "Strict" && wasChk != "Strict");
            if (cur is { StockQty: > 0 } && tightened && sLeg is null)
                return Conflict(new { confirm = "serialLegacy", qty = cur.StockQty });
            sLeg ??= cur?.SerialLegacy;

            var id = await _skus.For(TenantId).SaveAsync(body, _user.UserId, ct);
            await _policies.For(TenantId).SaveSerialAsync(null, id, new InventoryPolicyRow
            {
                SerialInbound = sIn, SerialOutbound = sOut, SerialCheck = sChk,
                SerialCheckLocation = body.SerialCheckLocation, SerialCheckLot = body.SerialCheckLot, SerialPerLevel = sLvl,
                SerialPattern = body.SerialPattern, SerialMinLen = body.SerialMinLen, SerialMaxLen = body.SerialMaxLen,
                SerialLegacy = (nowIn == "Required" || nowChk == "Strict") ? sLeg : null,
            }, _user.UserId, ct);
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
        var pg = await _skus.For(TenantId).GetPagedAsync(new SkuFilter(q, owner, packKey, status, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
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
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"sku-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }
}
