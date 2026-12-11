using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Cash on delivery for carrier parcels of off-platform orders.
//   GET  /Oms/Cod            summary + list + carrier statement import + history
//   GET  /Oms/Cod/List       list partial (htmx)
//   POST /Oms/Cod/Import     carrier COD statement (.xlsx / .csv: tracking + amount) → match parcels
// Pending → Collected (parcel delivered) → Remitted (statement imported, amount equal)
// or Disputed (amount differs) / NotCollected (returned, lost, cancelled).
[Authorize]
[Route("Oms/Cod")]
[RequirePermission("OMS.COD", PermissionAction.View)]
public sealed partial class OmsCodController : Controller
{
    private const long MaxUpload = 10 * 1024 * 1024;
    private static readonly string[] Statuses = { "Pending", "Collected", "Remitted", "Disputed", "NotCollected" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;

    public OmsCodController(IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user, IPermissionService perms)
    {
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? status, string? q, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "cod";
        return View(await BuildAsync(owner, status, q, ct));
    }

    [HttpGet("List")]
    public async Task<IActionResult> List(string? status, string? q, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NoContent() : PartialView("_Grid", await BuildAsync(owner, status, q, ct));
    }

    [HttpPost("Import")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxUpload + 64 * 1024)]
    [RequirePermission("OMS.COD", PermissionAction.Edit)]
    public async Task<IActionResult> Import(Guid accountId, string? remittanceRef, DateTime? remittedAt, IFormFile? file, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var repo = _repos.Shipping(_tenant.RequireTenantId());

        IActionResult Fail(params string[] errors) => PartialView("_ImportResult", new OmsRemittanceResultViewModel { Errors = errors });

        var account = await repo.GetAccountAsync(owner.Id, accountId, ct);
        if (account is null) return Fail("เลือกบัญชีขนส่ง");
        var reference = (remittanceRef ?? "").Trim();
        if (reference.Length is 0 or > 100) return Fail("กรอกเลขที่ใบโอน / รอบโอนของขนส่ง (ไม่เกิน 100 ตัวอักษร)");
        if (file is null || file.Length == 0) return Fail("เลือกไฟล์ statement (.xlsx หรือ .csv)");
        if (file.Length > MaxUpload) return Fail("ไฟล์ใหญ่เกิน 10 MB");
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".csv")) return Fail("รองรับเฉพาะไฟล์ .xlsx และ .csv");
        if (await repo.RemittanceExistsAsync(account.Id, reference, ct)) return Fail($"รอบโอน {reference} ของบัญชีนี้นำเข้าไปแล้ว");

        RemittanceFileParser.Result parsed;
        try
        {
            await using var s = file.OpenReadStream();
            parsed = RemittanceFileParser.Parse(s, file.FileName);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Fail("อ่านไฟล์ไม่ได้ ตรวจว่าเป็นไฟล์ Excel หรือ CSV ที่ถูกต้อง");
        }
        if (parsed.Lines.Count == 0) return Fail(parsed.Errors.DefaultIfEmpty("ไม่พบแถวข้อมูลในไฟล์").ToArray());

        var date = (remittedAt ?? DateTime.Today).Date;
        var lines = await repo.ImportRemittanceAsync(account.Id, reference, date, parsed.Lines, _user.UserId, ct);
        OmsToast.Set(Response, $"นำเข้ารอบโอน {reference} แล้ว ตรงกัน {lines.Count(l => l.MatchStatus == "Matched"):N0} จาก {lines.Count:N0} รายการ");
        return PartialView("_ImportResult", new OmsRemittanceResultViewModel
        {
            AccountName = account.AccountName,
            RemittanceRef = reference,
            Lines = lines,
            Errors = parsed.Errors,
        });
    }

    private async Task<OmsCodViewModel> BuildAsync(LookupItem owner, string? status, string? q, CancellationToken ct)
    {
        var t = _tenant.RequireTenantId();
        var repo = _repos.Shipping(t);
        var st = Statuses.Contains(status) ? status : null;
        var search = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        return new OmsCodViewModel
        {
            Owner = owner,
            Summary = await repo.GetCodSummaryAsync(owner.Id, ct),
            Rows = await repo.GetCodAsync(new CodFilter(owner.Id, st, search), ct),
            Accounts = (await repo.GetAccountsAsync(owner.Id, ct)).Where(a => a.CodEnabled).ToList(),
            Remittances = await repo.GetRemittancesAsync(owner.Id, 20, ct),
            Status = st,
            Search = search,
            CanEdit = _user.UserId is { } u && await _perms.HasPermissionAsync(u, t, "OMS.COD", PermissionAction.Edit, ct),
        };
    }
}
