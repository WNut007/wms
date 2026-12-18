using WMS.DAL.Repositories.Inventory.Serials;
using WMS.DAL.Repositories.Master;

namespace WMS.BLL.Services.Inventory;

// Serial scanning at receive and pick. Each call is one scan or a small chunk (up to 500) and is saved on the server
// right away, so a timed-out session or a swapped device loses nothing (Nut007 2026-12-18). Rules come from
// master.InventoryPolicies (SKU > Storer > default) — see SerialPolicy.
public interface ISerialScanService
{
    Task<IReadOnlyDictionary<Guid, SerialPolicy>> PoliciesAsync(Guid tenantId, Guid ownerId, IEnumerable<Guid> productIds, CancellationToken ct = default);

    Task<SerialScanResult> ReceiveScanAsync(Guid tenantId, Guid receiptId, Guid lineKey, IReadOnlyList<string> serials, string? deviceId,
        Guid userId, CancellationToken ct = default);
    Task<int> ReceiveRemoveAsync(Guid tenantId, Guid receiptId, Guid lineKey, IReadOnlyList<string>? serials, CancellationToken ct = default);

    Task<SerialScanResult> PickScanAsync(Guid tenantId, Guid pickTaskLineId, IReadOnlyList<string> serials, string? deviceId,
        Guid userId, CancellationToken ct = default);
    Task<int> PickRemoveAsync(Guid tenantId, Guid pickTaskLineId, IReadOnlyList<string>? serials, Guid userId, CancellationToken ct = default);

    // Lines of a pick task whose product needs serials at pick and does not have them all yet ("ProductCode n/m").
    Task<IReadOnlyList<string>> MissingPickSerialsAsync(Guid tenantId, Guid pickTaskId, CancellationToken ct = default);
    // Lines whose scanned serial count differs from the picked qty given ("ProductCode ยิง n หยิบ m").
    Task<IReadOnlyList<string>> PickSerialMismatchAsync(Guid tenantId, Guid pickTaskId, IReadOnlyDictionary<Guid, decimal> pickedByLine,
        CancellationToken ct = default);
    Task<int> ReleasePickTaskAsync(Guid tenantId, Guid pickTaskId, Guid userId, CancellationToken ct = default);
    // Serial state of every line of a pick job: only lines whose SKU scans at pick.
    Task<IReadOnlyList<PickSerialNeed>> WaveNeedsAsync(Guid tenantId, Guid waveId, CancellationToken ct = default);

    // Legacy stock (on hand before serials were required, Storer/SKU SerialLegacy = 'Scan'): register serials per slot.
    Task<SerialScanResult> RegisterScanAsync(Guid tenantId, Guid stockId, IReadOnlyList<string> serials, string? deviceId, Guid userId,
        CancellationToken ct = default);
}

public sealed record PickSerialNeed(Guid LineId, Guid PickTaskId, string ProductCode, decimal Expected, int Have, bool AllowPaste, string Check);

public sealed class SerialScanService : ISerialScanService
{
    public const int MaxChunk = 500;

    private readonly ISerialScanRepositoryFactory _repo;
    private readonly IInventoryPolicyRepositoryFactory _policies;

    private readonly ISerialRegisterRepositoryFactory? _register;

    public SerialScanService(ISerialScanRepositoryFactory repo, IInventoryPolicyRepositoryFactory policies,
        ISerialRegisterRepositoryFactory? register = null)
    {
        _repo = repo;
        _policies = policies;
        _register = register;
    }

    public async Task<SerialScanResult> RegisterScanAsync(Guid tenantId, Guid stockId, IReadOnlyList<string> serials, string? deviceId,
        Guid userId, CancellationToken ct = default)
    {
        var repo = (_register ?? throw new InvalidOperationException("ยังไม่ได้เปิดใช้การลงทะเบียน Serial")).For(tenantId);
        var slot = await repo.GetSlotAsync(stockId, ct)
            ?? throw new InvalidOperationException("ไม่พบสต็อกช่องนี้ หรือสินค้านี้ไม่ได้ตั้งให้ลงทะเบียน Serial ของเดิม");
        var policy = await PolicyAsync(tenantId, slot.OwnerId, slot.ProductId, ct);
        var (good, bad) = Clean(policy, serials);
        var result = good.Count == 0 ? new SerialScanResult { Count = slot.Registered }
            : await repo.RegisterAsync(slot, good, deviceId, userId, ct);
        result.Rejected.InsertRange(0, bad);
        return result;
    }

