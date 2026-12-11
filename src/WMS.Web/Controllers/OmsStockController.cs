using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.Stock;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Stock pushed to the Owner's marketplace shops.
//   GET  /Oms/Stock                     page: per-shop settings, buffer, item list
//   GET  /Oms/Stock/List                grid partial (htmx)
//   GET  /Oms/Stock/Log/{itemId}        last pushes of one item
//   POST /Oms/Stock/Shop/{id}           on/off + Shared / Percentage
//   POST /Oms/Stock/Buffer              Owner buffer + pre-blackout buffer + shelf life
//   POST /Oms/Stock/Push/{shopId}       recompute + push every item now
//   POST /Oms/Stock/Import/{shopId}     pull the shop's listings, auto-map by seller SKU
//   POST /Oms/Stock/Item/{id}           per-item on/off
[Authorize]
[Route("Oms/Stock")]
[RequirePermission("OMS.STOCK_SYNC", PermissionAction.View)]
// Needs both modules: pushes our WMS stock to the platforms.
[RequireModule(ProductModule.Both)]
public sealed class OmsStockController : Controller
{
    private readonly IStockSyncService _stock;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OmsStockController(IStockSyncService stock, IOmsRepositoryFactory repos, IOmsOwnerContext owner,
        ITenantContext tenant, ICurrentUser user)
    {
        _stock = stock;
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(Guid? shop, string? q, bool problems, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "stock";
        return View(await BuildAsync(owner, shop, q, problems, ct));
    }

    [HttpGet("List")]
    public async Task<IActionResult> List(Guid? shop, string? q, bool problems, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NoContent() : PartialView("_Grid", await BuildAsync(owner, shop, q, problems, ct));
    }

    [HttpGet("Log/{id:guid}")]
    public async Task<IActionResult> Log(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        return PartialView("_Log", await _repos.StockSync(_tenant.RequireTenantId()).GetLogAsync(owner.Id, id, 20, ct));
    }

    [HttpPost("Shop/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.STOCK_SYNC", PermissionAction.Edit)]
    public Task<IActionResult> Shop(Guid id, OmsStockShopForm form, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var mode = form.Mode == "Percentage" ? "Percentage" : "Shared";
            if (mode == "Percentage" && form.Pct is not (> 0 and <= 100))
                throw new InvalidOperationException("สัดส่วนต้องอยู่ระหว่าง 1 ถึง 100%");
            var ok = await _repos.StockSync(t).SaveShopSettingsAsync(o, new StockShopSettingsSave(id, form.Enabled, mode, form.Pct), _user.UserId, ct);
            if (!ok) throw new KeyNotFoundException();
            return form.Enabled ? "บันทึกแล้ว ระบบจะส่งยอดภายใน 1-2 นาที" : "ปิดการส่งยอดของร้านนี้แล้ว";
        }, ct);

    [HttpPost("Buffer")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.STOCK_SYNC", PermissionAction.Edit)]
    public Task<IActionResult> Buffer(OmsStockBufferForm form, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            if (form.BufferQty < 0 || form.BufferPct is < 0 or > 100 || form.BlackoutPct is < 0 or > 100 || form.MinShelfLifeDays is < 0)
                throw new InvalidOperationException("ค่ากันสต็อกต้องไม่ติดลบ และเปอร์เซ็นต์ต้องไม่เกิน 100");
            await _repos.StockSync(t).SaveOwnerBufferAsync(o,
                new OwnerBufferSave(form.BufferQty, form.BufferPct, form.BlackoutPct, form.MinShelfLifeDays), _user.UserId, ct);
            return "บันทึกค่ากันสต็อกแล้ว";
        }, ct);

    [HttpPost("Push/{shopId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.STOCK_SYNC", PermissionAction.Edit)]
    public Task<IActionResult> Push(Guid shopId, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var r = await _stock.PushShopNowAsync(t, o, shopId, ct);
            if (r.Blackout is not null) return $"แพลตฟอร์มปิดรับการอัปเดตสต็อกอยู่ ({r.Blackout}) ระบบจะส่งให้เองเมื่อพ้นช่วงนี้";
            if (r.Problem is not null) return "ยังส่งไม่ได้: " + r.Problem;
            if (r.Computed == 0) return "ร้านนี้ยังไม่มีสินค้าที่จับคู่ SKU แล้ว";
            return r.Failed == 0 ? $"ส่งยอดแล้ว {r.Pushed:N0} รายการ" : $"ส่งแล้ว {r.Pushed:N0} รายการ ไม่สำเร็จ {r.Failed:N0} รายการ";
        }, ct);

    [HttpPost("Import/{shopId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.STOCK_SYNC", PermissionAction.Edit)]
    public Task<IActionResult> Import(Guid shopId, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var n = await _stock.ImportItemsAsync(t, o, shopId, ct);
            return n == 0 ? "ไม่พบสินค้าในร้าน (หรือดึงไม่สำเร็จ ดูหมายเหตุที่หน้าร้านค้า)" : $"ดึงรายการสินค้าแล้ว {n:N0} รายการ";
        }, ct);

    [HttpPost("Item/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.STOCK_SYNC", PermissionAction.Edit)]
    public Task<IActionResult> Item(Guid id, bool enabled, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            if (!await _repos.StockSync(t).SetItemSyncEnabledAsync(o, id, enabled, ct)) throw new KeyNotFoundException();
            return enabled ? "เปิดการส่งยอดของสินค้านี้แล้ว" : "ปิดการส่งยอดของสินค้านี้แล้ว (ยอดบนแพลตฟอร์มจะไม่ถูกแก้)";
        }, ct);

    private async Task<OmsStockViewModel> BuildAsync(LookupItem owner, Guid? shop, string? q, bool problems, CancellationToken ct)
    {
        var tenantId = _tenant.RequireTenantId();
        var repo = _repos.StockSync(tenantId);
        return new OmsStockViewModel
        {
            Owner = owner,
            Shops = await repo.GetPlatformShopsAsync(owner.Id, ct),
            Settings = await repo.GetOwnerSettingsAsync(owner.Id, ct),
            Rows = await repo.GetLevelsAsync(new StockLevelFilter(owner.Id, shop, q, problems), ct),
            ShopId = shop,
            Search = q,
            Problems = problems,
        };
    }

    private async Task<IActionResult> ChangeAsync(Func<Guid, Guid, Task<string>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        try
        {
            Toast(await action(_tenant.RequireTenantId(), owner.Id));
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception e) when (e is InvalidOperationException or PlatformApiException)
        {
            Toast(e.Message);
        }
        return NoContent();
    }

    private void Toast(string message) =>
        Response.Headers["HX-Trigger"] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["omsChanged"] = true,
            ["omsToast"] = message,
        });
}
