using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.TaxDocs;
using WMS.Common.Auth;
using WMS.Web.Filters;
using WMS.Web.Services.Oms.Platforms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// One order's buyer documents.
//   GET  /Oms/TaxDocs/Order/{orderId}               documents + buyer requests + issue buttons
//   POST /Oms/TaxDocs/Order/{orderId}/Issue          docType (+ requestId for a full tax invoice)
//   POST /Oms/TaxDocs/Order/{orderId}/Request        staff types the buyer's invoice details
//   POST /Oms/TaxDocs/Requests/{id}/Reject
//   GET  /Oms/TaxDocs/Docs/{id}                      printable A4 document
//   POST /Oms/TaxDocs/Docs/{id}/Cancel
//   GET  /Oms/TaxDocs/Docs/{id}/CreditNote           choose lines / quantity / shipping to credit
//   POST /Oms/TaxDocs/Docs/{id}/CreditNote           reason, qty_{lineNo}, shipping
public sealed partial class OmsTaxDocsController
{
    [HttpGet("Order/{orderId:guid}")]
    public async Task<IActionResult> Order(Guid orderId, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        var repo = _repos.TaxDocs(Tenant);
        var order = await repo.GetOrderAsync(owner.Id, orderId, ct);
        if (order is null) return NotFound();
        ViewData["OmsNav"] = "taxdocs";
        return View(new OmsTaxOrderViewModel
        {
            Owner = owner,
            Order = order,
            Profile = await repo.GetProfileAsync(owner.Id, ct),
            Documents = await repo.GetForOrderAsync(owner.Id, orderId, ct),
            Requests = await repo.GetRequestsAsync(owner.Id, null, orderId, ct),
            QrBaseUrl = QrBase(),
            CanAdd = await CanAsync(PermissionAction.Add, ct),
            CanEdit = await CanAsync(PermissionAction.Edit, ct),
            CanApprove = await CanAsync(PermissionAction.Approve, ct),
        });
    }

