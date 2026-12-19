using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Serials inside a work order (kitting v2 step 1). kind: Use | Scrap | Make | Take | Back; line empty = the kit made
// by an assemble order. Each scan is saved on the server at once (shared serial panel + outbox, wms-serial.js).
public sealed partial class KittingController
{
    public sealed record KitSerialBody(List<string>? Serials, string? DeviceId);

    // which lines need serials + what is scanned so far (batch modal)
    [HttpGet("SerialNeeds/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> SerialNeeds(Guid id, CancellationToken ct) => Run(async () =>
    {
        var wo = await Repo.GetWorkAsync(Wh, id, ct) ?? throw new InvalidOperationException("ไม่พบใบงาน");
        var rules = await _serials.RulesAsync(TenantId, wo, ct);
        var counts = await _serialRepo.For(TenantId).CountsAsync(id, ct);
        return new
        {
            lines = rules.Lines.ToDictionary(kv => kv.Key.ToString(), kv => new { check = kv.Value.Check, paste = kv.Value.AllowPaste }),
            kit = rules.Kit is null ? null : new { required = rules.KitRequired, check = rules.Kit.Check, paste = rules.Kit.AllowPaste },
            counts = counts.Select(c => new { line = c.LineId, kind = c.Kind, count = c.Count }),
        };
    });

    [HttpGet("Serials/{id:guid}/{kind}/{line:guid?}"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> Serials(Guid id, string kind, Guid? line, CancellationToken ct) => Run(async () =>
    {
        _ = await Repo.GetWorkAsync(Wh, id, ct) ?? throw new InvalidOperationException("ไม่พบใบงาน");
        var rows = await _serialRepo.For(TenantId).ListAsync(id, kind, line, ct);
        return new { rows = rows.Select(r => new { sn = r.Sn, w = r.W, at = r.At }) };
    });

    [HttpPost("Serials/{id:guid}/{kind}/{line:guid?}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> SerialScan(Guid id, string kind, Guid? line, [FromBody] KitSerialBody b, CancellationToken ct) =>
        Run(async () => await _serials.ScanAsync(TenantId, Wh, id, kind, line, b.Serials ?? new(), b.DeviceId, Me, ct));

    [HttpPost("SerialsRemove/{id:guid}/{kind}/{line:guid?}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> SerialRemove(Guid id, string kind, Guid? line, [FromBody] KitSerialBody b, CancellationToken ct) => Run(async () =>
    {
        var n = await _serials.RemoveAsync(TenantId, Wh, id, kind, line, b.Serials, ct);
        var count = (await _serialRepo.For(TenantId).ListAsync(id, kind, line, ct)).Count;
        return new { removed = n, count };
    });
}
