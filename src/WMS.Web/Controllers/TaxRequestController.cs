using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.TaxDocs;
using WMS.Web.Services.Oms.Platforms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Public page behind the QR printed on a receipt / abbreviated tax invoice: the buyer types the
// details for a full tax invoice. No login. The tenant comes from the URL, the order from the
// random token; nothing here shows the buyer more than the document number, order number and total.
//   GET  /tax/{tenantCode}/{token}
//   POST /tax/{tenantCode}/{token}
[AllowAnonymous]
[Route("tax/{tenantCode}/{token}")]
public sealed class TaxRequestController : Controller
{
    private readonly IOmsTenantResolver _tenants;
    private readonly ITaxDocService _docs;

    public TaxRequestController(IOmsTenantResolver tenants, ITaxDocService docs)
    {
        _tenants = tenants;
        _docs = docs;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string tenantCode, string token, CancellationToken ct)
    {
        var target = await FindAsync(tenantCode, token, ct);
        if (target is null) return View("NotFound");
        return View(new TaxRequestFormViewModel { Target = target.Value.Target, TenantCode = tenantCode, Token = token });
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(string tenantCode, string token, BuyerForm form, CancellationToken ct)
    {
        var found = await FindAsync(tenantCode, token, ct);
        if (found is null) return View("NotFound");
        var (tenantId, target) = found.Value;
        try
        {
            await _docs.SubmitPublicAsync(tenantId, token, form, ct);
            return View(new TaxRequestFormViewModel { Target = target, TenantCode = tenantCode, Token = token, Sent = true });
        }
        catch (TaxDocException e)
        {
            return View(new TaxRequestFormViewModel
            {
                Target = target, TenantCode = tenantCode, Token = token, Error = e.Message,
                BuyerType = form.BuyerType is "Company" ? "Company" : "Individual", BuyerName = form.BuyerName, TaxId = form.TaxId,
                BranchCode = form.BranchCode, Address = form.Address, Email = form.Email, Phone = form.Phone,
            });
        }
    }

    private async Task<(Guid TenantId, WMS.DAL.Repositories.Oms.TaxQrTarget Target)?> FindAsync(string tenantCode, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantCode) || tenantCode.Length > 50) return null;
        var tenantId = await _tenants.ResolveAsync(tenantCode, ct);
        if (tenantId is null) return null;
        try { return (tenantId.Value, await _docs.FindQrAsync(tenantId.Value, token, ct)); }
        catch (KeyNotFoundException) { return null; }
    }
}