    public Task<IReadOnlyDictionary<Guid, SerialPolicy>> PoliciesAsync(Guid tenantId, Guid ownerId, IEnumerable<Guid> productIds,
        CancellationToken ct = default) => _policies.For(tenantId).ResolveSerialAsync(ownerId, productIds, ct);

    private async Task<SerialPolicy> PolicyAsync(Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct) =>
        (await PoliciesAsync(tenantId, ownerId, new[] { productId }, ct))[productId];

    // Clean every serial with the policy; bad ones come back rejected without touching the database.
    private static (List<SerialIn> Good, List<SerialReject> Bad) Clean(SerialPolicy p, IReadOnlyList<string> raw)
    {
        if (raw.Count > MaxChunk) throw new InvalidOperationException($"ส่งได้ครั้งละไม่เกิน {MaxChunk} Serial");
        var good = new List<SerialIn>();
        var bad = new List<SerialReject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in raw)
        {
            var (s, err) = p.Clean(r);
            if (s is null) { if (!string.IsNullOrWhiteSpace(r)) bad.Add(new SerialReject(r.Trim(), err!)); continue; }
            if (seen.Add(s)) good.Add(new SerialIn(s));
        }
        return (good, bad);
    }

    public async Task<SerialScanResult> ReceiveScanAsync(Guid tenantId, Guid receiptId, Guid lineKey, IReadOnlyList<string> serials,
        string? deviceId, Guid userId, CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var line = (await repo.GetReceiptLinesAsync(receiptId, ct)).FirstOrDefault(l => l.LineKey == lineKey)
            ?? throw new InvalidOperationException("ไม่พบบรรทัดนี้ในใบรับ (บันทึกร่างก่อนยิง Serial)");
        if (line.Status != "Draft") throw new InvalidOperationException($"ใบรับ {line.ReceivingNumber} โพสต์แล้ว ยิง Serial เพิ่มไม่ได้");
        var policy = await PolicyAsync(tenantId, line.OwnerId, line.ProductId, ct);
        if (!policy.InboundOn) throw new InvalidOperationException($"{line.ProductCode} ไม่ได้ตั้งให้เก็บ Serial ตอนรับ");
        var (good, bad) = Clean(policy, serials);
        var result = good.Count == 0
            ? new SerialScanResult { Count = (await repo.CountReceiveDraftsAsync(receiptId, ct)).GetValueOrDefault(lineKey) }
            : await repo.AddReceiveDraftsAsync(receiptId, lineKey, line.OwnerId, line.ProductId, good, deviceId, userId, ct);
        result.Rejected.InsertRange(0, bad);
        return result;
    }

    public async Task<int> ReceiveRemoveAsync(Guid tenantId, Guid receiptId, Guid lineKey, IReadOnlyList<string>? serials,
        CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var lines = await repo.GetReceiptLinesAsync(receiptId, ct);
        if (lines.Count > 0 && lines[0].Status != "Draft") throw new InvalidOperationException("ใบรับโพสต์แล้ว แก้ Serial ไม่ได้");
        return await repo.RemoveReceiveDraftsAsync(receiptId, lineKey, serials, ct);
    }

    public async Task<SerialScanResult> PickScanAsync(Guid tenantId, Guid pickTaskLineId, IReadOnlyList<string> serials, string? deviceId,
        Guid userId, CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var line = await repo.GetPickLineAsync(pickTaskLineId, ct) ?? throw new InvalidOperationException("ไม่พบรายการหยิบ");
        if (line.TaskStatus is not ("Pending" or "InProgress"))
            throw new InvalidOperationException($"งานหยิบ {line.PickNumber} ปิดแล้ว ({line.TaskStatus})");
        var policy = await PolicyAsync(tenantId, line.OwnerId, line.ProductId, ct);
        if (!policy.PickScan) throw new InvalidOperationException($"{line.ProductCode} ไม่ได้ตั้งให้ยิง Serial ตอนหยิบ");
        var (good, bad) = Clean(policy, serials);
        var result = good.Count == 0
            ? new SerialScanResult { Count = line.SerialCount }
            : await repo.AddPickAsync(line, good, policy.Check, policy.CheckLocation, policy.CheckLot, policy.LegacyExempt, deviceId, userId, ct);
        result.Rejected.InsertRange(0, bad);
        return result;
    }

    public async Task<int> PickRemoveAsync(Guid tenantId, Guid pickTaskLineId, IReadOnlyList<string>? serials, Guid userId,
        CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var line = await repo.GetPickLineAsync(pickTaskLineId, ct) ?? throw new InvalidOperationException("ไม่พบรายการหยิบ");
        if (line.TaskStatus is not ("Pending" or "InProgress"))
            throw new InvalidOperationException($"งานหยิบ {line.PickNumber} ปิดแล้ว แก้ Serial ไม่ได้");
        return await repo.RemovePickAsync(pickTaskLineId, serials, userId, ct);
    }

    public async Task<IReadOnlyList<string>> MissingPickSerialsAsync(Guid tenantId, Guid pickTaskId, CancellationToken ct = default)
    {
        var lines = await _repo.For(tenantId).GetPickLinesAsync(pickTaskId, ct);
        var missing = new List<string>();
        foreach (var g in lines.GroupBy(l => l.OwnerId))
        {
            var pol = await PoliciesAsync(tenantId, g.Key, g.Select(l => l.ProductId), ct);
            missing.AddRange(g.Where(l => pol[l.ProductId].PickScan && l.SerialCount < l.ExpectedQuantity)
                .Select(l => $"{l.ProductCode} {l.SerialCount}/{l.ExpectedQuantity:0.##}"));
        }
        return missing;
    }

    public async Task<IReadOnlyList<string>> PickSerialMismatchAsync(Guid tenantId, Guid pickTaskId,
        IReadOnlyDictionary<Guid, decimal> pickedByLine, CancellationToken ct = default)
    {
        var lines = await _repo.For(tenantId).GetPickLinesAsync(pickTaskId, ct);
        var bad = new List<string>();
        foreach (var g in lines.GroupBy(l => l.OwnerId))
        {
            var pol = await PoliciesAsync(tenantId, g.Key, g.Select(l => l.ProductId), ct);
            foreach (var l in g)
            {
                var picked = pickedByLine.TryGetValue(l.Id, out var q) ? q : 0m;
                if (pol[l.ProductId].PickScan ? l.SerialCount != picked : false)
                    bad.Add($"{l.ProductCode} ยิง {l.SerialCount} หยิบ {picked:0.##}");
            }
        }
        return bad;
    }

    public Task<int> ReleasePickTaskAsync(Guid tenantId, Guid pickTaskId, Guid userId, CancellationToken ct = default) =>
        _repo.For(tenantId).ReleasePickTaskAsync(pickTaskId, userId, ct);

    public async Task<IReadOnlyList<PickSerialNeed>> WaveNeedsAsync(Guid tenantId, Guid waveId, CancellationToken ct = default)
    {
        var lines = await _repo.For(tenantId).GetPickLinesByWaveAsync(waveId, ct);
        var res = new List<PickSerialNeed>();
        foreach (var g in lines.GroupBy(l => l.OwnerId))
        {
            var pol = await PoliciesAsync(tenantId, g.Key, g.Select(l => l.ProductId), ct);
            res.AddRange(g.Where(l => pol[l.ProductId].PickScan).Select(l => new PickSerialNeed(l.Id, l.PickTaskId, l.ProductCode,
                l.ExpectedQuantity, l.SerialCount, pol[l.ProductId].AllowPaste, pol[l.ProductId].Check)));
        }
        return res;
    }
}
