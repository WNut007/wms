using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Carrier parcels of off-platform orders.
//   GET  /Oms/Parcels/{id}/Label   our own printable 100×150 mm label (carriers without an API / label file)
//   POST /Oms/Parcels/{id}         operator keys the tracking number and / or the delivery result
[Authorize]
[Route("Oms/Parcels")]
// Needs both modules: labels and tracking keyed by our packers.
[RequireModule(ProductModule.Both)]
public sealed class OmsParcelsController : Controller
{
    private static readonly string[] Statuses = { "HandedOver", "InTransit", "Delivered", "ReturnedToSender", "Lost" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;

    public OmsParcelsController(IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant)
    {
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
    }

    [HttpGet("{id:guid}/Label")]
    [RequirePermission("OMS.ORDERS", PermissionAction.View)]
    public async Task<IActionResult> Label(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var t = _tenant.RequireTenantId();
        var parcel = await _repos.Integration(t).GetParcelForOwnerAsync(owner.Id, id, ct);
        if (parcel is null || parcel.LabelSource != "Carrier") return NotFound();
        var ctx = await _repos.Shipping(t).GetLabelContextAsync(parcel.FulfillmentOrderId, ct);
        if (ctx is null) return NotFound();
        return View(new OmsParcelLabelViewModel { Parcel = parcel, Context = ctx, OwnerName = owner.Name });
    }

    [HttpPost("{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Update(Guid id, string? trackingNumber, string? status, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var tracking = string.IsNullOrWhiteSpace(trackingNumber) ? null : trackingNumber.Trim();
        if (tracking is { Length: > 100 }) { OmsToast.Set(Response, "เลขพัสดุยาวเกิน 100 ตัวอักษร", changed: false); return NoContent(); }
        var st = Statuses.Contains(status) ? status : null;
        if (tracking is null && st is null) { OmsToast.Set(Response, "กรอกเลขพัสดุ หรือเลือกสถานะ", changed: false); return NoContent(); }

        var ship = _repos.Shipping(_tenant.RequireTenantId());
        if (!await ship.UpdateCarrierParcelAsync(owner.Id, id, tracking, st, ct))
        {
            OmsToast.Set(Response, "แก้ไขไม่ได้ พัสดุนี้จบแล้ว หรือไม่ใช่พัสดุขนส่งของออเดอร์นอกแพลตฟอร์ม", changed: false);
            return NoContent();
        }
        await ship.SyncCarrierParcelsAsync(ct);   // COD follows the parcel at once
        OmsToast.Set(Response, st switch
        {
            "Delivered" => "บันทึกว่าถึงผู้รับแล้ว",
            "ReturnedToSender" => "บันทึกว่าตีกลับแล้ว",
            "Lost" => "บันทึกว่าพัสดุสูญหาย",
            _ => "บันทึกแล้ว",
        });
        return NoContent();
    }
}
