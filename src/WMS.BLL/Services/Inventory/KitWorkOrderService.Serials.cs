using WMS.DAL.Repositories.Inventory.Kitting;

namespace WMS.BLL.Services.Inventory;

// Serial gate of a batch (kitting v2 step 1): every line whose SKU tracks serials needs exactly one serial per unit
// used / returned and per unit scrapped; an assemble order whose kit records serials needs one per kit made
// (Optional: none or all). The scans (Draft) become Done in the same transaction as the stock moves.
public sealed partial class KitWorkOrderService
{
    // need: line id -> (units used / returned / kits taken, units scrapped) for this batch
    private async Task SerialGateAsync(Guid tenantId, KitWoWork wo, decimal qty, IReadOnlyDictionary<Guid, (decimal Main, decimal Scrap)> need, CancellationToken ct)
    {
        if (_kitSerials is null || _serialRepo is null) return;
        var rules = await _kitSerials.RulesAsync(tenantId, wo, ct);
        if (!rules.Any) return;
        var counts = await _serialRepo.For(tenantId).CountsAsync(wo.Id, ct);
        int C(Guid? line, string kind) => counts.Where(c => c.LineId == line && c.Kind == kind).Sum(c => c.Count);
        var dk = wo.WoType == "Disassemble";
        var errs = new List<string>();
        foreach (var l in wo.Lines)
        {
            if (!rules.Lines.ContainsKey(l.Id) || !need.TryGetValue(l.Id, out var n)) continue;
            var main = dk ? (l.LineNo == 0 ? "Take" : "Back") : "Use";
            if (n.Main != Math.Floor(n.Main) || n.Scrap != Math.Floor(n.Scrap)) { errs.Add($"{l.Sku} มี Serial ต้องเป็นจำนวนเต็ม"); continue; }
            var have = C(l.Id, main);
            // assemble: part serials may be scanned ahead at pick, the batch takes what it needs
            if (main == "Use" ? have < n.Main : have != n.Main) errs.Add($"{l.Sku} ยิง {have} / {N(n.Main)}");
            var hs = C(l.Id, "Scrap");
            if (hs != n.Scrap) errs.Add($"{l.Sku} ของเสีย ยิง {hs} / {N(n.Scrap)}");
        }
        if (rules.Kit is not null)
        {
            var c = C(null, "Make");
            if (rules.KitRequired ? c != qty : c != 0 && c != qty) errs.Add($"{wo.KitCode} (Serial ชุด) ยิง {c} / {N(qty)}");
        }
        if (errs.Count > 0) throw new InvalidOperationException("ยิง Serial ให้ครบก่อนบันทึก: " + string.Join(", ", errs));
    }

    private async Task ApplySerialsAsync(Guid tenantId, KitWoWork wo, Guid outputId, Guid outLoc, Guid? kitLotId,
        IReadOnlyDictionary<Guid, Guid?> backLots, Guid? userId, CancellationToken ct, IReadOnlyDictionary<Guid, int>? useLimits = null)
    {
        if (_serialRepo is null) return;
        await _serialRepo.For(tenantId).ApplyAsync(wo.Id, wo.WoNumber, outputId, outLoc, kitLotId, backLots, userId, ct, useLimits);
    }

    private async Task DropSerialDraftsAsync(Guid tenantId, Guid woId, CancellationToken ct)
    {
        if (_serialRepo is not null) await _serialRepo.For(tenantId).DropDraftsAsync(woId, ct);
    }
}
