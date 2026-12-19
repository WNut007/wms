using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Counts;
using WMS.DAL.Repositories.Counts;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Scan app: cycle count on the sessions created on the desktop (counts.CycleCounts, status Counting).
// Blind count: the expected quantity never leaves the server. The handheld walks locations in code order, the counter
// scans the location label, then each item, and keys the quantity; every line is saved at once with
// ICountPlanService.SaveCountsAsync, so a dropped device loses nothing. "Send for review" = ICountPlanService.SubmitAsync
// (lines over tolerance come back for a recount by someone else; the desktop approves and posts the variance).
//   GET /M/Count  page     GET /M/Api/Count  sessions     GET /M/Api/Count/{id}  locations + lines (no expected qty)
//   POST /M/Api/Count/Save { id, lines[{ line, qty, status }] }     POST /M/Api/Count/Submit { id }
public sealed partial class MobileController
{
    public sealed record CountSaveBody(Guid Id, List<CountSaveLine>? Lines);
    public sealed record CountSaveLine(Guid Line, decimal? Qty, string? Status);
    public sealed record CountIdBody(Guid Id);

    [HttpGet("Count")] public IActionResult Count() => View("~/Views/M/Count.cshtml");

    [HttpGet("Api/Count")]
    public Task<IActionResult> CountList(CancellationToken ct) => Run(async () =>
    {
        var page = await _plans.For(TenantId).ListAsync(Wh, "run", null, 1, 100, ct);
        return new
        {
            rows = page.Items.Select(r => new
            {
                id = r.Id, no = r.No, scope = r.Scope is null ? "ทั้งคลัง" : r.Type switch { "sku" => "SKU " + r.Scope, "abc" => "กลุ่ม " + r.Scope, "random" => "สุ่ม " + r.Scope + " ตำแหน่ง", _ => "ตำแหน่ง " + r.Scope }, round = r.Round, recount = r.Recount,
                lines = r.Round >= 2 ? r.Recount : r.Total, counted = r.Round >= 2 ? 0 : r.Counted, by = r.By, at = r.Started,
            }),
        };
    });

    [HttpGet("Api/Count/{id:guid}")]
    public Task<IActionResult> CountGet(Guid id, CancellationToken ct) => Run(async () => await CountState(id, ct));

    [HttpPost("Api/Count/Save")]
    [ValidateAntiForgeryToken]
    [RequirePermission("COUNTS.CYCLE_COUNTS", WMS.Common.Auth.PermissionAction.Edit)]
    public Task<IActionResult> CountSave([FromBody] CountSaveBody b, CancellationToken ct) => Run(async () =>
    {
        var lines = (b.Lines ?? new()).Where(l => l.Status is not ("Pending" or "Skipped") && l.Qty is not null).Select(l => (l.Line, l.Qty!.Value)).ToList();
        await _countSvc.SaveCountsAsync(TenantId, Wh, b.Id, lines, UserId, ct);
        return await CountState(b.Id, ct);
    });

    // Over-tolerance lines come straight back for a second count (by someone else); the reply says how many.
    [HttpPost("Api/Count/Submit")]
    [ValidateAntiForgeryToken]
    [RequirePermission("COUNTS.CYCLE_COUNTS", WMS.Common.Auth.PermissionAction.Edit)]
    public Task<IActionResult> CountSubmit([FromBody] CountIdBody b, CancellationToken ct) => Run(async () =>
        (object)new { ok = true, recount = await _countSvc.SubmitAsync(TenantId, Wh, b.Id, UserId, ct) });

    // Round 1 = every line; round 2+ = only the lines sent back for a recount. Blind rounds never send the system qty.
    private async Task<object> CountState(Guid id, CancellationToken ct)
    {
        var r = _plans.For(TenantId);
        var h = await r.GetHeadAsync(Wh, id, ct) ?? throw new ArgumentException("ไม่พบรอบนับนี้ในคลังที่เลือก");
        var me = UserId;
        var rows = (await r.GetLinesAsync(id, ct)).Where(l => h.Round < 2 || l.NeedsRecount).ToList();
        return new
        {
            id = h.Id, no = h.No, status = h.Status, round = h.Round, blind = h.Blind,
            locs = rows.GroupBy(l => l.Loc).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new
            {
                id = g.Key, code = g.Key,
                lines = g.OrderBy(l => l.Sku).ThenBy(l => l.Lot).Select(l => new
                {
                    line = l.Id, productId = l.ProductId, code = l.Sku, name = l.Name, unit = l.Uom, owner = l.Owner, lot = l.Lot, lpn = l.Lpn,
                    qty = h.Round >= 2 ? l.C2 : l.C1,
                    status = h.Round >= 2 ? (l.C2 is null ? "Pending" : "Counted") : l.Status,
                    sys = h.Blind ? (decimal?)null : l.Sys,
                    mine = h.Round >= 2 && l.By1Id == me,   // the first counter may not recount this line
                }),
            }),
        };
    }
}
