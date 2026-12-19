using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Counts;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Counts;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /Inventory/Counts (real, replaces the stock-group mockup): plan -> start (snapshot) -> count on desk or scan app /M/Count
// -> submit (over-tolerance lines go back for a second count by another person) -> approve posts the variance.
// Data: counts.CycleCounts + Lines (migration 104), CountPlanRepository, CountPlanService.
[Authorize]
[Route("Inventory/Counts")]
[AutoValidateAntiforgeryToken]
public sealed class InventoryCountsController : Controller
{
    private const string P = "COUNTS.CYCLE_COUNTS";
    private readonly ICountPlanRepositoryFactory _repo;
    private readonly ICountPlanService _svc;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryCountsController(ICountPlanRepositoryFactory repo, ICountPlanService svc, ITenantContext tenant, ICurrentUser user)
    { _repo = repo; _svc = svc; _tenant = tenant; _user = user; }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private Guid Uid => _user.UserId ?? throw new ArgumentException("ไม่พบผู้ใช้");
    private ICountPlanRepository Repo => _repo.For(TenantId);

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = ex.Message }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547) { return BadRequest(new { error = "ปรับยอดไม่ได้: สต็อกบางรายการจะติดลบ · สั่งนับซ้ำ" }); }
    }

    [HttpGet(""), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Zones = _user.WarehouseId is { } w ? await Repo.ZonesAsync(w, ct) : Array.Empty<string>();
        return View("~/Views/Inventory/Counts.cshtml");
    }

    [HttpGet("Data"), RequirePermission(P, PermissionAction.View)]
    public Task<IActionResult> Data(string tab = "all", string? q = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => await Repo.ListAsync(Wh, tab, q, page, size, ct));

    [HttpGet("Get/{id:guid}"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var r = Repo;
        var h = await r.GetHeadAsync(Wh, id, ct);
        if (h is null) return NotFound(new { error = "ไม่พบรอบนับ" });
        var lines = await r.GetLinesAsync(id, ct);
        var me = _user.UserId;
        var counted = lines.Where(l => l.Final is not null).ToList();
        return Json(new
        {
            id, head = h, me,
            sum = new
            {
                total = lines.Count,
                counted = h.Round >= 2 ? lines.Count(l => !l.NeedsRecount || l.C2 is not null) : lines.Count(l => l.Status != "Pending"),
                recount = lines.Count(l => l.NeedsRecount && l.C2 is null),
                variance = counted.Count(l => l.Diff != 0),
                net = counted.Sum(l => l.Diff ?? 0),
                value = counted.Sum(l => (l.Diff ?? 0) * l.Cost),
                iCounted = lines.Any(l => l.By1Id == me || l.By2Id == me),
            },
            lines = lines.Select(l => new
            {
                l.Id, l.Loc, l.Sku, l.Name, l.Uom, l.Lot, l.Lpn, l.Sys, l.C1, l.C2, l.Status, l.NeedsRecount, l.By1, l.By2, l.By1Id, l.Cost, l.Final, l.Diff,
            }),
        });
    }

    // Count sheet on the shared print template. Round 2+: ?only=recount prints just the lines sent back.
    [HttpGet("Print/{id:guid}"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Print(Guid id, string? paper, string? density, string? only, bool? auto,
        [FromServices] WMS.Web.Services.Printing.PrintDocService print, CancellationToken ct)
    {
        var r = Repo;
        var h = await r.GetHeadAsync(Wh, id, ct);
        if (h is null) return NotFound();
        var lines = await r.GetLinesAsync(id, ct);
        var onlyRecount = only == "recount" && h.Round >= 2;
        if (onlyRecount) lines = lines.Where(l => l.NeedsRecount).ToList();
        var form = await print.FormAsync(WMS.Web.Services.Printing.PrintForms.Count, null, WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(Wh, $"{Request.Scheme}://{Request.Host}/Inventory/Counts?id={id}", null, false, auto == true, ct);
        return View("~/Views/Print/Count.cshtml", new WMS.Web.Services.Printing.CountPrintModel(form, head, h, lines, onlyRecount));
    }

    public sealed record SaveBody(Guid? Id, CountHead Head);

    [HttpPost("Save"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Save([FromBody] SaveBody b, CancellationToken ct) =>
        Run(async () => new { id = await _svc.SaveAsync(TenantId, Wh, b.Id, b.Head ?? new CountHead(), Uid, ct) });

    [HttpPost("Start/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Start(Guid id, CancellationToken ct) => Run(async () => new { id, lines = await _svc.StartAsync(TenantId, Wh, id, Uid, ct) });

    public sealed record CountBody(List<CountRow> Lines);
    public sealed record CountRow(Guid Id, decimal Qty);

    [HttpPost("Count/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Count(Guid id, [FromBody] CountBody b, CancellationToken ct) =>
        Run(async () => new { id, saved = await _svc.SaveCountsAsync(TenantId, Wh, id, (b.Lines ?? new()).Select(x => (x.Id, x.Qty)).ToList(), Uid, ct) });

    [HttpPost("Submit/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Submit(Guid id, CancellationToken ct) => Run(async () => new { id, recount = await _svc.SubmitAsync(TenantId, Wh, id, Uid, ct) });

    [HttpPost("Recount/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Recount(Guid id, CancellationToken ct) => Run(async () => new { id, recount = await _svc.RecountAsync(TenantId, Wh, id, Uid, ct) });

    [HttpPost("Approve/{id:guid}"), RequirePermission(P, PermissionAction.Approve)]
    public Task<IActionResult> Approve(Guid id, CancellationToken ct) => Run(async () => { await _svc.ApproveAsync(TenantId, Wh, id, Uid, ct); return new { id }; });

    public sealed record ReasonBody(string? Reason);

    [HttpPost("Cancel/{id:guid}"), RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] ReasonBody b, CancellationToken ct) =>
        Run(async () => { await _svc.CancelAsync(TenantId, Wh, id, b.Reason ?? "", Uid, ct); return new { id }; });
}
