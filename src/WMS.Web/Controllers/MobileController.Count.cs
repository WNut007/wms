using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Counts;
using WMS.DAL.Repositories.Counts;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Scan app: cycle count on the sessions created on the desktop (counts.CycleCounts, status Counting).
// Blind count: the expected quantity never leaves the server. The handheld walks locations in code order, the counter
// scans the location label, then each item, and keys the quantity; every line is saved at once with
// ICycleCountService.SaveCountedQuantitiesAsync, so a dropped device loses nothing. "Send for review" = SubmitForReviewAsync
// (the desktop approves and posts the variance; counter != approver is enforced there).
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
        var wh = Wh;
        var page = await _counts.For(TenantId).GetPagedAsync(new CycleCountFilter(1, 100, null, "Counting", null, "startedAt", false), ct);
        return new
        {
            rows = page.Items.Where(r => r.WarehouseId == wh).Select(r => new
            {
                id = r.Id, no = r.CountNumber, scope = r.LocationFilterCode, lines = r.LineCount, counted = r.CountedLineCount, by = r.StartedByName, at = r.StartedAt,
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
        await CountHeader(b.Id, ct);
        var lines = (b.Lines ?? new()).Select(l => new CountLineUpdate(l.Line, l.Status == "Pending" ? null : l.Qty,
            l.Status is "Pending" or "Skipped" ? l.Status : "Counted", "แอปสแกน")).ToList();
        if (lines.Count == 0) throw new ArgumentException("ไม่มีรายการที่จะบันทึก");
        await _countSvc.SaveCountedQuantitiesAsync(TenantId, b.Id, lines, UserId, ct);
        return await CountState(b.Id, ct);
    });

    [HttpPost("Api/Count/Submit")]
    [ValidateAntiForgeryToken]
    [RequirePermission("COUNTS.CYCLE_COUNTS", WMS.Common.Auth.PermissionAction.Edit)]
    public Task<IActionResult> CountSubmit([FromBody] CountIdBody b, CancellationToken ct) => Run(async () =>
    {
        await CountHeader(b.Id, ct);
        var done = await _countSvc.SubmitForReviewAsync(TenantId, b.Id, UserId, ct);
        return new { ok = true, already = !done };
    });

    private async Task<WMS.Domain.Entities.Counts.CycleCount> CountHeader(Guid id, CancellationToken ct)
    {
        var d = await _counts.For(TenantId).GetByIdAsync(id, ct) ?? throw new ArgumentException("ไม่พบรอบนับนี้");
        if (d.Header.WarehouseId != Wh) throw new ArgumentException("รอบนับนี้อยู่คลังอื่น");
        return d.Header;
    }

    private async Task<object> CountState(Guid id, CancellationToken ct)
    {
        var h = await CountHeader(id, ct);
        var rows = await _counts.For(TenantId).GetLineRowsByIdAsync(id, ct);
        return new
        {
            id = h.Id, no = h.CountNumber, status = h.Status,
            locs = rows.GroupBy(r => (r.LocationId, r.LocationCode)).OrderBy(g => g.Key.LocationCode, StringComparer.Ordinal).Select(g => new
            {
                id = g.Key.LocationId, code = g.Key.LocationCode,
                lines = g.OrderBy(r => r.ProductCode).ThenBy(r => r.LotNumber).Select(r => new
                {
                    line = r.Id, productId = r.ProductId, code = r.ProductCode, name = r.ProductName, unit = r.UomCode, owner = r.OwnerCode,
                    lot = r.LotNumber, lpn = r.PalletNumber, qty = r.CountedQuantity, status = r.LineStatus,   // no ExpectedQuantity: blind count
                }),
            }),
        };
    }
}
