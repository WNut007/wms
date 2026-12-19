using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Balance;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /Inventory/Balance (real, replaces the stock-group mockup): stock on hand of the signed-in warehouse by SKU + Storer,
// by location, or by lot / expiry (FEFO). Pane = where it is, what is allocated to which order, recent movements.
[Authorize]
[Route("Inventory/Balance")]
public sealed class InventoryBalanceController : Controller
{
    private const string P = "INVENTORY.STOCK";
    private readonly IBalanceRepositoryFactory _repo;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryBalanceController(IBalanceRepositoryFactory repo, ITenantContext tenant, ICurrentUser user) { _repo = repo; _tenant = tenant; _user = user; }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private IBalanceRepository Repo => _repo.For(TenantId);

    [HttpGet(""), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Owners = _user.WarehouseId is { } w ? await Repo.OwnersAsync(w, ct) : new List<BalOwner>();
        return View("~/Views/Inventory/Balance.cshtml");
    }

    [HttpGet("Data"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Data(string view = "sku", string tab = "all", string? q = null, string? owner = null, int page = 1, int size = 50, CancellationToken ct = default)
    {
        if (_user.WarehouseId is not { } w) return BadRequest(new { error = "ยังไม่ได้เลือกคลัง" });
        return Json(await Repo.ListAsync(w, view, tab, q, owner, page, size, ct));
    }

    [HttpGet("Get"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        var parts = (id ?? "").Split('|');
        if (_user.WarehouseId is not { } w || parts.Length != 2 || !Guid.TryParse(parts[0], out var pid) || !Guid.TryParse(parts[1], out var oid))
            return NotFound(new { error = "ไม่พบสินค้า" });
        var (head, rows, sos, moves) = await Repo.GetAsync(w, pid, oid, ct);
        if (head is null) return NotFound(new { error = "ไม่พบสินค้า" });
        return Json(new
        {
            id,
            head = new
            {
                head.Sku, head.Name, head.Uom, head.Owner, head.OwnerName, head.Cost, productId = pid,
                onHand = rows.Sum(r => r.OnHand), alloc = rows.Sum(r => r.Alloc),
                avail = rows.Where(r => r.Status == "Available").Sum(r => Math.Max(0, r.OnHand - r.Alloc)),
                hold = rows.Where(r => r.Status != "Available").Sum(r => r.OnHand),
                locs = rows.Select(r => r.Loc).Distinct().Count(), exp = rows.Min(r => r.Exp),
            },
            rows, sos = sos.GroupBy(s => s.SoId).Count(), soRows = sos, moves,
        });
    }

    [HttpGet("Export"), RequirePermission(P, PermissionAction.Export)]
    public async Task<IActionResult> Export(string view = "sku", string tab = "all", string? q = null, string? owner = null, CancellationToken ct = default)
    {
        if (_user.WarehouseId is not { } w) return BadRequest();
        var pg = await Repo.ListAsync(w, view, tab, q, owner, 1, WMS.DAL.Common.ExportLimit.Max, ct); var rows = pg.Items;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("ยอดคงเหลือ");
        var head = view == "sku"
            ? new[] { "SKU", "ชื่อสินค้า", "Storer", "หน่วย", "คงเหลือ", "จอง", "พร้อมขาย", "กัก", "ตำแหน่ง", "ล็อต", "หมดอายุใกล้สุด" }
            : new[] { "ตำแหน่ง", "โซน", "SKU", "ชื่อสินค้า", "Storer", "ล็อต", "หมดอายุ", "LPN", "คงเหลือ", "จอง", "พร้อมขาย", "สถานะ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            object?[] c = view == "sku"
                ? new object?[] { x.Sku, x.Name, x.Owner, x.Uom, x.OnHand, x.Alloc, x.Avail, x.Hold, x.Locs, x.Lots, x.Exp }
                : new object?[] { x.Loc, x.Zone, x.Sku, x.Name, x.Owner, x.Lot, x.Exp, x.Lpn, x.OnHand, x.Alloc, x.Avail, x.Status };
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, pg.Total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"balance-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }
}
