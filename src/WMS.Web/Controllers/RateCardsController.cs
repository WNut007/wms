using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Billing;
using WMS.DAL.Repositories.Billing;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Billing;

namespace WMS.Web.Controllers;

// Rate cards of the current owner (BILLING.RATE_CARDS: MANAGER views, ADMIN edits).
//   GET  /Billing/RateCards               list + new card
//   POST /Billing/RateCards               create (Draft)
//   GET  /Billing/RateCards/{id}          editor
//   POST /Billing/RateCards/{id}          header
//   POST /Billing/RateCards/{id}/Status   activate / expire / back to draft
//   POST /Billing/RateCards/{id}/Delete   draft never used
//   POST /Billing/RateCards/{id}/Lines, /Lines/{lineId}/Delete, /Surcharges, /Surcharges/{ruleId}/Delete
[Authorize]
[Route("Billing/RateCards")]
[RequirePermission("BILLING.RATE_CARDS", PermissionAction.View)]
// Shared Billing module: any plan (OMS, WMS or both) with the Billing add-on.
[RequireModule(ProductModule.Billing)]
public sealed class RateCardsController : Controller
{
    private readonly IBillingRepositoryFactory _repos;
    private readonly IBillingService _billing;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;

    public RateCardsController(IBillingRepositoryFactory repos, IBillingService billing, IOmsOwnerContext owner, ITenantContext tenant,
        ICurrentUser user, IPermissionService perms)
    {
        _repos = repos;
        _billing = billing;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
    }

    private Guid Tenant => _tenant.RequireTenantId();

    private async Task<bool> CanEditAsync(CancellationToken ct) =>
        _user.UserId is { } u && await _perms.HasPermissionAsync(u, Tenant, "BILLING.RATE_CARDS", PermissionAction.Edit, ct);

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "ratecards";
        return View(new RateCardsViewModel
        {
            Owner = owner,
            Cards = await _repos.Billing(Tenant).GetRateCardsAsync(owner.Id, ct),
            CanEdit = await CanEditAsync(ct),
        });
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> Create(string? code, string? name, DateTime? effectiveFrom, DateTime? effectiveTo, decimal? minimum,
        CancellationToken ct) => Act(null, async owner =>
    {
        var id = await _billing.SaveRateCardAsync(Tenant, owner,
            new RateCardHeaderInput(null, code ?? "", name ?? "", (effectiveFrom ?? DateTime.Today).Date, effectiveTo, minimum, 0), _user.UserId, ct);
        return (id, "สร้างเรทการ์ดแล้ว ใส่ราคาแต่ละกิจกรรม แล้วกด \"เริ่มใช้\"");
    }, ct);

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        ViewData["OmsNav"] = "ratecards";
        var card = await _repos.Billing(Tenant).GetRateCardAsync(owner.Id, id, ct);
        if (card is null) return NotFound();
        return View(new OmsRateCardViewModel { Owner = owner, Card = card, CanEdit = await CanEditAsync(ct) });
    }

    [HttpPost("{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> Save(Guid id, string? code, string? name, DateTime effectiveFrom, DateTime? effectiveTo, decimal? minimum,
        int version, CancellationToken ct) => Act(id, async owner =>
    {
        await _billing.SaveRateCardAsync(Tenant, owner, new RateCardHeaderInput(id, code ?? "", name ?? "", effectiveFrom, effectiveTo, minimum, version),
            _user.UserId, ct);
        return (id, "บันทึกแล้ว");
    }, ct);

    [HttpPost("{id:guid}/Status")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> Status(Guid id, string from, string to, CancellationToken ct) => Act(id, async owner =>
    {
        var allowed = (from, to) is ("Draft", "Active") or ("Active", "Expired") or ("Active", "Draft");
        if (!allowed || !await _repos.Billing(Tenant).SetRateCardStatusAsync(owner, id, from, to, _user.UserId, ct))
            throw new InvalidOperationException("เปลี่ยนสถานะไม่ได้ มีคนแก้ไปก่อน กรุณาโหลดใหม่");
        return (id, to switch { "Active" => "เริ่มใช้เรทการ์ดแล้ว", "Expired" => "ปิดเรทการ์ดแล้ว", _ => "กลับเป็นร่างแล้ว" });
    }, ct);

    [HttpPost("{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        if (await _repos.Billing(Tenant).DeleteRateCardAsync(owner.Id, id, ct))
        {
            TempData["BillingMessage"] = "ลบเรทการ์ดแล้ว";
            return RedirectToAction(nameof(Index));
        }
        TempData["BillingError"] = "ลบได้เฉพาะเรทการ์ดที่เป็นร่างและยังไม่เคยใช้คิดเงิน";
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost("{id:guid}/Lines")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> Line(Guid id, string activityType, string basis, decimal? unitPrice, string? tierMeasure, string? storageUnit,
        decimal? markupPct, string? description, string? tiers, CancellationToken ct) => Act(id, async owner =>
    {
        await _billing.SaveRateLineAsync(Tenant, owner, id, activityType ?? "", basis ?? "", unitPrice, tierMeasure, storageUnit, markupPct,
            description, tiers, _user.UserId, ct);
        return (id, $"บันทึกราคา{BillingLabels.Activity(activityType)}แล้ว");
    }, ct);

    [HttpPost("{id:guid}/Lines/{lineId:guid}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> DeleteLine(Guid id, Guid lineId, CancellationToken ct) => Act(id, async owner =>
        await _repos.Billing(Tenant).DeleteRateLineAsync(owner, id, lineId, ct)
            ? (id, "ลบราคาแล้ว")
            : throw new InvalidOperationException("ลบไม่ได้"), ct);

    [HttpPost("{id:guid}/Surcharges")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> Surcharge(Guid id, string? code, string? name, string? appliesTo, string measure, string? weightBasis,
        string? scope, decimal? rangeFrom, decimal? rangeTo, string? matchText, string? amountType, decimal amount, CancellationToken ct) =>
        Act(id, async owner =>
        {
            await _billing.SaveSurchargeAsync(Tenant, owner, id, new SurchargeInput(code ?? "", name ?? "",
                string.IsNullOrWhiteSpace(appliesTo) ? null : appliesTo, measure ?? "", weightBasis ?? "Actual", scope ?? "PerParcel",
                rangeFrom, rangeTo, matchText, amountType ?? "Fixed", amount), _user.UserId, ct);
            return (id, "บันทึกค่าบวกเพิ่มแล้ว");
        }, ct);

    [HttpPost("{id:guid}/Surcharges/{ruleId:guid}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.RATE_CARDS", PermissionAction.Edit)]
    public Task<IActionResult> DeleteSurcharge(Guid id, Guid ruleId, CancellationToken ct) => Act(id, async owner =>
        await _repos.Billing(Tenant).DeleteSurchargeAsync(owner, id, ruleId, ct)
            ? (id, "ลบค่าบวกเพิ่มแล้ว")
            : throw new InvalidOperationException("ลบไม่ได้"), ct);

    // Post-redirect-get with a message; validation errors come back as InvalidOperationException.
    private async Task<IActionResult> Act(Guid? id, Func<Guid, Task<(Guid Id, string Message)>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            var (cardId, msg) = await action(owner.Id);
            TempData["BillingMessage"] = msg;
            return RedirectToAction(nameof(Edit), new { id = cardId });
        }
        catch (InvalidOperationException e)
        {
            TempData["BillingError"] = e.Message;
            return id is { } back ? RedirectToAction(nameof(Edit), new { id = back }) : RedirectToAction(nameof(Index));
        }
    }
}
