using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Oms.TaxDocs;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Buyer documents issued in the Owner's name: receipts, abbreviated / full tax invoices, credit notes.
//   GET  /Oms/TaxDocs                     documents (grid loads by htmx) + requests tab
//   GET  /Oms/TaxDocs/Grid                documents grid page (server paging, search, filters)
//   GET  /Oms/TaxDocs/Profile             seller identity + what goes in the box
//   POST /Oms/TaxDocs/Profile
//   (order page, issue, cancel, credit note, print: OmsTaxDocsController.Order.cs)
[Authorize]
[Route("Oms/TaxDocs")]
[RequirePermission("OMS.TAX_DOCS", PermissionAction.View)]
public sealed partial class OmsTaxDocsController : Controller
{
    private const int PageSize = 50;
    private static readonly string[] DocTypes = { "Receipt", "AbbreviatedTaxInvoice", "FullTaxInvoice", "CreditNote" };
    private static readonly string[] Statuses = { "Issued", "Cancelled", "Replaced" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly ITaxDocService _docs;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;
    private readonly IConfiguration _config;

    public OmsTaxDocsController(IOmsRepositoryFactory repos, ITaxDocService docs, IOmsOwnerContext owner, ITenantContext tenant,
        ICurrentUser user, IPermissionService perms, IConfiguration config)
    {
        _repos = repos;
        _docs = docs;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
        _config = config;
    }

    private Guid Tenant => _tenant.RequireTenantId();

    private async Task<bool> CanAsync(string action, CancellationToken ct) =>
        _user.UserId is { } uid && await _perms.HasPermissionAsync(uid, Tenant, "OMS.TAX_DOCS", action, ct);

    [HttpGet("")]
    public async Task<IActionResult> Index(string? tab, string? q, string? type, string? status, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "taxdocs";
        var repo = _repos.TaxDocs(Tenant);
        var t = tab == "requests" ? "requests" : "docs";
        return View(new OmsTaxDocsViewModel
        {
            Owner = owner,
            Counts = await repo.GetCountsAsync(owner.Id, ct),
            Tab = t,
            Search = Clean(q),
            DocType = DocTypes.Contains(type) ? type : null,
            Status = Statuses.Contains(status) ? status : null,
            HasProfile = await repo.GetProfileAsync(owner.Id, ct) is not null,
            Requests = t == "requests" ? await repo.GetRequestsAsync(owner.Id, status is "Issued" or "Rejected" ? status : "Pending", null, ct)
                                       : Array.Empty<BuyerInvoiceRequestRow>(),
            CanEdit = await CanAsync(PermissionAction.Edit, ct),
        });
    }

    [HttpGet("Grid")]
    public async Task<IActionResult> Grid(string? q, string? type, string? status, int page = 1, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var filter = new TaxDocFilter(Clean(q), DocTypes.Contains(type) ? type : null, Statuses.Contains(status) ? status : null,
            Math.Max(1, page), PageSize);
        var (rows, total) = await _repos.TaxDocs(Tenant).GetPagedAsync(owner.Id, filter, ct);
        return PartialView("_Grid", new OmsTaxDocGridViewModel
        {
            Rows = rows, Total = total, Page = filter.Page, PageSize = PageSize, Search = filter.Search, DocType = filter.DocType, Status = filter.Status,
        });
    }

    [HttpGet("Profile")]
    public async Task<IActionResult> Profile(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "taxdocs";
        var p = await _repos.TaxDocs(Tenant).GetProfileAsync(owner.Id, ct);
        return View(new OmsTaxProfileViewModel
        {
            Owner = owner,
            IsNew = p is null,
            Profile = p ?? new OwnerDocProfileRow(owner.Id, true, owner.Name, null, "00000", null, "AbbreviatedTaxInvoice", true, true, false, true, 0),
        });
    }

    [HttpPost("Profile")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.TAX_DOCS", PermissionAction.Edit)]
    public async Task<IActionResult> Profile(OwnerDocProfileInput input, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            await _docs.SaveProfileAsync(Tenant, owner.Id, input, _user.UserId, ct);
            TempData["TaxMessage"] = "บันทึกข้อมูลผู้ออกเอกสารแล้ว";
            return RedirectToAction(nameof(Index));
        }
        catch (TaxDocException e)
        {
            ViewData["OmsNav"] = "taxdocs";
            return View(new OmsTaxProfileViewModel
            {
                Owner = owner,
                Error = e.Message,
                Profile = new OwnerDocProfileRow(owner.Id, input.IsVatRegistered, input.SellerLegalName, input.SellerTaxId, input.SellerBranchCode,
                    input.SellerAddress, input.BoxDocumentType, input.PrintRequestQr, input.QrRequiresDelivered, input.AutoIssueFromPlatformRequest,
                    input.VatIncludedInPrice, input.Version),
            });
        }
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim()[..Math.Min(s.Trim().Length, 100)];
}