    [HttpPost("Order/{orderId:guid}/Issue")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Add)]
    public Task<IActionResult> Issue(Guid orderId, string docType, Guid? requestId, CancellationToken ct) =>
        OrderActionAsync(orderId, async o =>
        {
            var (id, number) = await _docs.IssueAsync(Tenant, o, orderId, docType, requestId, _user.UserId, ct);
            TempData["TaxMessage"] = $"ออก{TaxDocCalculator.Label(docType)} {number} แล้ว";
            return RedirectToAction(nameof(Doc), new { id });
        }, ct);

    [HttpPost("Order/{orderId:guid}/Request")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Add)]
    public Task<IActionResult> SaveRequest(Guid orderId, BuyerForm form, CancellationToken ct) =>
        OrderActionAsync(orderId, async o =>
        {
            await _docs.SaveStaffRequestAsync(Tenant, o, orderId, form, _user.UserId, ct);
            TempData["TaxMessage"] = "บันทึกข้อมูลผู้ซื้อแล้ว กด \"ออกใบกำกับเต็มรูป\" ที่คำขอ";
            return RedirectToAction(nameof(Order), new { orderId });
        }, ct);

    [HttpPost("Requests/{id:guid}/Reject")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Edit)]
    public async Task<IActionResult> Reject(Guid id, Guid orderId, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            await _docs.RejectRequestAsync(Tenant, owner.Id, id, _user.UserId, ct);
            TempData["TaxMessage"] = "ปฏิเสธคำขอแล้ว";
        }
        catch (TaxDocException e) { TempData["TaxError"] = e.Message; }
        return orderId == Guid.Empty ? RedirectToAction(nameof(Index), new { tab = "requests" }) : RedirectToAction(nameof(Order), new { orderId });
    }

    [HttpGet("Docs/{id:guid}")]
    public async Task<IActionResult> Doc(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        var detail = await _repos.TaxDocs(Tenant).GetDocumentAsync(owner.Id, id, ct);
        if (detail is null) return NotFound();
        ViewData["OmsNav"] = "taxdocs";
        // A credit note shows the invoice value, what earlier notes took off, this difference and what remains.
        decimal? original = null, before = null;
        if (detail.Doc.DocType == "CreditNote" && detail.Doc.ReplacesDocumentId is { } inv)
        {
            var basis = await _docs.GetCreditBasisAsync(Tenant, owner.Id, inv, ct);
            original = basis.Original.Doc.SubTotal;
            before = basis.Credits.Where(c => string.CompareOrdinal(c.Doc.DocNumber, detail.Doc.DocNumber) < 0).Sum(c => c.Doc.SubTotal);
        }
        return View(new OmsTaxDocPrintViewModel
        {
            Detail = detail,
            CreditOriginalSubTotal = original,
            CreditBeforeSubTotal = before,
            // Full tax ID is needed on a full invoice / credit note; decrypted only for rendering, never stored in plain text.
            BuyerTaxId = detail.Doc.DocType is "FullTaxInvoice" or "CreditNote" ? _docs.RevealTaxId(detail.Doc.BuyerTaxIdEncrypted) : null,
            QrUrl = detail.Doc.QrToken is { } t && detail.Doc.Status == "Issued" ? QrBase() + t : null,
            CanApprove = await CanAsync(PermissionAction.Approve, ct),
        });
    }

    [HttpPost("Docs/{id:guid}/Cancel")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Approve)]
    public async Task<IActionResult> Cancel(Guid id, string? reason, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            await _docs.CancelAsync(Tenant, owner.Id, id, reason ?? "", _user.UserId, ct);
            TempData["TaxMessage"] = "ยกเลิกเอกสารแล้ว";
        }
        catch (TaxDocException e) { TempData["TaxError"] = e.Message; }
        catch (KeyNotFoundException) { return NotFound(); }
        return RedirectToAction(nameof(Doc), new { id });
    }

    [HttpGet("Docs/{id:guid}/CreditNote")]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Approve)]
    public async Task<IActionResult> CreditNoteForm(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        CreditBasis basis;
        try { basis = await _docs.GetCreditBasisAsync(Tenant, owner.Id, id, ct); }
        catch (KeyNotFoundException) { return NotFound(); }
        var d = basis.Original.Doc;
        if (d.Status != "Issued" || d.DocType is not ("AbbreviatedTaxInvoice" or "FullTaxInvoice") || basis.FullyCredited)
        {
            TempData["TaxError"] = basis.FullyCredited ? "ใบกำกับนี้ลดหนี้ครบแล้ว" : "ออกใบลดหนี้ได้เฉพาะใบกำกับภาษีที่ยังใช้อยู่";
            return RedirectToAction(nameof(Doc), new { id });
        }
        ViewData["OmsNav"] = "taxdocs";
        return View("CreditNote", new OmsCreditNoteViewModel { Basis = basis });
    }

    [HttpPost("Docs/{id:guid}/CreditNote")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Approve)]
    public async Task<IActionResult> CreditNote(Guid id, string? reason, string? mode, decimal? shipping, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        // mode=all (or no lines posted): credit everything still open; otherwise the quantities typed per line.
        List<CreditLineInput>? lines = null;
        if (mode != "all")
        {
            lines = new List<CreditLineInput>();
            foreach (var (key, value) in Request.Form)
                if (key.StartsWith("qty_", StringComparison.Ordinal) && int.TryParse(key[4..], out var no)
                    && decimal.TryParse(value.ToString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var q)
                    && q != 0)
                    lines.Add(new CreditLineInput(no, q));
            if (lines.Count == 0 && shipping is null) lines = null;
        }
        try
        {
            var (cn, number) = await _docs.CreditNoteAsync(Tenant, owner.Id, id, reason ?? "", _user.UserId,
                lines, mode == "all" ? null : shipping ?? 0, ct);
            TempData["TaxMessage"] = $"ออกใบลดหนี้ {number} แล้ว";
            return RedirectToAction(nameof(Doc), new { id = cn });
        }
        catch (TaxDocException e) { TempData["TaxError"] = e.Message; }
        catch (KeyNotFoundException) { return NotFound(); }
        return mode == "all" ? RedirectToAction(nameof(Doc), new { id }) : RedirectToAction(nameof(CreditNoteForm), new { id });
    }

    private async Task<IActionResult> OrderActionAsync(Guid orderId, Func<Guid, Task<IActionResult>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try { return await action(owner.Id); }
        catch (TaxDocException e) { TempData["TaxError"] = e.Message; }
        catch (KeyNotFoundException) { return NotFound(); }
        return RedirectToAction(nameof(Order), new { orderId });
    }

    private string QrBase() =>
        $"{OmsPlatformUrls.BaseUrl(HttpContext.Request, _config)}/tax/{Uri.EscapeDataString(User.FindFirst(WmsClaimTypes.TenantCode)?.Value ?? "")}/";
}
