using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Billing;
using WMS.DAL.Repositories.Billing;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Billing;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Billing;

namespace WMS.Web.Controllers;

// 3PL billing for the current owner. Authoring (calculate, manual charges, invoice, void) needs
// BILLING.INVOICES Add; confirming and issuing need Approve (MANAGER approves, ADMIN authors).
//   GET  /Billing?year=&month=          unbilled activities for the month + runs
//   POST /Billing/Calculate             collect + price the month → run
//   GET  /Billing/Runs/{id}             run: totals by activity, charges (server paged), actions
//   GET  /Billing/Runs/{id}/Charges     charges grid page (htmx)
//   GET  /Billing/Runs/{id}/Export      all charges as .xlsx
//   POST /Billing/Runs/{id}/{Recalculate|Confirm|Void|Manual|Manual/{chargeId}/Delete|Invoice}
[Authorize]
[Route("Billing")]
[RequirePermission("BILLING.INVOICES", PermissionAction.View)]
// Shared Billing module: any plan (OMS, WMS or both) with the Billing add-on.
[RequireModule(ProductModule.Billing)]
public sealed partial class BillingController : Controller
{
    private const int PageSize = 100;
    private readonly IBillingRepositoryFactory _repos;
    private readonly IOmsRepositoryFactory _oms;
    private readonly IBillingService _billing;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;

    public BillingController(IBillingRepositoryFactory repos, IOmsRepositoryFactory oms, IBillingService billing, IOmsOwnerContext owner, ITenantContext tenant,
        ICurrentUser user, IPermissionService perms)
    {
        _repos = repos;
        _oms = oms;
        _billing = billing;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
    }

    private Guid Tenant => _tenant.RequireTenantId();

    private async Task<bool> CanAsync(string function, string action, CancellationToken ct) =>
        _user.UserId is { } u && await _perms.HasPermissionAsync(u, Tenant, function, action, ct);

    [HttpGet("")]
    public async Task<IActionResult> Index(int? year, int? month, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "billing";
        var today = BillingService.TodayBangkok(TimeProvider.System);
        var (y, m) = year is >= 2000 and <= 2100 && month is >= 1 and <= 12 ? (year.Value, month.Value) : (today.Year, today.Month);
        var from = new DateTime(y, m, 1);
        var repo = _repos.Billing(Tenant);
        return View(new BillingViewModel
        {
            Owner = owner,
            Year = y,
            Month = m,
            Unbilled = await repo.GetUnbilledSummaryAsync(owner.Id, from, from.AddMonths(1).AddDays(-1), ct),
            Runs = await repo.GetRunsAsync(owner.Id, ct),
            HasActiveCard = (await repo.GetCardsForPricingAsync(owner.Id, from, from.AddMonths(1).AddDays(-1), ct)).Count > 0,
            CanCalculate = await CanAsync("BILLING.INVOICES", PermissionAction.Add, ct),
        });
    }

    [HttpPost("Calculate")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public async Task<IActionResult> Calculate(int year, int month, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            var (runId, o) = await _billing.CalculateMonthAsync(Tenant, owner.Id, year, month, _user.UserId, ct);
            TempData["BillingMessage"] = $"คำนวณแล้ว {o.Activities:#,0} กิจกรรม รวม {o.Total:#,0.00} บาท";
            return RedirectToAction(nameof(Run), new { id = runId });
        }
        catch (InvalidOperationException e)
        {
            TempData["BillingError"] = e.Message;
            return RedirectToAction(nameof(Index), new { year, month });
        }
    }

    [HttpGet("Runs/{id:guid}")]
    public async Task<IActionResult> Run(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        ViewData["OmsNav"] = "billing";
        var detail = await _repos.Billing(Tenant).GetRunAsync(owner.Id, id, 0, ct); // charge lines come by htmx, one page at a time
        if (detail is null) return NotFound();
        return View(new BillingRunViewModel
        {
            Owner = owner,
            Detail = detail,
            CanAuthor = await CanAsync("BILLING.INVOICES", PermissionAction.Add, ct),
            CanApprove = await CanAsync("BILLING.INVOICES", PermissionAction.Approve, ct),
        });
    }

