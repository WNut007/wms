using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.TaxDocs;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Billing;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Our company (the 3PL) as printed on billing invoices.
//   GET  /Billing/Issuer
//   POST /Billing/Issuer
public sealed partial class BillingController
{
    [HttpGet("Issuer")]
    public async Task<IActionResult> Issuer(CancellationToken ct)
    {
        ViewData["OmsNav"] = "billing";
        ViewData["CanEdit"] = await CanAsync("BILLING.INVOICES", PermissionAction.Approve, ct);
        var p = await _oms.TaxDocs(Tenant).GetIssuerAsync(ct) ?? new IssuerProfileRow("", null, "00000", null, null, null, null, 0);
        return View("Issuer", p);
    }

    [HttpPost("Issuer")]
    [ValidateAntiForgeryToken]
    [RequirePermission("BILLING.INVOICES", PermissionAction.Approve)]
    public async Task<IActionResult> Issuer(IssuerProfileRow input, [FromServices] ITaxDocService docs, CancellationToken ct)
    {
        try
        {
            await docs.SaveIssuerAsync(Tenant, input, _user.UserId, ct);
            TempData["BillingMessage"] = "บันทึกข้อมูลบริษัทแล้ว ใบแจ้งหนี้ที่ออกหลังจากนี้จะใช้ข้อมูลนี้";
            return RedirectToAction(nameof(Index));
        }
        catch (TaxDocException e)
        {
            ViewData["OmsNav"] = "billing";
            ViewData["CanEdit"] = true;
            ViewData["Error"] = e.Message;
            return View("Issuer", input);
        }
    }

    // Header on an invoice: frozen copy once issued, today's profile while still a draft.
    private async Task<IssuerProfileRow?> IssuerForAsync(InvoiceRow inv, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(inv.IssuerJson))
        {
            try
            {
                var p = JsonSerializer.Deserialize<IssuerProfileRow>(inv.IssuerJson);
                if (p is not null) return p;
            }
            catch (JsonException) { }
        }
        return inv.Status == "Draft" || string.IsNullOrEmpty(inv.IssuerJson) ? await _oms.TaxDocs(Tenant).GetIssuerAsync(ct) : null;
    }
}
