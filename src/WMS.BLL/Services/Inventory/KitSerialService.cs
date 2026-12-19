using WMS.DAL.Repositories.Inventory.Kitting;
using WMS.DAL.Repositories.Inventory.Serials;
using WMS.DAL.Repositories.Master;

namespace WMS.BLL.Services.Inventory;

// Serials inside kitting / de-kitting work orders (kitting v2 step 1, migration 160).
// Which lines need serials (from master.InventoryPolicies, SKU > Storer > default):
//   part of an assemble order   any serial rule on the part   -> Use (one per unit built in) + Scrap (one per unit damaged)
//   kit of an assemble order    serials at receive (Optional / Required) on the kit -> Make (one per kit made)
//   kit of a de-kit order       any serial rule on the kit    -> Take (one per kit taken apart)
//   part of a de-kit order      any serial rule on the part   -> Back (one per unit returned) + Scrap
// Each scan is saved on the server at once (Draft). The batch checks the counts and applies them (KitWorkOrderService).
public interface IKitSerialService
{
    Task<SerialScanResult> ScanAsync(Guid tenantId, Guid warehouseId, Guid woId, string kind, Guid? lineId, IReadOnlyList<string> serials,
        string? deviceId, Guid? userId, CancellationToken ct = default);
    Task<int> RemoveAsync(Guid tenantId, Guid warehouseId, Guid woId, string kind, Guid? lineId, IReadOnlyList<string>? serials, CancellationToken ct = default);
    Task<KitSerialRules> RulesAsync(Guid tenantId, KitWoWork wo, CancellationToken ct = default);
}

// Serial needs of one work order: per line (parts, and line 0 = kit on a de-kit) + the kit made by an assemble order.
public sealed class KitSerialRules
{
    public Dictionary<Guid, SerialPolicy> Lines { get; } = new();   // line id -> policy, only lines that need serials
    public SerialPolicy? Kit { get; set; }                            // assemble: kit serials at make (null = none)
    public bool KitRequired { get; set; }
    public bool Any => Lines.Count > 0 || Kit is not null;

    public static bool PartOn(SerialPolicy p) => p.Any;
    public static bool MakeOn(SerialPolicy p) => p.InboundOn;
}

public sealed class KitSerialService : IKitSerialService
{
    private readonly IKitSerialRepositoryFactory _repo;
    private readonly IKitWorkOrderRepositoryFactory _kits;
    private readonly IInventoryPolicyRepositoryFactory _policies;

    public KitSerialService(IKitSerialRepositoryFactory repo, IKitWorkOrderRepositoryFactory kits, IInventoryPolicyRepositoryFactory policies)
    {
        _repo = repo; _kits = kits; _policies = policies;
    }

    public async Task<KitSerialRules> RulesAsync(Guid tenantId, KitWoWork wo, CancellationToken ct = default)
    {
        var pol = await _policies.For(tenantId).ResolveSerialAsync(wo.OwnerId, wo.Lines.Select(l => l.ProductId).Append(wo.KitProductId), ct);
        var r = new KitSerialRules();
        foreach (var l in wo.Lines)
            if (pol.TryGetValue(l.ProductId, out var p) && KitSerialRules.PartOn(p)) r.Lines[l.Id] = p;
        if (wo.WoType != "Disassemble" && pol.TryGetValue(wo.KitProductId, out var k) && KitSerialRules.MakeOn(k))
        {
            r.Kit = k; r.KitRequired = k.Inbound == "Required";
        }
        return r;
    }

    private static string KindOk(string kind, bool dk, bool kitLine, bool noLine) => (kind, dk) switch
    {
        ("Use", false) when !noLine => "",
        ("Make", false) when noLine => "",
        ("Take", true) when kitLine => "",
        ("Back", true) when !kitLine && !noLine => "",
        ("Scrap", _) when !kitLine && !noLine => "",
        _ => "ประเภท Serial ไม่ตรงกับบรรทัดนี้",
    };

    private async Task<(KitSerialTarget T, SerialPolicy P)> TargetAsync(Guid tenantId, Guid warehouseId, Guid woId, string kind, Guid? lineId, CancellationToken ct)
    {
        var t = await _repo.For(tenantId).TargetAsync(warehouseId, woId, kind, lineId, ct) ?? throw new InvalidOperationException("ไม่พบใบงานหรือบรรทัดนี้");
        var wo = await _kits.For(tenantId).GetWorkAsync(warehouseId, woId, ct) ?? throw new InvalidOperationException("ไม่พบใบงาน");
        var dk = wo.WoType == "Disassemble";
        var line = lineId is null ? null : wo.Lines.FirstOrDefault(l => l.Id == lineId);
        var err = KindOk(kind, dk, line?.LineNo == 0 && dk, lineId is null);
        if (err.Length > 0) throw new InvalidOperationException(err);
        var rules = await RulesAsync(tenantId, wo, ct);
        SerialPolicy? p = lineId is null ? rules.Kit : rules.Lines.GetValueOrDefault(lineId.Value);
        if (p is null) throw new InvalidOperationException($"{t.Sku} ไม่ได้ตั้งให้เก็บ Serial");
        return (t, p);
    }

    public async Task<SerialScanResult> ScanAsync(Guid tenantId, Guid warehouseId, Guid woId, string kind, Guid? lineId, IReadOnlyList<string> serials,
        string? deviceId, Guid? userId, CancellationToken ct = default)
    {
        if (serials.Count > SerialScanService.MaxChunk) throw new InvalidOperationException($"ส่งได้ครั้งละไม่เกิน {SerialScanService.MaxChunk} Serial");
        var (t, p) = await TargetAsync(tenantId, warehouseId, woId, kind, lineId, ct);
        if (t.Status is not ("Released" or "Picking" or "InProgress"))
            throw new InvalidOperationException($"ใบงาน {t.WoNumber} ยิง Serial ได้หลังปล่อยใบงานและก่อนปิด");
        var good = new List<SerialIn>(); var bad = new List<SerialReject>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in serials)
        {
            var (s, e) = p.Clean(raw);
            if (s is null) { if (!string.IsNullOrWhiteSpace(raw)) bad.Add(new SerialReject(raw.Trim(), e!)); continue; }
            if (seen.Add(s)) good.Add(new SerialIn(s));
        }
        var result = good.Count == 0 ? new SerialScanResult { Count = t.Count }
            : await _repo.For(tenantId).AddAsync(t, good, p.Check, p.CheckLocation, p.CheckLot, p.LegacyExempt, deviceId, userId, ct);
        result.Rejected.InsertRange(0, bad);
        return result;
    }

    public async Task<int> RemoveAsync(Guid tenantId, Guid warehouseId, Guid woId, string kind, Guid? lineId, IReadOnlyList<string>? serials, CancellationToken ct = default)
    {
        var t = await _repo.For(tenantId).TargetAsync(warehouseId, woId, kind, lineId, ct) ?? throw new InvalidOperationException("ไม่พบใบงานหรือบรรทัดนี้");
        if (t.Status is "Completed" or "Cancelled") throw new InvalidOperationException("ใบงานปิดแล้ว แก้ Serial ไม่ได้");
        return await _repo.For(tenantId).RemoveAsync(t, serials, ct);
    }
}