    // One page of charge lines; the run page loads it with htmx (paged on the server).
    [HttpGet("Runs/{id:guid}/Charges")]
    public async Task<IActionResult> Charges(Guid id, int page = 1, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var repo = _repos.Billing(Tenant);
        var detail = await repo.GetRunAsync(owner.Id, id, 0, ct);
        if (detail is null) return NotFound();
        var pages = Math.Max(1, (detail.ChargeCount + PageSize - 1) / PageSize);
        var p = Math.Clamp(page, 1, pages);
        return PartialView("_Charges", new ChargeGridViewModel
        {
            RunId = id,
            Rows = await repo.GetChargeLinesAsync(owner.Id, id, (p - 1) * PageSize, PageSize, ct),
            Total = detail.ChargeCount,
            Page = p,
            PageSize = PageSize,
            CanDeleteManual = detail.Run.Status is "Draft" or "Calculated"
                && await CanAsync("BILLING.INVOICES", PermissionAction.Add, ct),
        });
    }

    [HttpGet("Runs/{id:guid}/Export")]
    public async Task<IActionResult> Export(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var repo = _repos.Billing(Tenant);
        var detail = await repo.GetRunAsync(owner.Id, id, 0, ct);
        if (detail is null) return NotFound();
        var rows = await repo.GetChargeLinesAsync(owner.Id, id, 0, 100_000, ct);
        return File(BillingExcel.Charges(detail.Run, rows), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"{detail.Run.RunNumber}.xlsx");
    }

    [HttpPost("Runs/{id:guid}/Recalculate")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public Task<IActionResult> Recalculate(Guid id, CancellationToken ct) => RunActionAsync(id, async owner =>
    {
        var o = await _billing.RecalculateAsync(Tenant, owner, id, _user.UserId, ct);
        return $"คำนวณใหม่แล้ว {o.Activities:#,0} กิจกรรม รวม {o.Total:#,0.00} บาท";
    }, ct);

    [HttpPost("Runs/{id:guid}/Confirm")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Approve)]
    public Task<IActionResult> Confirm(Guid id, CancellationToken ct) => RunActionAsync(id, async owner =>
        await _repos.Billing(Tenant).ConfirmRunAsync(owner, id, _user.UserId, ct)
            ? "ยืนยันยอดแล้ว ออกใบแจ้งหนี้ได้"
            : throw new InvalidOperationException("ยืนยันได้เฉพาะรอบที่คำนวณแล้ว"), ct);

    [HttpPost("Runs/{id:guid}/Void")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public Task<IActionResult> Void(Guid id, CancellationToken ct) => RunActionAsync(id, async owner =>
        await _repos.Billing(Tenant).VoidRunAsync(owner, id, _user.UserId, ct)
            ? "ยกเลิกรอบนี้แล้ว กิจกรรมกลับไปรอคิดเงิน"
            : throw new InvalidOperationException("ยกเลิกไม่ได้ ต้องยกเลิกใบแจ้งหนี้ (ที่ยังเป็นร่าง) ก่อน"), ct);

    [HttpPost("Runs/{id:guid}/Manual")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public Task<IActionResult> Manual(Guid id, string? description, decimal quantity, decimal unitPrice, CancellationToken ct) =>
        RunActionAsync(id, async owner =>
        {
            await _billing.AddManualChargeAsync(Tenant, owner, id, description, quantity, unitPrice, _user.UserId, ct);
            return "เพิ่มรายการแล้ว";
        }, ct);

    [HttpPost("Runs/{id:guid}/Manual/{chargeId:long}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public Task<IActionResult> DeleteManual(Guid id, long chargeId, CancellationToken ct) => RunActionAsync(id, async owner =>
    {
        await _billing.DeleteManualChargeAsync(Tenant, owner, id, chargeId, _user.UserId, ct);
        return "ลบรายการแล้ว";
    }, ct);

    private async Task<IActionResult> RunActionAsync(Guid id, Func<Guid, Task<string>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try { TempData["BillingMessage"] = await action(owner.Id); }
        catch (InvalidOperationException e) { TempData["BillingError"] = e.Message; }
        catch (KeyNotFoundException) { return NotFound(); }
        return RedirectToAction(nameof(Run), new { id });
    }
}
