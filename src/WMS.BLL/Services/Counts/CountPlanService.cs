using WMS.DAL.Repositories.Counts;

namespace WMS.BLL.Services.Counts;

// /Inventory/Counts workflow on counts.CycleCounts (migration 104):
//   Planned (scope only) -> Start = snapshot stock in scope -> Counting -> Submit -> Review -> Approve (posts variance) | Cancel.
// Defaults (Claude's recommendation, accepted by Nut007 2026-12-19): blind count on; a line goes back for a second count
// when |count - system| > max(1 piece, 2% of system); the second count must be done by a different person; the approver
// must not be anyone who counted or submitted the round. The variance is posted by CycleCountService.ApproveAndApplyAsync
// (Cycle movements, not Adjustments - CLAUDE.md rule).
public interface ICountPlanService
{
    Task<Guid> SaveAsync(Guid tenantId, Guid warehouseId, Guid? id, CountHead head, Guid userId, CancellationToken ct = default);
    Task<int> StartAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
    Task<int> SaveCountsAsync(Guid tenantId, Guid warehouseId, Guid id, IReadOnlyList<(Guid Line, decimal Qty)> counts, Guid userId, CancellationToken ct = default);
    /// <summary>Returns the number of lines sent back for a second count (0 = round is now waiting for approval).</summary>
    Task<int> SubmitAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
    Task<int> RecountAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
    Task ApproveAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
    Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid userId, CancellationToken ct = default);
}

public sealed class CountPlanService : ICountPlanService
{
    public static readonly string[] Types = { "loc", "sku", "abc", "random" };
    private const int MaxLines = 3000;
    private readonly ICountPlanRepositoryFactory _repo;
    private readonly ICycleCountService _cc;

    public CountPlanService(ICountPlanRepositoryFactory repo, ICycleCountService cc) { _repo = repo; _cc = cc; }

    private static async Task<CountHead> Head(ICountPlanRepository r, Guid wh, Guid id, CancellationToken ct) =>
        await r.GetHeadAsync(wh, id, ct) ?? throw new ArgumentException("ไม่พบรอบนับนี้ในคลังที่เลือก");

    public async Task<Guid> SaveAsync(Guid tenantId, Guid warehouseId, Guid? id, CountHead h, Guid userId, CancellationToken ct = default)
    {
        h.Type = (h.Type ?? "loc").Trim().ToLowerInvariant();
        if (Array.IndexOf(Types, h.Type) < 0) throw new ArgumentException("เลือกแบบการนับ");
        h.Scope = string.IsNullOrWhiteSpace(h.Scope) ? null : h.Scope.Trim();
        if (h.Type == "random") h.Scope = (int.TryParse(h.Scope, out var n) ? Math.Clamp(n, 1, 500) : 20).ToString();
        else if (h.Scope is null) throw new ArgumentException(h.Type switch { "sku" => "ใส่รหัส SKU ที่จะนับ", "abc" => "เลือกกลุ่ม ABC", _ => "ใส่โซนหรือรหัสตำแหน่งที่จะนับ" });
        if (h.Scope?.Length > 200) throw new ArgumentException("ขอบเขตยาวเกิน 200 ตัวอักษร");
        if (h.RecountPct is < 0 or > 50) throw new ArgumentException("เกณฑ์นับซ้ำ % ต้องอยู่ระหว่าง 0 - 50");
        if (h.RecountMinQty < 0) throw new ArgumentException("เกณฑ์นับซ้ำ (ชิ้น) ติดลบไม่ได้");
        h.Notes = string.IsNullOrWhiteSpace(h.Notes) ? null : h.Notes.Trim();
        var r = _repo.For(tenantId);
        if (id is { } g && g != Guid.Empty)
        {
            var cur = await Head(r, warehouseId, g, ct);
            if (cur.Status is "Applied" or "Cancelled") throw new InvalidOperationException("รอบนับนี้ปิดแล้ว แก้ไม่ได้");
            await r.UpdatePlanAsync(g, h, userId, ct);
            return g;
        }
        var prefix = $"CYC-{DateTime.UtcNow:yyyyMMdd}-";
        var no = prefix + (await r.CountForPrefixAsync(prefix, ct) + 1).ToString("0000");
        var nid = Guid.NewGuid();
        await r.InsertPlanAsync(nid, no, warehouseId, h, userId, ct);
        return nid;
    }

