using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Carriers;

public interface ICodPayoutService
{
    Task<(Guid Id, string Number)> CreateAsync(Guid tenantId, Guid ownerId, DateTime upTo, decimal deductions, string? deductionNote,
        string? notes, Guid? userId, CancellationToken ct = default);
    Task ApproveAsync(Guid tenantId, Guid ownerId, Guid payoutId, Guid? userId, CancellationToken ct = default);
    Task MarkPaidAsync(Guid tenantId, Guid ownerId, Guid payoutId, DateTime? paidAt, string? paymentRef, Guid? userId, CancellationToken ct = default);
    Task VoidAsync(Guid tenantId, Guid ownerId, Guid payoutId, string? reason, Guid? userId, CancellationToken ct = default);
}

// Owner COD payouts: money a carrier paid to the 3PL that the 3PL passes on to the Owner.
// Only collections already Remitted (statement imported, amount matched) count; Disputed ones wait.
public sealed class CodPayoutService : ICodPayoutService
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly Func<DateTime> _clock;

    public CodPayoutService(IOmsRepositoryFactory repos, Func<DateTime>? clock = null)
    {
        _repos = repos;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    private DateTime TodayBangkok => _clock().AddHours(7).Date;

    public async Task<(Guid Id, string Number)> CreateAsync(Guid tenantId, Guid ownerId, DateTime upTo, decimal deductions,
        string? deductionNote, string? notes, Guid? userId, CancellationToken ct = default)
    {
        if (upTo.Date > TodayBangkok) throw new InvalidOperationException("วันที่ตัดยอดต้องไม่เกินวันนี้");
        deductions = Math.Round(deductions, 2, MidpointRounding.AwayFromZero);
        if (deductions < 0) throw new InvalidOperationException("ยอดหักต้องไม่ติดลบ");
        var dNote = Clean(deductionNote, 200);
        if (deductions > 0 && dNote is null) throw new InvalidOperationException("ระบุว่าหักค่าอะไร");
        var created = await _repos.Shipping(tenantId).CreatePayoutAsync(ownerId,
            new NewCodPayout(upTo.Date, deductions, dNote, Clean(notes, 500)), userId, ct);
        return created ?? throw new InvalidOperationException(
            "ไม่มียอด COD ที่ขนส่งโอนให้เราแล้วและยังไม่ได้จ่ายเจ้าของสินค้าถึงวันที่นี้ หรือยอดหักมากกว่ายอด COD");
    }

    public async Task ApproveAsync(Guid tenantId, Guid ownerId, Guid payoutId, Guid? userId, CancellationToken ct = default)
    {
        if (!await _repos.Shipping(tenantId).ApprovePayoutAsync(ownerId, payoutId, userId, ct))
            throw new InvalidOperationException("อนุมัติได้เฉพาะรายการร่าง");
    }

    public async Task MarkPaidAsync(Guid tenantId, Guid ownerId, Guid payoutId, DateTime? paidAt, string? paymentRef, Guid? userId,
        CancellationToken ct = default)
    {
        var reference = Clean(paymentRef, 100) ?? throw new InvalidOperationException("ใส่เลขที่อ้างอิงการโอน");
        var date = (paidAt ?? TodayBangkok).Date;
        if (date > TodayBangkok) throw new InvalidOperationException("วันที่โอนต้องไม่เกินวันนี้");
        if (!await _repos.Shipping(tenantId).MarkPayoutPaidAsync(ownerId, payoutId, date, reference, userId, ct))
            throw new InvalidOperationException("บันทึกการโอนได้เฉพาะรายการที่อนุมัติแล้ว");
    }

    public async Task VoidAsync(Guid tenantId, Guid ownerId, Guid payoutId, string? reason, Guid? userId, CancellationToken ct = default)
    {
        var why = Clean(reason, 500);
        if (why is null || why.Length < 3) throw new InvalidOperationException("ระบุเหตุผลที่ยกเลิก");
        if (!await _repos.Shipping(tenantId).VoidPayoutAsync(ownerId, payoutId, why, userId, ct))
            throw new InvalidOperationException("ยกเลิกได้เฉพาะรายการที่ยังไม่ได้โอน");
    }

    private static string? Clean(string? s, int max)
    {
        var t = s?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > max ? t[..max] : t;
    }
}
