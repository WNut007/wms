using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Billing;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Service invoice to the owner from a confirmed run.
//   POST /Oms/Billing/Runs/{id}/Invoice          draft invoice (VAT, withholding, due date)
//   GET  /Oms/Billing/Invoices/{id}              printable A4 invoice
//   POST /Oms/Billing/Invoices/{id}/{Issue|Paid|Void}   (void: draft only; an issued invoice needs a credit note)
public sealed partial class OmsBillingController
{
    [HttpPost("Runs/{id:guid}/Invoice")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public async Task<IActionResult> Invoice(Guid id, DateTime? invoiceDate, int? dueDays, decimal vatRate = 7, decimal whtRate = 3,
        CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        var date = (invoiceDate ?? BillingService.TodayBangkok(TimeProvider.System)).Date;
        try
        {
            var inv = await _billing.CreateInvoiceAsync(Tenant, owner.Id, id,
                new InvoiceInput(date, dueDays is > 0 and <= 365 ? date.AddDays(dueDays.Value) : null, vatRate, whtRate), _user.UserId, ct);
            return RedirectToAction(nameof(InvoiceDoc), new { id = inv });
        }
        catch (InvalidOperationException e)
        {
            TempData["BillingError"] = e.Message;
            return RedirectToAction(nameof(Run), new { id });
        }
    }

    [HttpGet("Invoices/{id:guid}")]
    public async Task<IActionResult> InvoiceDoc(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        var doc = await _repos.Billing(Tenant).GetInvoiceAsync(owner.Id, id, ct);
        if (doc is null) return NotFound();
        ViewData["OmsNav"] = "billing";
        ViewData["CanAuthor"] = await CanAsync("BILLING.INVOICES", PermissionAction.Add, ct);
        ViewData["CanApprove"] = await CanAsync("BILLING.INVOICES", PermissionAction.Approve, ct);
        ViewData["Issuer"] = await IssuerForAsync(doc.Invoice, ct);
        return View("Invoice", doc);
    }

    [HttpPost("Invoices/{id:guid}/Issue")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Approve)]
    public Task<IActionResult> Issue(Guid id, CancellationToken ct) =>
        InvoiceActionAsync(id, o => _repos.Billing(Tenant).SetInvoiceStatusAsync(o, id, "Draft", "Issued", _user.UserId, ct),
            "ออกใบแจ้งหนี้แล้ว", "ออกได้เฉพาะใบที่ยังเป็นร่าง", ct);

    [HttpPost("Invoices/{id:guid}/Paid")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Approve)]
    public Task<IActionResult> Paid(Guid id, CancellationToken ct) =>
        InvoiceActionAsync(id, o => _repos.Billing(Tenant).SetInvoiceStatusAsync(o, id, "Issued", "Paid", _user.UserId, ct),
            "บันทึกว่าชำระแล้ว", "บันทึกชำระได้เฉพาะใบที่ออกแล้ว", ct);

    [HttpPost("Invoices/{id:guid}/Void")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Add)]
    public Task<IActionResult> VoidInvoice(Guid id, CancellationToken ct) =>
        InvoiceActionAsync(id, o => _repos.Billing(Tenant).VoidInvoiceAsync(o, id, _user.UserId, ct),
            "ยกเลิกใบแจ้งหนี้แล้ว รอบกลับเป็น \"ยืนยันแล้ว\"", "ยกเลิกได้เฉพาะใบที่ยังเป็นร่าง ใบที่ออกแล้วต้องออกใบลดหนี้", ct);

    private async Task<IActionResult> InvoiceActionAsync(Guid id, Func<Guid, Task<bool>> action, string ok, string fail, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        var done = await action(owner.Id);
        TempData[done ? "BillingMessage" : "BillingError"] = done ? ok : fail;
        return RedirectToAction(nameof(InvoiceDoc), new { id });
    }
}
