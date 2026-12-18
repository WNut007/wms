using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Serial scanning per pick line (one order's line under a pick point). Each call saves on the server at once and is
// idempotent; the serial is reserved for the order the moment it is scanned (Status Picked). Confirm is refused by
// PickTaskService until every serial SKU line has exactly one serial per unit picked.
public sealed partial class OutboundPicksController
{
    public sealed record SerialBody(List<string>? Serials, string? DeviceId);

    [HttpGet("Serials/{lineId:guid}")]
    public async Task<IActionResult> Serials(Guid lineId, CancellationToken ct)
    {
        var repo = _serialRepo.For(TenantId);
        var line = await repo.GetPickLineAsync(lineId, ct);
        if (line is null) return NotFound(new { error = "ไม่พบรายการหยิบ" });
        var rows = (await repo.ListPickAsync(line.PickTaskId, ct)).Where(r => r.PickTaskLineId == lineId);
        return Json(new { status = line.TaskStatus, rows = rows.Select(r => new { line = r.PickTaskLineId, sn = r.SerialNo, w = r.Warning, at = r.ScannedAt }) });
    }

    [HttpPost("Serials/{lineId:guid}")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> SerialScan(Guid lineId, [FromBody] SerialBody body, CancellationToken ct)
    {
        try { return Json(await _serials.PickScanAsync(TenantId, lineId, body.Serials ?? new(), body.DeviceId, UserId, ct)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPost("Serials/{lineId:guid}/Remove")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> SerialRemove(Guid lineId, [FromBody] SerialBody body, CancellationToken ct)
    {
        // Nut007 2026-12-18: outbound serials are removed one at a time (with a confirm on screen), never in bulk.
        if (body.Serials is not { Count: 1 } || string.IsNullOrWhiteSpace(body.Serials[0]))
            return BadRequest(new { error = "ลบ Serial ได้ทีละตัว" });
        try
        {
            var n = await _serials.PickRemoveAsync(TenantId, lineId, body.Serials, UserId, ct);
            if (n == 0) return BadRequest(new { error = $"ลบ {body.Serials[0]} ไม่ได้ · ไม่อยู่ในรายการหยิบนี้ หรือแพ็ก / ส่งของไปแล้ว" });
            var line = await _serialRepo.For(TenantId).GetPickLineAsync(lineId, ct);
            return Json(new { removed = n, count = line?.SerialCount ?? 0 });
        }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }
}