    public async Task<int> StartAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status != "Planned") throw new InvalidOperationException("เริ่มนับได้เฉพาะรอบที่ยังวางแผนอยู่");
        var rows = await r.SnapshotAsync(warehouseId, h.Type, h.Scope, ct);
        if (rows.Count == 0) throw new InvalidOperationException("ไม่พบสต็อกตามขอบเขตนี้ · ตรวจรหัสโซน / ตำแหน่ง / SKU อีกครั้ง");
        if (rows.Count > MaxLines) throw new InvalidOperationException($"ขอบเขตนี้มี {rows.Count:N0} รายการ เกิน {MaxLines:N0} · แบ่งเป็นหลายรอบ");
        if (!await r.StartAsync(id, rows, userId, ct)) throw new InvalidOperationException("รอบนับนี้ถูกเริ่มไปแล้ว");
        return rows.Count;
    }

    public async Task<int> SaveCountsAsync(Guid tenantId, Guid warehouseId, Guid id, IReadOnlyList<(Guid Line, decimal Qty)> counts, Guid userId, CancellationToken ct = default)
    {
        if (counts.Count == 0) throw new ArgumentException("ไม่มีรายการที่จะบันทึก");
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status != "Counting") throw new InvalidOperationException("บันทึกยอดนับได้เฉพาะรอบที่กำลังนับ");
        var lines = (await r.GetLinesAsync(id, ct)).ToDictionary(l => l.Id);
        var saved = 0;
        foreach (var (lineId, qty) in counts)
        {
            if (qty < 0) throw new ArgumentException("จำนวนที่นับติดลบไม่ได้");
            if (!lines.TryGetValue(lineId, out var l)) throw new ArgumentException("ไม่พบรายการนับ");
            if (h.Round >= 2)
            {
                if (!l.NeedsRecount) throw new InvalidOperationException($"{l.Loc} · {l.Sku} ไม่ต้องนับซ้ำ");
                if (l.By1Id == userId) throw new InvalidOperationException($"{l.Loc} · {l.Sku}: นับซ้ำต้องเป็นคนละคนกับคนนับครั้งแรก");
            }
            if (await r.SaveCountAsync(id, lineId, qty, h.Round, userId, ct)) saved++;
        }
        return saved;
    }

    public async Task<int> SubmitAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status != "Counting") throw new InvalidOperationException("ส่งตรวจได้เฉพาะรอบที่กำลังนับ");
        var lines = await r.GetLinesAsync(id, ct);
        var left = h.Round >= 2 ? lines.Count(l => l.NeedsRecount && l.C2 is null) : lines.Count(l => l.Status == "Pending");
        if (left > 0) throw new InvalidOperationException($"ยังไม่ได้นับ{(h.Round >= 2 ? "ซ้ำ" : "")} {left} รายการ · ช่องว่างให้ใส่ 0");
        await _cc.SubmitForReviewAsync(tenantId, id, userId, ct);
        // only the first round sends over-tolerance lines back automatically; a second round goes straight to review
        return h.Round == 1 ? await r.MarkRecountAsync(id, userId, ct) : 0;
    }

    public async Task<int> RecountAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status != "Review") throw new InvalidOperationException("สั่งนับซ้ำได้เฉพาะรอบที่รอตรวจผลต่าง");
        var n = await r.MarkRecountAsync(id, userId, ct, all: true);
        if (n == 0) throw new InvalidOperationException("ไม่มีรายการที่ต่างจากระบบ");
        return n;
    }

    public async Task ApproveAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status != "Review") throw new InvalidOperationException("อนุมัติได้เฉพาะรอบที่รอตรวจผลต่าง");
        var lines = await r.GetLinesAsync(id, ct);
        if (lines.Any(l => l.By1Id == userId || l.By2Id == userId)) throw new InvalidOperationException("ผู้อนุมัติต้องไม่ใช่คนนับในรอบนี้");
        try { await _cc.ApproveAndApplyAsync(tenantId, id, userId, ct); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("self-approved")) { throw new InvalidOperationException("ผู้อนุมัติต้องไม่ใช่คนส่งตรวจรอบนี้"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("negative") || ex.Message.Contains("Insufficient")) { throw new InvalidOperationException("ปรับยอดไม่ได้: สต็อกบางรายการถูกใช้ไประหว่างนับ จนยอดจะติดลบ · สั่งนับซ้ำ"); }
    }

    public async Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new ArgumentException("ใส่เหตุผลอย่างน้อย 3 ตัวอักษร");
        var r = _repo.For(tenantId);
        var h = await Head(r, warehouseId, id, ct);
        if (h.Status == "Applied") throw new InvalidOperationException("รอบนี้ปรับยอดแล้ว ยกเลิกไม่ได้");
        await _cc.CancelAsync(tenantId, id, reason.Trim(), userId, ct);
    }
}
