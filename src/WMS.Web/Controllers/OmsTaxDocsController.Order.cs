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
//   POST /Oms/TaxDocs/Docs/{id}/{Cancel|CreditNote}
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
        return View(new OmsTaxDocPrintViewModel
        {
            Detail = detail,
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

    [HttpPost("Docs/{id:guid}/CreditNote")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Approve)]
    public async Task<IActionResult> CreditNote(Guid id, string? reason, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            var (cn, number) = await _docs.CreditNoteAsync(Tenant, owner.Id, id, reason ?? "", _user.UserId, ct);
            TempData["TaxMessage"] = $"ออกใบลดหนี้ {number} แล้ว";
            return RedirectToAction(nameof(Doc), new { id = cn });
        }
        catch (TaxDocException e) { TempData["TaxError"] = e.Message; }
        catch (KeyNotFoundException) { return NotFound(); }
        return RedirectToAction(nameof(Doc), new { id });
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
