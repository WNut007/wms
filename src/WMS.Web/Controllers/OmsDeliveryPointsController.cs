using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Drafts;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;

namespace WMS.Web.Controllers;

// Delivery points (จุดส่ง) of the current Owner: branches grouped by region (ภาค → สาขา). An order-entry line
// can pick one; on confirm the draft becomes one order per delivery point, sent to that branch's address.
//   GET  /Oms/DeliveryPoints            list + add form (?edit={id} opens one for editing)
//   POST /Oms/DeliveryPoints            add / save (Version checked: a second editor gets a message, not an overwrite)
[Authorize]
[Route("Oms/DeliveryPoints")]
[RequirePermission("OMS.ORDERS", PermissionAction.View)]
public sealed class OmsDeliveryPointsController : Controller
{
    private readonly IOrderDraftService _drafts;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OmsDeliveryPointsController(IOrderDraftService drafts, IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user)
    {
        _drafts = drafts;
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
    }

    public sealed record PageModel(string OwnerName, IReadOnlyList<DeliveryPointRow> Points, DeliveryPointRow? Editing, string? Error, PointForm? Posted);

    public sealed class PointForm
    {
        public Guid? Id { get; set; }
        public int Version { get; set; }
        public string? Region { get; set; }
        public string? Name { get; set; }
        public string? Code { get; set; }
        public string? RecipientName { get; set; }
        public string? RecipientPhone { get; set; }
        public string? PostalCode { get; set; }
        public Guid? SubDistrictId { get; set; }
        public string? AddressLine { get; set; }
        public bool IsActive { get; set; } = true;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(Guid? edit, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "points";
        var points = await _repos.OrderDrafts(_tenant.RequireTenantId()).GetDeliveryPointsAsync(owner.Id, false, ct);
        return View(new PageModel(owner.Name, points, edit is { } id ? points.FirstOrDefault(p => p.Id == id) : null, null, null));
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Save(PointForm f, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var tenantId = _tenant.RequireTenantId();
        try
        {
            await _drafts.SaveDeliveryPointAsync(tenantId, owner.Id, new DeliveryPointInput(f.Id, f.Region ?? "", f.Name ?? "", f.Code,
                f.RecipientName ?? "", f.RecipientPhone, f.PostalCode ?? "", f.SubDistrictId, f.AddressLine ?? "", f.IsActive, f.Version), _user.UserId, ct);
            TempData["PointMessage"] = f.Id is null ? $"เพิ่มจุดส่ง {f.Region} › {f.Name} แล้ว" : $"บันทึกจุดส่ง {f.Region} › {f.Name} แล้ว";
            return RedirectToAction(nameof(Index));
        }
        catch (DraftInputException e)
        {
            ViewData["OmsNav"] = "points";
            var points = await _repos.OrderDrafts(tenantId).GetDeliveryPointsAsync(owner.Id, false, ct);
            var editing = f.Id is { } id ? points.FirstOrDefault(p => p.Id == id) : null;
            return View("Index", new PageModel(owner.Name, points, editing, e.Message, f));
        }
    }
}
