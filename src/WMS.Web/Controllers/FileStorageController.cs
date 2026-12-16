using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Files;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Documents;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Settings > File storage: per-owner retention (Hot -> Cold -> delete) for every file class the
// tenant is licensed for, store status, and legal holds. Policies are saved through
// IFileLifecycleService so live files get their dates recomputed (7-day grace when shortened).
[Authorize]
[Route("Settings/Files")]
public sealed class FileStorageController : Controller
{
    private readonly IFileLifecycleService _life;
    private readonly IFileLifecycleRepositoryFactory _repos;
    private readonly IBlobStoreRegistry _stores;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public FileStorageController(IFileLifecycleService life, IFileLifecycleRepositoryFactory repos, IBlobStoreRegistry stores,
        ITenantContext tenant, ICurrentUser user)
    {
        _life = life;
        _repos = repos;
        _stores = stores;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.RequireTenantId();

    [HttpGet("")]
    [RequirePermission("MASTER.FILE_STORAGE", PermissionAction.View)]
    public async Task<IActionResult> Index(Guid? owner, CancellationToken ct)
    {
        ViewData["WmsNav"] = "files";
        var repo = _repos.For(TenantId);
        var owners = await repo.GetOwnersAsync(ct);
        if (owner is { } o && owners.All(x => x.Id != o)) owner = null;
        var modules = TenantModulesHttpExtensions.TenantModules(HttpContext);
        var licensed = FileClasses.All.Where(c => FileClasses.IsLicensed(c, modules)).Select(c => c.Name).ToHashSet();
        var now = DateTime.UtcNow;

        var vm = new FileStoragePageModel
        {
            Owners = owners,
            OwnerId = owner,
            Policies = (await _life.GetPoliciesAsync(TenantId, owner, ct)).Where(p => licensed.Contains(p.FileClass)).ToList(),
            Stats = await repo.GetClassStatsAsync(owner, ct),
            Upcoming = await repo.GetUpcomingAsync(owner, now, now.AddDays(7), ct),
            Holds = await repo.GetHoldListAsync(ct),
            Stores = await DescribeStoresAsync(ct),
            ColdConfigured = _stores.Cold is not null,
        };
        return View(vm);
    }

    public sealed class PolicyInput
    {
        public string FileClass { get; set; } = "";
        public bool UseDefault { get; set; }
        public int? ColdAfterDays { get; set; }
        public int? DeleteAfterDays { get; set; }
    }

    public sealed class SaveBody
    {
        public Guid? Owner { get; set; }
        public List<PolicyInput> Rows { get; set; } = new();
    }

    // What a save would delete within the grace window, per shortened row (for the confirm modal).
    [HttpPost("Preview")]
    [RequirePermission("MASTER.FILE_STORAGE", PermissionAction.Edit)]
    public async Task<IActionResult> Preview([FromBody] SaveBody body, CancellationToken ct)
    {
        var current = await _life.GetPoliciesAsync(TenantId, body.Owner, ct);
        var result = new List<object>();
        foreach (var r in body.Rows.Where(r => FileClasses.IsKnown(r.FileClass)))
        {
            var cur = current.First(p => p.FileClass == FileClasses.Get(r.FileClass).Name);
            var next = r.UseDefault ? cur.DefaultDeleteAfterDays : r.DeleteAfterDays;
            if (next is null || (cur.DeleteAfterDays is { } d && next >= d)) continue;   // not shorter
            var (files, bytes) = await _life.PreviewShortenAsync(TenantId, r.FileClass, body.Owner, next, ct);
            result.Add(new { fileClass = cur.FileClass, label = cur.LabelTh, from = cur.DeleteAfterDays, to = next, files, bytes });
        }
        return Json(new { rows = result, graceDays = 7, startsAt = DateTime.UtcNow.AddDays(7) });
    }

    [HttpPost("Save")]
    [RequirePermission("MASTER.FILE_STORAGE", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] SaveBody body, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var r in body.Rows)
        {
            if (!FileClasses.IsKnown(r.FileClass)) { errors.Add($"ไม่รู้จักประเภทไฟล์ {r.FileClass}"); continue; }
            if (r.UseDefault && body.Owner is not null) continue;
            if (RetentionCalculator.Validate(FileClasses.Get(r.FileClass), r.ColdAfterDays, r.DeleteAfterDays) is { } e)
                errors.Add($"{FileClasses.Get(r.FileClass).LabelTh}: {e}");
        }
        if (errors.Count > 0) return BadRequest(new { errors });

        foreach (var r in body.Rows)
        {
            if (body.Owner is { } o && r.UseDefault) await _life.ResetOwnerPolicyAsync(TenantId, r.FileClass, o, _user.UserId, ct);
            else await _life.SetPolicyAsync(TenantId, r.FileClass, body.Owner, r.ColdAfterDays, r.DeleteAfterDays, _user.UserId, ct);
        }
        return Json(new { ok = true, message = $"บันทึกแล้ว {body.Rows.Count} ประเภทไฟล์" });
    }

