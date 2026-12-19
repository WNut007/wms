using Microsoft.AspNetCore.Mvc;
using WMS.Web.Services.Printing;

namespace WMS.Web.Controllers;

// Buyer tax documents on the shared print template (doc "taxdoc", form per Storer = the seller).
//   GET /Oms/TaxDocs/Docs/{id}/Print   (?paper=&density=&auto=1)
public sealed partial class OmsTaxDocsController
{
    [HttpGet("Docs/{id:guid}/Print")]
    public async Task<IActionResult> DocPrint(Guid id, string? paper, string? density, bool? auto, [FromServices] PrintDocService print, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        var detail = await _repos.TaxDocs(Tenant).GetDocumentAsync(owner.Id, id, ct);
        if (detail is null) return NotFound();
        var d = detail.Doc;
        decimal? original = null, before = null;
        if (d.DocType == "CreditNote" && d.ReplacesDocumentId is { } inv)
        {
            var basis = await _docs.GetCreditBasisAsync(Tenant, owner.Id, inv, ct);
            original = basis.Original.Doc.SubTotal;
            before = basis.Credits.Where(c => string.CompareOrdinal(c.Doc.DocNumber, d.DocNumber) < 0).Sum(c => c.Doc.SubTotal);
        }
        // Full tax ID only on a full invoice / credit note; decrypted for rendering, never stored in plain text.
        var taxId = d.DocType is "FullTaxInvoice" or "CreditNote" ? _docs.RevealTaxId(d.BuyerTaxIdEncrypted) : null;
        var requestQr = d.QrToken is { } t && d.Status == "Issued" ? QrBase() + t : null;
        var form = await print.FormAsync(PrintForms.TaxDoc, owner.Id, PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(null, null, null, false, auto == true, ct);
        return View("~/Views/Print/Money.cshtml", new MoneyPrintModel(form, head, OmsPrintMap.TaxDoc(d, detail.Lines, taxId, requestQr, original, before)));
    }
}
