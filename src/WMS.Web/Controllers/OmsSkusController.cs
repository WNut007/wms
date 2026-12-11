using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// SKU mapping for the Owner picked in the top bar: which warehouse product(s)
// one unit sold on a channel item means.
//   GET  /Oms/Skus                 page (tabs by mapping status, shop filter, search)
//   GET  /Oms/Skus/List            grid partial (htmx)
//   GET  /Oms/Skus/Panel/{id}      mapping editor (single or bundle)
//   GET  /Oms/Skus/NewPanel        form for a new pack / bundle SKU
//   POST /Oms/Skus/Save/{id}       JSON in / out; frees orders held on UnmappedSku
//   POST /Oms/Skus/Ignore/{id}, Unignore/{id}, Create, AutoMatch
// Product lookups reuse /Oms/Orders/Products and /Oms/Orders/Uoms/{id}.
[Authorize]
[Route("Oms/Skus")]
[RequirePermission("OMS.SKU_MAPPING", PermissionAction.View)]
public sealed class OmsSkusController : Controller
{
    private const int PageSize = 50;
    private readonly ISkuMappingService _skus;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OmsSkusController(ISkuMappingService skus, IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user)
    {
        _skus = skus;
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] OmsSkuListQuery query, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "skus";
        return View(await BuildListAsync(owner, query, ct));
    }

    [HttpGet("List")]
    public async Task<IActionResult> List([FromQuery] OmsSkuListQuery query, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NoContent() : PartialView("_Grid", await BuildListAsync(owner, query, ct));
    }

    [HttpGet("Panel/{id:guid}")]
    public async Task<IActionResult> Panel(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var d = await _skus.GetDetailAsync(_tenant.RequireTenantId(), owner.Id, id, ct);
        return d is null ? NotFound() : PartialView("_Panel", d);
    }

    [HttpGet("NewPanel")]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Add)]
    public IActionResult NewPanel() => PartialView("_NewPanel");

    [HttpPost("Save/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Edit)]
    public async Task<IActionResult> Save(Guid id, [FromBody] OmsSkuMappingInput input, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        try
        {
            var r = await _skus.SaveAsync(_tenant.RequireTenantId(), owner.Id, id, input.Version, input.ToInput(), _user.UserId, ct);
            var msg = "บันทึกการจับคู่แล้ว";
            if (r.OrdersReleased > 0) msg += $" · ปล่อย {r.OrdersReleased} ออเดอร์ที่รอ SKU นี้กลับเข้าคิว";
            if (r.HoldsClosed > 0) msg += $" · {r.HoldsClosed} ออเดอร์ยังค้างด้วยเหตุผลอื่น";
            return Json(new { ok = true, message = msg });
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return Json(new { ok = false, message = e.Message });
        }
    }

    [HttpPost("Ignore/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Edit)]
    public Task<IActionResult> Ignore(Guid id, int version, CancellationToken ct) => SetIgnoredAsync(id, version, true, ct);

    [HttpPost("Unignore/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Edit)]
    public Task<IActionResult> Unignore(Guid id, int version, CancellationToken ct) => SetIgnoredAsync(id, version, false, ct);

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Add)]
    public async Task<IActionResult> Create(string? sku, string? name, decimal? price, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var tenantId = _tenant.RequireTenantId();
        try
        {
            var id = await _skus.CreateSellerSkuAsync(tenantId, owner.Id, sku ?? "", name ?? "", price, _user.UserId, ct);
            Toast($"สร้าง SKU {sku!.Trim()} แล้ว · เลือกสินค้าที่อยู่ในแพ็กหรือชุดนี้");
            var d = await _skus.GetDetailAsync(tenantId, owner.Id, id, ct);
            return PartialView("_Panel", d);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            ViewData["Error"] = e.Message;
            ViewData["Sku"] = sku;
            ViewData["Name"] = name;
            ViewData["Price"] = price;
            return PartialView("_NewPanel");
        }
    }

    [HttpPost("AutoMatch")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SKU_MAPPING", PermissionAction.Edit)]
    public async Task<IActionResult> AutoMatch(Guid? shop, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var r = await _skus.AutoMatchAsync(_tenant.RequireTenantId(), owner.Id, shop, _user.UserId, ct);
        var msg = r.Matched == 0 ? "ไม่พบ SKU ที่ตรงกับรหัสสินค้า" : $"จับคู่อัตโนมัติ {r.Matched} รายการ";
        if (r.Skipped > 0) msg += $" · เหลือ {r.Skipped} รายการให้จับคู่เอง";
        if (r.OrdersReleased > 0) msg += $" · ปล่อย {r.OrdersReleased} ออเดอร์กลับเข้าคิว";
        Toast(msg);
        return NoContent();
    }

    private async Task<IActionResult> SetIgnoredAsync(Guid id, int version, bool ignore, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var tenantId = _tenant.RequireTenantId();
        try
        {
            await _skus.SetIgnoredAsync(tenantId, owner.Id, id, version, ignore, _user.UserId, ct);
            Toast(ignore ? "ย้ายไปไม่ต้องจับคู่แล้ว" : "ย้ายกลับไปรอจับคู่แล้ว");
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException e) { ViewData["PanelError"] = e.Message; }
        var d = await _skus.GetDetailAsync(tenantId, owner.Id, id, ct);
        return d is null ? NotFound() : PartialView("_Panel", d);
    }

    private void Toast(string message) =>
        Response.Headers["HX-Trigger"] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["omsChanged"] = true,
            ["omsToast"] = message,
        });

    private async Task<OmsSkuListViewModel> BuildListAsync(DAL.Common.LookupItem owner, OmsSkuListQuery q, CancellationToken ct)
    {
        var tenantId = _tenant.RequireTenantId();
        if (q.Tab is not ("all" or "Unmapped" or "Mapped" or "Ignored")) q.Tab = "Unmapped";
        q.Page = Math.Max(1, q.Page);
        var shops = await _repos.Lookups(tenantId).GetShopsAsync(owner.Id, ct);
        if (q.Shop is { } sid && shops.All(s => s.Id != sid)) q.Shop = null;

        var page = await _skus.GetPageAsync(tenantId, new SkuItemQuery(
            owner.Id, q.Shop, q.Tab == "all" ? null : q.Tab, q.Q, q.Page, PageSize), ct);
        return new OmsSkuListViewModel
        {
            Owner = owner,
            Query = q,
            Page = page,
            PageSize = PageSize,
            Counts = await _skus.GetCountsAsync(tenantId, owner.Id, q.Shop, ct),
            Shops = shops,
        };
    }
}
