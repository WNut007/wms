using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Outbound;
using WMS.BLL.Strategies.Outbound;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Scan app: pick jobs (the waves built on /Outbound/Picks). The handheld walks pick points in route order
// (location + SKU + lot, orders / totes split under it) and keeps what was picked per line on the device; as soon as
// every line of one order's pick task is done it submits that task with IPickTaskService.SubmitAsync, the same call
// the desktop "confirm" uses (stock out, short picks + reason, auto re-allocation per Picking Strategy).
//   GET /M/Pick  page        GET /M/Api/Pick  open jobs        GET /M/Api/Pick/{id}  points
//   POST /M/Api/Pick/Submit { wave, task, lines[{ line, qty, status, reason }] }
public sealed partial class MobileController
{
    [HttpGet("Pick")] public IActionResult Pick() => View("~/Views/M/Pick.cshtml");

    [HttpGet("Api/Pick")]
    public Task<IActionResult> PickJobs(string? q, CancellationToken ct) => Run(async () =>
    {
        var me = _user.UserId;
        var page = await _waves.For(TenantId).ListAsync(new WaveListFilter(Wh, "open", string.IsNullOrWhiteSpace(q) ? null : q.Trim(), null, null, null, null, 1, 100), ct);
        return new
        {
            rows = page.Items.OrderBy(w => w.AssignedTo == me ? 0 : w.AssignedTo is null ? 1 : 2).ThenBy(w => w.ShipBy ?? DateTime.MaxValue).ThenBy(w => w.CreatedAt)
                .Select(w => new { id = w.Id, no = w.WaveNumber, type = w.Method, picker = w.AssignedName, mine = w.AssignedTo == me, orders = w.Orders,
                    qty = w.Qty, picked = w.Picked, locs = w.Locs, zones = w.Zones ?? "", shipBy = w.ShipBy, status = w.State }),
        };
    });

    [HttpGet("Api/Pick/{id:guid}")]
    public Task<IActionResult> PickJob(Guid id, CancellationToken ct) => Run(async () =>
    {
        var repo = _waves.For(TenantId);
        var w = await repo.GetAsync(id, Wh, ct) ?? throw new ArgumentException("ไม่พบงานหยิบนี้ในคลังนี้");
        var tasks = (await repo.GetTasksAsync(id, ct)).ToDictionary(t => t.Id);
        var lines = WaveBuilder.Route(await repo.GetLinesAsync(id, ct), w.Route).ToList();
        var sn = (await _serials.WaveNeedsAsync(TenantId, id, ct)).ToDictionary(n => n.LineId);
        var points = lines.GroupBy(l => (l.LocationId, l.ProductId, l.LotId)).Select((g, i) =>
        {
            var f = g.First();
            return new
            {
                seq = i + 1, loc = f.LocationCode, zone = f.ZoneCode, productId = f.ProductId, code = f.ProductCode, name = f.ProductName, unit = f.UomCode,
                lot = f.LotNumber, exp = f.ExpiryDate?.ToString("dd/MM/yyyy"),
                rows = g.Select(l => new
                {
                    line = l.LineId, task = l.PickTaskId, tote = l.Tote, so = l.SoNumber, qty = l.ExpectedQuantity, picked = l.PickedQuantity, status = l.LineStatus,
                    open = tasks.TryGetValue(l.PickTaskId, out var t) && t.Status is "Pending" or "InProgress",
                    sn = sn.TryGetValue(l.LineId, out var x) ? new { have = x.Have, need = x.Expected } : null,
                }),
            };
        }).ToList();
        return new
        {
            id = w.Id, no = w.WaveNumber, type = w.Method, picker = w.AssignedName, status = w.State, shortMode = w.ShortMode,
            orders = tasks.Values.Select(t => new { task = t.Id, tote = t.Tote, so = t.SoNumber, status = t.Status, channel = t.ChannelName ?? t.ChannelCode, carrier = t.Carrier }),
            points,
        };
    });

    public sealed record PickLineBody(Guid Line, decimal Qty, string? Status, string? Reason);
    public sealed record PickSubmitBody(Guid Wave, Guid Task, List<PickLineBody> Lines);

    [HttpPost("Api/Pick/Submit")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OUTBOUND.ORDERS", WMS.Common.Auth.PermissionAction.Edit)]
    public Task<IActionResult> PickSubmit([FromBody] PickSubmitBody b, CancellationToken ct) => Run(async () =>
    {
        var repo = _waves.For(TenantId);
        _ = await repo.GetAsync(b.Wave, Wh, ct) ?? throw new ArgumentException("ไม่พบงานหยิบนี้ในคลังนี้");
        var t = (await repo.GetTasksAsync(b.Wave, ct)).FirstOrDefault(x => x.Id == b.Task) ?? throw new ArgumentException("ออเดอร์นี้ไม่อยู่ในงานหยิบนี้");
        if (t.Status is not ("Pending" or "InProgress")) return new { task = t.Id, so = t.SoNumber, status = t.Status, already = true };
        // serial SKUs: every picked unit needs its serial first (same rule as the desktop confirm)
        var need = (await _serials.WaveNeedsAsync(TenantId, b.Wave, ct)).Where(n => n.PickTaskId == b.Task).ToDictionary(n => n.LineId);
        foreach (var l in b.Lines)
            if (need.TryGetValue(l.Line, out var n) && n.Have < l.Qty)
                throw new ArgumentException($"{t.SoNumber}: {n.ProductCode} ยิง Serial แล้ว {n.Have}/{l.Qty:0.##} · ยิงที่ \"ยิง Serial\" ก่อน");
        var res = await _picks.SubmitAsync(TenantId, new SubmitPickTaskRequest(b.Task, b.Lines.Select(l =>
            new PickedLineEntry(l.Line, l.Status == "Skipped" ? null : l.Qty, l.Status == "Skipped" ? "Skipped" : "Picked",
                string.IsNullOrWhiteSpace(l.Reason) ? null : l.Reason.Trim(), "แอปสแกน")).ToList()), UserId, ct);
        return new { task = t.Id, so = t.SoNumber, status = res.TaskStatus, shortLines = res.ShortPickedLineCount };
    });
}
