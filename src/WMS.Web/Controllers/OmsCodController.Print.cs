using Microsoft.AspNetCore.Mvc;
using WMS.Web.Services.Printing;

namespace WMS.Web.Controllers;

// COD payout statement on the shared print template (doc "codpayout", warehouse standard form). Prints every parcel
// unless the form turns the "lines" part off (then totals only).
//   GET /Oms/Cod/Payouts/{id}/Print   (?paper=&density=&auto=1)
public sealed partial class OmsCodController
{
    [HttpGet("Payouts/{id:guid}/Print")]
    public async Task<IActionResult> PayoutPrint(Guid id, string? paper, string? density, bool? auto, [FromServices] PrintDocService print, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        var t = _tenant.RequireTenantId();
        var repo = _repos.Shipping(t);
        var p = await repo.GetPayoutAsync(owner.Id, id, ct);
        if (p is null) return NotFound();
        var form = await print.FormAsync(PrintForms.CodPayout, null, PrintDocService.FromQuery(paper, density), ct);
        var lines = form.Show("lines") ? await repo.GetPayoutLinesAsync(owner.Id, id, 1, 0, ct) : Array.Empty<WMS.DAL.Repositories.Oms.CodPayoutLine>();
        var url = $"{Request.Scheme}://{Request.Host}{Url.Action(nameof(Payout), new { id })}";
        var head = await print.HeaderAsync(null, url, null, false, auto == true, ct);
        var party = await print.Repo.GetOwnerAsync(owner.Id, ct);
        return View("~/Views/Print/Money.cshtml", new MoneyPrintModel(form, head,
            OmsPrintMap.CodPayout(p, lines, party, owner.Name, owner.Code, await _repos.TaxDocs(t).GetIssuerAsync(ct), url)));
    }
}
