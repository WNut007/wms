using Microsoft.AspNetCore.Mvc;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Serial scanning on a draft receipt. Every call saves on the server at once (one scan, a chunk of scans, or a pasted
// list) and is idempotent, so the screen can re-send after a network drop or re-login without double counting.
public sealed partial class InboundReceiptsController
{
    public sealed record SerialBody(List<string>? Serials, string? DeviceId);

    // Serials of a draft (all lines or one line) — the panel list and the counts when the receipt is reopened.
    [HttpGet("Serials/{id:guid}")]
    public async Task<IActionResult> Serials(Guid id, Guid? line, CancellationToken ct)
    {
        var repo = _serialRepo.For(TenantId);
        var lines = await repo.GetReceiptLinesAsync(id, ct);
        if (lines.Count == 0) return Json(new { rows = Array.Empty<object>(), counts = new Dictionary<string, int>() });
        var rows = lines[0].Status == "Draft" ? await repo.ListReceiveDraftsAsync(id, line, ct) : await repo.ListPostedReceiveAsync(id, ct);
        if (line is { } lk) rows = rows.Where(r => r.LineKey == lk).ToList();
        return Json(new
        {
            status = lines[0].Status,
            rows = rows.Select(r => new { line = r.LineKey, sn = r.SerialNo, w = r.Warning, at = r.ScannedAt, by = r.ScannedByName }),
            counts = rows.GroupBy(r => r.LineKey).ToDictionary(g => g.Key.ToString(), g => g.Count()),
        });
    }

    [HttpPost("Serials/{id:guid}/{lineKey:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> SerialScan(Guid id, Guid lineKey, [FromBody] SerialBody body, CancellationToken ct) =>
        Run(async () => await _serials.ReceiveScanAsync(TenantId, id, lineKey, body.Serials ?? new(), body.DeviceId, UserId, ct));

    [HttpPost("Serials/{id:guid}/{lineKey:guid}/Remove")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> SerialRemove(Guid id, Guid lineKey, [FromBody] SerialBody body, CancellationToken ct) =>
        Run(async () =>
        {
            var n = await _serials.ReceiveRemoveAsync(TenantId, id, lineKey, body.Serials, ct);
            var count = (await _serialRepo.For(TenantId).CountReceiveDraftsAsync(id, ct)).GetValueOrDefault(lineKey);
            return new { removed = n, count };
        });

    // Before post: a Required line needs exactly one serial per unit (per case when PerLevel = Case); an Optional line
    // may have none, but never more than the quantity. Serials need a saved draft (they live on the server).
    private async Task CheckSerialsAsync(ReceiptEdit d, CancellationToken ct)
    {
        if (d.OwnerId is not { } owner) return;
        var pol = await _serials.PoliciesAsync(TenantId, owner, d.Lines.Select(l => l.ProductId), ct);
        var counts = d.Id is { } id ? await _serialRepo.For(TenantId).CountReceiveDraftsAsync(id, ct) : new Dictionary<Guid, int>();
        foreach (var l in d.Lines)
        {
            var p = pol[l.ProductId];
            var who = $"รายการ {l.LineNumber}" + (string.IsNullOrEmpty(l.ProductCode) ? "" : $" ({l.ProductCode})");
            var have = l.LineKey is { } k ? counts.GetValueOrDefault(k) : 0;
            if (!p.InboundOn)
            {
                if (have > 0) throw new InvalidOperationException($"{who}: สินค้านี้ไม่ได้ตั้งให้เก็บ Serial แต่มี Serial {have} ตัว ลบออกก่อน");
                continue;
            }
            var need = p.PerLevel == "Case" && l.EntryQuantity is { } eq && l.EntryUomId is not null && l.EntryUomId != l.UomId
                ? eq : l.ReceivedQuantity;
            if (need != Math.Floor(need)) throw new InvalidOperationException($"{who}: สินค้ามี Serial จำนวนต้องเป็นจำนวนเต็ม");
            if (have > need) throw new InvalidOperationException($"{who}: Serial {have} ตัว เกินจำนวนรับ {need:0.##}");
            if (p.Inbound == "Required" && have < need)
                throw new InvalidOperationException($"{who}: ยิง Serial แล้ว {have} จาก {need:0.##}");
        }
    }
}
