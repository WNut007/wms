using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Excel import (new off-platform orders) and Excel update (edit open orders).
//   GET  /Oms/Excel?mode=import|update&job=   page: template, drop zone, last result, recent jobs
//   GET  /Oms/Excel/Template/{mode}            blank template with an example row
//   POST /Oms/Excel/Upload                     save + validate the whole file → job partial
//   GET  /Oms/Excel/Job/{id}                   job partial (polled while Applying)
//   POST /Oms/Excel/Apply/{id}                 user confirms → Hangfire applies it
//   GET  /Oms/Excel/Errors/{id}                rows with problems + reasons (.xlsx)
// Nothing is written to orders until Apply. Every job belongs to the Owner
// picked in the top bar; other Owners' jobs answer 404.
[Authorize]
[Route("Oms/Excel")]
[RequirePermission("OMS.BULK_JOBS", PermissionAction.View)]
public sealed class OmsExcelController : Controller
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOrderImportService _import;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly OmsBulkFileStore _files;
    private readonly IBackgroundJobClient _jobs;

    public OmsExcelController(IOmsRepositoryFactory repos, IOrderImportService import, IOmsOwnerContext owner,
        ITenantContext tenant, ICurrentUser user, OmsBulkFileStore files, IBackgroundJobClient jobs)
    {
        _repos = repos; _import = import; _owner = owner; _tenant = tenant; _user = user; _files = files; _jobs = jobs;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? mode, Guid? job, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "excel";
        var repo = _repos.BulkJobs(_tenant.RequireTenantId());
        var vm = new OmsExcelViewModel { Mode = mode == "update" ? "update" : "import" };
        if (job is Guid id && await LoadAsync(id, owner.Id, ct) is { } j)
        {
            vm.Job = j;
            vm.Mode = j.IsUpdate ? "update" : "import";
        }
        vm.Recent = await repo.GetRecentAsync(owner.Id, 10, ct);
        return View(vm);
    }

    [HttpGet("Template/{mode}")]
    public IActionResult Template(string mode)
    {
        var update = mode == "update";
        return File(OmsExcel.Template(update), XlsxType, update ? "oms-order-update-template.xlsx" : "oms-order-import-template.xlsx");
    }

    [HttpPost("Upload")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(OmsExcel.MaxBytes + 1024 * 1024)]
    [RequirePermission("OMS.BULK_JOBS", PermissionAction.Add)]
    public async Task<IActionResult> Upload(string? mode, IFormFile? file, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var update = mode == "update";
        var problem = file switch
        {
            null or { Length: 0 } => "เลือกไฟล์ก่อน",
            { Length: > OmsExcel.MaxBytes } => "ไฟล์ใหญ่เกิน 10 MB",
            _ when !(file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                => "รับเฉพาะไฟล์ .xlsx หรือ .csv",
            _ => null,
        };
        if (problem is not null) return PartialView("_UploadError", problem);

        var tenantId = _tenant.RequireTenantId();
        var repo = _repos.BulkJobs(tenantId);
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            await file!.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
        }

        var fileName = Path.GetFileName(file.FileName);
        if (fileName.Length > 200) fileName = fileName[^200..];
        var job = new BulkJob
        {
            Id = Guid.NewGuid(), OwnerId = owner.Id,
            JobType = update ? "OrderUpdate" : "OrderImport", Mode = update ? "Update" : "Import",
            FileName = fileName, Status = "Uploaded", OnError = "SkipBadRows",
        };
        var source = _files.SourcePath(tenantId, job.Id, fileName);
        await _files.SaveAsync(source, bytes, ct);
        job.FileUrl = Path.GetFileName(source);
        await repo.CreateAsync(job, _user.UserId, ct);
        await repo.SetStatusAsync(job.Id, "Uploaded", "Validating", _user.UserId, ct);

        var cols = update ? OrderImportColumns.Update : OrderImportColumns.Import;
        OmsExcel.Sheet sheet;
        using (var read = new MemoryStream(bytes)) sheet = OmsExcel.Read(read, fileName, cols);

        string? fileError = sheet.Error
            ?? (sheet.MissingColumns.Count > 0 ? "ไม่พบคอลัมน์ที่ต้องมี: " + string.Join(", ", sheet.MissingColumns) + " (ดาวน์โหลดเทมเพลตเพื่อดูหัวคอลัมน์)" : null)
            ?? (sheet.Rows.Count == 0 ? "ไม่มีข้อมูลใต้หัวคอลัมน์" : null);
        if (fileError is not null)
        {
            await repo.SetStatusAsync(job.Id, "Validating", "Failed", _user.UserId, ct);
            return PartialView("_Job", await LoadAsync(job.Id, owner.Id, ct, fileError));
        }

        var check = update
            ? await _import.CheckUpdateAsync(tenantId, owner.Id, OmsExcel.ToUpdateRows(sheet), ct)
            : await _import.CheckImportAsync(tenantId, owner.Id, OmsExcel.ToImportRows(sheet), ct);

        string? errorFile = null;
        if (check.Findings.Count > 0)
        {
            var path = _files.ErrorPath(tenantId, job.Id);
            await _files.SaveAsync(path, OmsExcel.ErrorFile(sheet, check.Findings, cols), ct);
            errorFile = Path.GetFileName(path);
        }
        await repo.SaveValidationAsync(job.Id, check.TotalRows, check.OkRows, check.WarningRows, check.ErrorRows, check.Findings, errorFile, ct);
        return PartialView("_Job", await LoadAsync(job.Id, owner.Id, ct));
    }

    [HttpGet("Job/{id:guid}")]
    public async Task<IActionResult> Job(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        var vm = owner is null ? null : await LoadAsync(id, owner.Id, ct);
        if (vm is null) return NotFound();
        // Tell the order list to refresh once the job has written orders.
        if (vm.Job.Status is "Completed" && Request.Headers.ContainsKey("HX-Request")) Response.Headers["HX-Trigger"] = "omsChanged";
        return PartialView("_Job", vm);
    }

    [HttpPost("Apply/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.BULK_JOBS", PermissionAction.Add)]
    public async Task<IActionResult> Apply(Guid id, string? onError, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        var vm = owner is null ? null : await LoadAsync(id, owner.Id, ct);
        if (vm is null) return NotFound();
        var tenantId = _tenant.RequireTenantId();
        var mode = onError == "AllOrNothing" ? "AllOrNothing" : "SkipBadRows";
        if (vm.Job.Status == "Validated" && await _repos.BulkJobs(tenantId).StartApplyAsync(id, mode, _user.UserId, ct))
        {
            var userId = _user.UserId;
            _jobs.Enqueue<OmsBulkJobRunner>(r => r.ApplyAsync(tenantId, id, userId, CancellationToken.None));
        }
        return PartialView("_Job", await LoadAsync(id, owner!.Id, ct));
    }

    [HttpGet("Errors/{id:guid}")]
    public async Task<IActionResult> Errors(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        var vm = owner is null ? null : await LoadAsync(id, owner.Id, ct);
        if (vm?.Job.ErrorFileUrl is null) return NotFound();
        var path = _files.ErrorPath(_tenant.RequireTenantId(), id);
        if (!System.IO.File.Exists(path)) return NotFound();
        var name = Path.GetFileNameWithoutExtension(vm.Job.FileName) + "-problems.xlsx";
        return PhysicalFile(path, XlsxType, name);
    }

    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private async Task<OmsExcelJobViewModel?> LoadAsync(Guid id, Guid ownerId, CancellationToken ct, string? error = null)
    {
        var repo = _repos.BulkJobs(_tenant.RequireTenantId());
        var job = await repo.GetAsync(id, ct);
        if (job is null || job.OwnerId != ownerId) return null;
        return new OmsExcelJobViewModel { Job = job, Rows = await repo.GetRowsAsync(id, 200, ct), Error = error };
    }
}
