using System.Transactions;
using Microsoft.Extensions.Configuration;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.AdjustDocs;

namespace WMS.BLL.Services.Inventory;

// /Inventory/Adjust (real): Draft -> submit (value + approval level frozen) -> approve posts every line | reject (back to requester).
// Rules (defaults recommended in the stock-group mockup):
//   - requester / submitter can never approve their own doc;
//   - value = sum |delta| x cost; <= Inventory:AdjustLeadLimit (default 2,000 THB) any user with Approve on INVENTORY.ADJUSTMENTS,
//     above that only MANAGER or ADMIN;
//   - approve = one TransactionScope over IStockRepository.UpsertOnHandAsync per line (MovementType Adjust, ReferenceType
//     'AdjustDocLine'); CK_Stock_OnHand_NonNegative / CK_Stock_Allocated_NotOverOnHand stop a minus that the stock no longer has.
public interface IAdjustDocService
{
    decimal LeadLimit { get; }
    Task<(Guid Id, string No, int Lines)> SaveAsync(Guid tenantId, Guid warehouseId, Guid? id, AdjHead h, IReadOnlyList<AdjLineIn> lines, Guid userId, CancellationToken ct = default);
    Task<string> SubmitAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
    Task ApproveAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default);
    Task RejectAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid userId, CancellationToken ct = default);
    Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default);
}

public sealed class AdjustDocService : IAdjustDocService
{
    public static readonly string[] Reasons = { "Damaged", "Expired", "Lost", "Found", "ReturnedToSupplier", "Sample", "Other" };
    private const int MaxLines = 500;
    private readonly IAdjustDocRepositoryFactory _repo;
    private readonly IStockRepositoryFactory _stock;

    public AdjustDocService(IAdjustDocRepositoryFactory repo, IStockRepositoryFactory stock, IConfiguration config)
    {
        _repo = repo; _stock = stock;
        LeadLimit = decimal.TryParse(config["Inventory:AdjustLeadLimit"], out var v) && v > 0 ? v : 2000m;
    }

    public decimal LeadLimit { get; }

    public async Task<(Guid Id, string No, int Lines)> SaveAsync(Guid tenantId, Guid warehouseId, Guid? id, AdjHead h, IReadOnlyList<AdjLineIn> lines, Guid userId, CancellationToken ct = default)
    {
        if (!Reasons.Contains(h.Reason)) throw new ArgumentException("เลือกเหตุผลการปรับยอด");
        if (h.OwnerId == Guid.Empty) throw new ArgumentException("เลือก Storer");
        if (h.Reason == "Other" && string.IsNullOrWhiteSpace(h.Notes)) throw new ArgumentException("เหตุผล 'อื่น ๆ' ต้องเขียนหมายเหตุ");
        if (lines.Count > MaxLines) throw new ArgumentException($"ใบเดียวใส่ได้ไม่เกิน {MaxLines} รายการ");
        if (lines.Any(l => l.Delta == 0)) throw new ArgumentException("จำนวนปรับต้องไม่เป็น 0");
        if (lines.GroupBy(l => l.StockId).Any(g => g.Count() > 1)) throw new ArgumentException("มีสต็อกเดียวกันซ้ำในใบ · รวมเป็นบรรทัดเดียว");
        if (h.Reason == "Found" && lines.Any(l => l.Delta < 0)) throw new ArgumentException("เหตุผล 'พบของเกิน' ใช้ได้กับการเพิ่มเท่านั้น");
        if (h.Reason is "Damaged" or "Expired" or "Lost" or "ReturnedToSupplier" or "Sample" && lines.Any(l => l.Delta > 0))
            throw new ArgumentException("เหตุผลนี้ใช้ได้กับการลดเท่านั้น · ของเกินให้ใช้ 'พบของเกิน'");
        h.RefDoc = Trim(h.RefDoc, 100); h.Notes = Trim(h.Notes, 500);
        var clean = lines.Select(l => l with { Notes = Trim(l.Notes, 200) }).ToList();

        var repo = _repo.For(tenantId);
        var isNew = id is null;
        var docId = id ?? Guid.NewGuid();
        string no;
        if (isNew) no = await repo.NextNumberAsync(ct);
        else no = (await repo.GetHeadAsync(warehouseId, docId, ct))?.No ?? throw new InvalidOperationException("ไม่พบใบปรับยอด");
        var kept = await repo.SaveAsync(docId, no, warehouseId, h, clean, userId, isNew, ct);
        if (kept < 0) throw new InvalidOperationException("ใบนี้ส่งอนุมัติหรือปิดแล้ว แก้ไม่ได้");
        if (kept != clean.Count) throw new InvalidOperationException($"บันทึกได้ {kept} จาก {clean.Count} รายการ · บางรายการไม่ใช่สต็อกของ Storer นี้ในคลังนี้");
        return (docId, no, kept);
    }

