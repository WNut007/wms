using WMS.BLL.Services.Files;
using System.Security.Cryptography;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Oms.Verification;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.Services.Storage;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Payment slip + order verification.
//   GET  /Oms/Verify                      queue: slips (waiting / done / all) + flagged orders
//   GET  /Oms/Verify/Grid                 slips grid (server paging)
//   GET  /Oms/Verify/Flagged              flagged orders grid
//   POST /Oms/Verify/Upload               attach a slip to an order (order panel)
//   GET  /Oms/Verify/Slip/{id}            slip: image, values, checks, approve / reject
//   (slip actions, order actions, settings: OmsVerifyController.Actions.cs)
[Authorize]
[Route("Oms/Verify")]
[RequirePermission("OMS.VERIFY", PermissionAction.View)]
public sealed partial class OmsVerifyController : Controller
{
    private const int PageSize = 50;
    private static readonly string[] Views = { "waiting", "done", "all" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly IVerificationService _verify;
    private readonly IDocumentStorageService _storage;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;
    private readonly IBackgroundJobClient _jobs;

    public OmsVerifyController(IOmsRepositoryFactory repos, IVerificationService verify, IDocumentStorageService storage, IOmsOwnerContext owner,
        ITenantContext tenant, ICurrentUser user, IPermissionService perms, IBackgroundJobClient jobs)
    {
        _repos = repos;
        _verify = verify;
        _storage = storage;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
        _jobs = jobs;
    }

    private Guid Tenant => _tenant.RequireTenantId();

    private async Task<bool> CanAsync(string action, CancellationToken ct) =>
        _user.UserId is { } uid && await _perms.HasPermissionAsync(uid, Tenant, "OMS.VERIFY", action, ct);

    [HttpGet("")]
    public async Task<IActionResult> Index(string? tab, string? view, string? q, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "verify";
        var repo = _repos.Verification(Tenant);
        return View(new OmsVerifyViewModel
        {
            Owner = owner,
            Counts = await repo.GetCountsAsync(owner.Id, ct),
            Tab = tab == "orders" ? "orders" : "slips",
            View = Views.Contains(view) ? view! : "waiting",
            Search = Clean(q),
            AiEnabled = _verify.AiEnabled,
            HasAccounts = (await repo.GetAccountsAsync(owner.Id, activeOnly: true, ct)).Count > 0,
        });
    }

    [HttpGet("Grid")]
    public async Task<IActionResult> Grid(string? view, string? q, int page = 1, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var filter = new SlipFilter(Clean(q), Views.Contains(view) ? view! : "waiting", Math.Max(1, page), PageSize);
        var (rows, total) = await _repos.Verification(Tenant).GetSlipPageAsync(owner.Id, filter, ct);
        return PartialView("_Grid", new OmsSlipGridViewModel { Rows = rows, Total = total, Page = filter.Page, PageSize = PageSize, View = filter.View, Search = filter.Search });
    }

    [HttpGet("Flagged")]
    public async Task<IActionResult> Flagged(string? q, int page = 1, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var p = Math.Max(1, page);
        var (rows, total) = await _repos.Verification(Tenant).GetFlaggedPageAsync(owner.Id, Clean(q), p, PageSize, ct);
        return PartialView("_Flagged", new OmsFlaggedGridViewModel
        {
            Rows = rows, Total = total, Page = p, PageSize = PageSize, Search = Clean(q), CanDecide = await CanAsync(PermissionAction.Approve, ct),
        });
    }

    [HttpPost("Upload")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(12 * 1024 * 1024)]
    [RequirePermission("OMS.VERIFY", PermissionAction.Add)]
    public async Task<IActionResult> Upload(Guid orderId, IFormFile? file, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        string? error = null;
        if (file is null || file.Length == 0) error = "เลือกไฟล์สลิป";
        else if (file.Length > OmsSlipImageSource.MaxBytes) error = "ไฟล์ใหญ่เกิน 10 MB";
        else if (file.ContentType is not ("image/png" or "image/jpeg" or "image/webp")) error = "แนบได้เฉพาะรูป PNG / JPG / WEBP";
        if (error is not null)
        {
            TempData["VerifyError"] = error;
            return RedirectToAction(nameof(Index));
        }

        await using var buffer = new MemoryStream();
        await file!.CopyToAsync(buffer, ct);
        var sha = SHA256.HashData(buffer.ToArray());
        buffer.Position = 0;
        Guid? stored = null;
        try
        {
            var meta = await _storage.UploadAsync(buffer, Path.GetFileName(file.FileName), file.ContentType, "ChannelOrder", orderId.ToString(),
                "PaymentSlip", _user.UserId?.ToString() ?? "", ct,
                new FileContext(FileClass: FileClasses.PaymentSlip, OwnerId: owner.Id));
            stored = meta.DocumentId;
            var slipId = await _verify.AttachSlipAsync(Tenant, owner.Id, orderId, meta.DocumentId, sha, "Upload", _user.UserId, ct);
            if (_verify.AiEnabled)
                _jobs.Enqueue<OmsVerifyJob>(j => j.ReadSlipAsync(Tenant, owner.Id, slipId));
            TempData["VerifyMessage"] = _verify.AiEnabled ? "แนบสลิปแล้ว AI กำลังอ่าน (ไม่กี่วินาที)" : "แนบสลิปแล้ว กรอกข้อมูลจากสลิปเพื่อตรวจ";
            return RedirectToAction(nameof(Slip), new { id = slipId });
        }
        catch (Exception e) when (e is VerificationException or KeyNotFoundException or StorageValidationException)
        {
            if (stored is { } fileId) await _storage.DeleteAsync(fileId, CancellationToken.None);   // no slip row points at it
            TempData["VerifyError"] = e.Message;
            return RedirectToAction(nameof(Index));
        }
    }

    [HttpGet("Slip/{id:guid}")]
    public async Task<IActionResult> Slip(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "verify";
        var repo = _repos.Verification(Tenant);
        var slip = await repo.GetSlipAsync(owner.Id, id, ct);
        if (slip is null) return NotFound();
        return View(new OmsSlipViewModel
        {
            Owner = owner,
            Slip = slip,
            Checks = (await repo.GetResultsAsync(owner.Id, slip.ChannelOrderId, ct)).Where(c => c.PaymentSlipId == id).ToList(),
            AiEnabled = _verify.AiEnabled,
            CanEdit = await CanAsync(PermissionAction.Edit, ct),
            CanDecide = await CanAsync(PermissionAction.Approve, ct),
        });
    }

    // The image, only through its slip (owner-checked).
    [HttpGet("Slip/{id:guid}/File")]
    public async Task<IActionResult> SlipFile(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var slip = await _repos.Verification(Tenant).GetSlipAsync(owner.Id, id, ct);
        if (slip is null) return NotFound();
        var stream = await _storage.GetStreamAsync(slip.FileId, ct, "Viewed");
        if (stream is not { } s) return NotFound();
        Response.Headers.CacheControl = "private, max-age=300";
        return File(s.Stream, s.Metadata.ContentType);
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim()[..Math.Min(s.Trim().Length, 100)];
}
