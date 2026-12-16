using WMS.Common.Multitenancy;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms;
using WMS.Common.Auth;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

//   GET  /Oms/Orders/Routing/{id}           where the stock is, for an order held for stock (panel partial)
//   POST /Oms/Orders/SplitNow/{id}          ship a held order in several parcels now
//   POST /Oms/Orders/Retry/{id}             route a held order again with today's stock
//   POST /Oms/Orders/CancelReturn/{foId}    warehouse: put picked goods back and cancel that parcel
//   POST /Oms/Orders/CancelRefuse/{foId}    warehouse: too late, ship that parcel anyway
//   GET/POST /Oms/Orders/Dispatch           per-Owner / per-shop dispatch settings
public sealed partial class OmsOrdersController
{
    [HttpGet("Routing/{id:guid}")]
    public async Task<IActionResult> Routing(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        try
        {
            return PartialView("_Routing", await _release.PreviewAsync(_tenant.RequireTenantId(), owner.Id, id, ct));
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    [HttpPost("SplitNow/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> SplitNow(Guid id, int version, CancellationToken ct) =>
        ChangeAsync(id, async owner => ReleaseText(
            await _release.ResolveStockHoldAsync(_tenant.RequireTenantId(), owner, id, version, true, _user.UserId, ct)), ct);

    [HttpPost("Retry/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Retry(Guid id, int version, CancellationToken ct) =>
        ChangeAsync(id, async owner => ReleaseText(
            await _release.ResolveStockHoldAsync(_tenant.RequireTenantId(), owner, id, version, false, _user.UserId, ct)), ct);

    // Putting stock back on its locations is a warehouse decision: Approve.
    [RequireModule(ProductModule.Both)]
    [HttpPost("CancelReturn/{foId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Approve)]
    public Task<IActionResult> CancelReturn(Guid foId, Guid orderId, CancellationToken ct) =>
        ChangeAsync(orderId, async owner =>
            (await _cancel.ReturnToStockAsync(_tenant.RequireTenantId(), owner, foId, _user.UserId, ct)).Message, ct);

    [RequireModule(ProductModule.Both)]
    [HttpPost("CancelRefuse/{foId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Approve)]
    public Task<IActionResult> CancelRefuse(Guid foId, Guid orderId, CancellationToken ct) =>
        ChangeAsync(orderId, async owner =>
            (await _cancel.RefuseAsync(_tenant.RequireTenantId(), owner, foId, _user.UserId, ct)).Message, ct);

    [HttpGet("Dispatch")]
    public async Task<IActionResult> Dispatch(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("NoOwner");
        ViewData["OmsNav"] = "dispatch";
        var tenantId = _tenant.RequireTenantId();
        return View(new OmsDispatchSettingsViewModel
        {
            Owner = owner,
            Settings = await _repos.Dispatch(tenantId).GetSettingsAsync(owner.Id, ct),
            CanEdit = _user.UserId is { } uid
                && await _perms.HasPermissionAsync(uid, tenantId, "OMS.ORDERS", PermissionAction.Edit, ct),
        });
    }

    [HttpPost("Dispatch")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> SaveDispatch(string mode, bool autoAllocate, string? allocateMode, string? docLanguage, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        if (mode is not (OrderRoutingPlanner.AutoSplit or OrderRoutingPlanner.HoldForDecision)) return BadRequest();
        if (allocateMode is not (null or "Partial" or "FullOnly")) return BadRequest();
        if (docLanguage is not (null or "th" or "en" or "both")) return BadRequest();
        await _repos.Dispatch(_tenant.RequireTenantId()).SaveOwnerSettingsAsync(owner.Id, mode, autoAllocate, _user.UserId, allocateMode, ct, docLanguage);
        TempData["DispatchMessage"] = "บันทึกการตั้งค่าของเจ้าของสินค้าแล้ว";
        return RedirectToAction(nameof(Dispatch));
    }

    [HttpPost("Dispatch/Shop/{shopId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> SaveDispatchShop(Guid shopId, string mode, bool allowSplit, string? allocateMode, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        if (mode is not ("Inherit" or OrderRoutingPlanner.AutoSplit or OrderRoutingPlanner.HoldForDecision)) return BadRequest();
        if (allocateMode is not (null or "Inherit" or "Partial" or "FullOnly")) return BadRequest();
        var ok = await _repos.Dispatch(_tenant.RequireTenantId()).SaveShopSettingsAsync(owner.Id, shopId, mode, allowSplit, _user.UserId, allocateMode, ct);
        if (!ok) return NotFound();
        TempData["DispatchMessage"] = "บันทึกการตั้งค่าร้านแล้ว";
        return RedirectToAction(nameof(Dispatch));
    }

    private static string ReleaseText(ReleaseResult r) => r.Released
        ? $"ส่งเข้าคลังแล้ว · {string.Join(", ", r.SalesOrderNumbers)}"
        : $"ยังส่งไม่ได้: {OmsText.Hold(r.HoldReason!)}";
}