    public sealed class HoldBody
    {
        public string Scope { get; set; } = "Order";   // Order (SO / pack number) | Owner
        public string? Number { get; set; }
        public Guid? OwnerId { get; set; }
        public string Reason { get; set; } = "";
    }

    [HttpPost("Hold")]
    [RequirePermission("MASTER.FILE_STORAGE", PermissionAction.Approve)]
    public async Task<IActionResult> Hold([FromBody] HoldBody body, CancellationToken ct)
    {
        var reason = (body.Reason ?? "").Trim();
        if (reason.Length is < 3 or > 500) return BadRequest(new { errors = new[] { "ใส่เหตุผล 3–500 ตัวอักษร" } });
        if (body.Scope == "Owner")
        {
            if (body.OwnerId is not { } o) return BadRequest(new { errors = new[] { "เลือกเจ้าของสินค้า" } });
            await _life.HoldOwnerAsync(TenantId, o, reason, _user.UserId, ct);
            return Json(new { ok = true, message = "ล็อกไฟล์ทั้งหมดของเจ้านี้แล้ว" });
        }
        var no = (body.Number ?? "").Trim();
        if (no.Length == 0) return BadRequest(new { errors = new[] { "ใส่เลขออเดอร์ (SO) หรือเลขงานแพ็ก" } });
        var tasks = await _repos.For(TenantId).FindPackTasksAsync(no, ct);
        if (tasks.Count == 0) return BadRequest(new { errors = new[] { $"ไม่พบออเดอร์หรืองานแพ็ก {no}" } });
        var repo = _repos.For(TenantId);
        var added = 0;
        foreach (var t in tasks)
        {
            // Already held (same pack task) -> skip, so the list has no duplicate rows.
            if ((await repo.GetActiveHoldsAsync("PackTask", t.PackTaskId.ToString(), ct)).Count > 0) continue;
            added++;
            await _life.HoldEntityAsync(TenantId, "PackTask", t.PackTaskId.ToString(), reason, _user.UserId, ct);
        }
        if (added == 0) return BadRequest(new { errors = new[] { $"{tasks[0].SoNumber} ล็อกไว้แล้ว" } });
        return Json(new { ok = true, message = $"ล็อกไฟล์ของ {tasks[0].SoNumber} แล้ว ({added} งานแพ็ก)" });
    }

    [HttpPost("Release/{id:guid}")]
    [RequirePermission("MASTER.FILE_STORAGE", PermissionAction.Approve)]
    public async Task<IActionResult> Release(Guid id, CancellationToken ct)
    {
        await _life.ReleaseHoldAsync(TenantId, id, _user.UserId, ct);
        return Json(new { ok = true, message = "ปลดล็อกแล้ว ไฟล์จะกลับไปลบตามนโยบาย" });
    }

    private async Task<IReadOnlyList<StoreStatus>> DescribeStoresAsync(CancellationToken ct)
    {
        var list = new List<StoreStatus>();
        foreach (var (role, s) in new[] { ("Hot", (IBlobStore?)_stores.Hot), ("Cold", _stores.Cold) })
        {
            if (s is null) { list.Add(new StoreStatus(role, null, null, null, "warn", null)); continue; }
            string state;
            long? free = null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                await s.ExistsAsync("_health/probe", cts.Token);
                state = "ok";
                if (s.Kind == "Local" && Path.GetPathRoot(s.Location) is { Length: > 0 } root)
                    try { free = new DriveInfo(root).AvailableFreeSpace; } catch { /* UNC / no access */ }
            }
            catch { state = "error"; }
            list.Add(new StoreStatus(role, s.Name, s.Kind, s.Location, state, free));
        }
        return list;
    }
}

public sealed record StoreStatus(string Role, string? Name, string? Kind, string? Location, string State, long? FreeBytes);

public sealed class FileStoragePageModel
{
    public IReadOnlyList<FileOwnerRow> Owners { get; init; } = Array.Empty<FileOwnerRow>();
    public Guid? OwnerId { get; init; }
    public IReadOnlyList<PolicyView> Policies { get; init; } = Array.Empty<PolicyView>();
    public IReadOnlyList<FileClassStatRow> Stats { get; init; } = Array.Empty<FileClassStatRow>();
    public FileUpcomingRow Upcoming { get; init; } = new(0, 0, 0, 0);
    public IReadOnlyList<LegalHoldListRow> Holds { get; init; } = Array.Empty<LegalHoldListRow>();
    public IReadOnlyList<StoreStatus> Stores { get; init; } = Array.Empty<StoreStatus>();
    public bool ColdConfigured { get; init; }
}