    public async Task<string> SubmitAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var h = await repo.GetHeadAsync(warehouseId, id, ct) ?? throw new InvalidOperationException("ไม่พบใบปรับยอด");
        if (h.Status is not ("Draft" or "Rejected")) throw new InvalidOperationException("ใบนี้ส่งอนุมัติแล้ว");
        var lines = await repo.GetLinesAsync(id, ct);
        if (lines.Count == 0) throw new ArgumentException("ยังไม่มีรายการ · กด F2 เลือกสต็อก");
        var bad = lines.FirstOrDefault(l => l.OnHand + l.Delta < 0);
        if (bad is not null) throw new ArgumentException($"{bad.Loc} {bad.Sku}: ลด {-bad.Delta:0.##} แต่คงเหลือ {bad.OnHand:0.##}");
        var value = Math.Round(lines.Sum(l => Math.Abs(l.Delta) * l.Cost), 2);
        // A line without a cost price (Products.CostPrice NULL/0) has no known value -> the manager decides, never the lead.
        var level = value > LeadLimit || lines.Any(l => l.Cost <= 0) ? "manager" : "lead";
        if (!await repo.SubmitAsync(id, value, level, userId, ct)) throw new InvalidOperationException("ใบนี้ถูกแก้โดยคนอื่น · โหลดใหม่");
        return level;
    }

    public async Task ApproveAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, IReadOnlyCollection<string> roles, CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var h = await repo.GetHeadAsync(warehouseId, id, ct) ?? throw new InvalidOperationException("ไม่พบใบปรับยอด");
        if (h.Status != "Pending") throw new InvalidOperationException("ใบนี้ไม่ได้รออนุมัติ");
        if (h.CreatedBy == userId || h.SubmittedBy == userId) throw new InvalidOperationException("ผู้ขอปรับอนุมัติใบของตัวเองไม่ได้");
        if (h.NeedLevel == "manager" && !roles.Any(r => r is "MANAGER" or "ADMIN"))
            throw new InvalidOperationException($"มูลค่าเกิน {LeadLimit:#,0} บาท หรือบางรายการไม่มีราคาทุน ต้องให้ผู้จัดการคลังอนุมัติ");
        var lines = await repo.GetLinesAsync(id, ct);

        // No MSDTC: the stock repo and this repo each run Dapper commands that open + close their connection one at a time with the
        // same connection string, so SqlClient reuses the one pooled connection already enlisted (lightweight transaction, never
        // promoted). Checked on Linux, where a promotion would throw PlatformNotSupportedException: multi-line approve passes.
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);
        var stock = _stock.For(tenantId);
        foreach (var l in lines)
        {
            var ctx = new StockMovementContext(StockMovementType.Adjust, userId, "AdjustDocLine", l.Id, $"{h.Reason}: {h.No}" + (string.IsNullOrWhiteSpace(l.Notes) ? "" : $" · {l.Notes}"));
            await stock.UpsertOnHandAsync(new StockKey(l.LocationId, l.ProductId, l.LotId, l.PalletId, l.OwnerId, l.UomId), l.Delta, ctx, ct);
        }
        if (!await repo.DecideAsync(id, "Applied", null, userId, ct)) throw new InvalidOperationException("ใบนี้ถูกแก้โดยคนอื่น · โหลดใหม่");
        scope.Complete();
    }

    public async Task RejectAsync(Guid tenantId, Guid warehouseId, Guid id, string reason, Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new ArgumentException("เขียนเหตุผลที่ไม่อนุมัติ (อย่างน้อย 3 ตัวอักษร)");
        var repo = _repo.For(tenantId);
        var h = await repo.GetHeadAsync(warehouseId, id, ct) ?? throw new InvalidOperationException("ไม่พบใบปรับยอด");
        if (h.CreatedBy == userId || h.SubmittedBy == userId) throw new InvalidOperationException("ผู้ขอปรับตัดสินใบของตัวเองไม่ได้ · ยกเลิกใบแทน");
        if (!await repo.DecideAsync(id, "Rejected", Trim(reason, 300), userId, ct)) throw new InvalidOperationException("ใบนี้ไม่ได้รออนุมัติ");
    }

    public async Task CancelAsync(Guid tenantId, Guid warehouseId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var repo = _repo.For(tenantId);
        var h = await repo.GetHeadAsync(warehouseId, id, ct) ?? throw new InvalidOperationException("ไม่พบใบปรับยอด");
        if (!await repo.CancelAsync(id, userId, ct)) throw new InvalidOperationException(h.Status == "Applied" ? "ปรับยอดแล้ว ยกเลิกไม่ได้ · ทำใบปรับยอดกลับแทน" : "ใบนี้ปิดแล้ว");
    }

    private static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();
}
