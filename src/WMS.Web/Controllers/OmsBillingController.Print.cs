using Microsoft.AspNetCore.Mvc;
using WMS.Web.Services.Printing;

namespace WMS.Web.Controllers;

// Invoice + credit note on the shared print template (docs "invoice" / "creditnote", warehouse standard form).
//   GET /Oms/Billing/Invoices/{id}/Print     GET /Oms/Billing/CreditNotes/{id}/Print   (?paper=&density=&auto=1)
public sealed partial class OmsBillingController
{
    [HttpGet("Invoices/{id:guid}/Print")]
    public async Task<IActionResult> InvoicePrint(Guid id, string? paper, string? density, bool? auto, [FromServices] PrintDocService print, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        var doc = await _repos.Billing(Tenant).GetInvoiceAsync(owner.Id, id, ct);
        if (doc is null) return NotFound();
        var url = $"{Request.Scheme}://{Request.Host}{Url.Action(nameof(InvoiceDoc), new { id })}";
        var form = await print.FormAsync(PrintForms.Invoice, null, PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(null, url, null, false, auto == true, ct);
        return View("~/Views/Print/Money.cshtml", new MoneyPrintModel(form, head, OmsPrintMap.Invoice(doc, await IssuerForAsync(doc.Invoice, ct), url)));
    }

    [HttpGet("CreditNotes/{id:guid}/Print")]
    public async Task<IActionResult> CreditNotePrint(Guid id, string? paper, string? density, bool? auto, [FromServices] PrintDocService print, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        var repo = _repos.Billing(Tenant);
        var cn = await repo.GetCreditNoteAsync(owner.Id, id, ct);
        if (cn is null) return NotFound();
        var inv = await repo.GetInvoiceAsync(owner.Id, cn.InvoiceId, ct);
        if (inv is null) return NotFound();
        var all = await repo.GetCreditNotesAsync(owner.Id, cn.InvoiceId, ct);
        var before = all.Where(c => c.Status == "Issued" && c.Id != cn.Id && c.CreatedAt < cn.CreatedAt).Sum(c => c.Amount);
        var url = $"{Request.Scheme}://{Request.Host}{Url.Action(nameof(CreditNoteDoc), new { id })}";
        var form = await print.FormAsync(PrintForms.CreditNote, null, PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(null, url, null, false, auto == true, ct);
        return View("~/Views/Print/Money.cshtml", new MoneyPrintModel(form, head, OmsPrintMap.CreditNote(cn, inv, before, await IssuerForAsync(inv.Invoice, ct), url)));
    }
}
