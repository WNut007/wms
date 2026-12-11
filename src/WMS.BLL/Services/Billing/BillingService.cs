using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Billing;

namespace WMS.BLL.Services.Billing;

public interface IBillingService
{
    // Collect activities from the last ~70 days and today's storage count (idempotent).
    Task<BillingCollectResult> CollectAsync(Guid tenantId, CancellationToken ct = default);
    // Which modules feed this tenant's billing (from its plan).
    Task<BillingSources> GetSourcesAsync(Guid tenantId, CancellationToken ct = default);
    // Collect, then (re)price the owner's run for the month. Returns the run id.
    Task<(Guid RunId, BillingCalcOutcome Outcome)> CalculateMonthAsync(Guid tenantId, Guid ownerId, int year, int month, Guid? userId,
        CancellationToken ct = default);
    Task<BillingCalcOutcome> RecalculateAsync(Guid tenantId, Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default);
    Task AddManualChargeAsync(Guid tenantId, Guid ownerId, Guid runId, string? description, decimal quantity, decimal unitPrice, Guid? userId,
        CancellationToken ct = default);
    Task DeleteManualChargeAsync(Guid tenantId, Guid ownerId, Guid runId, long chargeId, Guid? userId, CancellationToken ct = default);
    Task<Guid> CreateInvoiceAsync(Guid tenantId, Guid ownerId, Guid runId, InvoiceInput input, Guid? userId, CancellationToken ct = default);
    // Credit note against an issued / paid invoice: amount before VAT, optionally against one invoice line.
    Task<(Guid Id, string Number)> CreateCreditNoteAsync(Guid tenantId, Guid ownerId, Guid invoiceId, decimal amount, int? invoiceLineNumber,
        string? reason, Guid? userId, CancellationToken ct = default);
    Task VoidCreditNoteAsync(Guid tenantId, Guid ownerId, Guid creditNoteId, string? reason, Guid? userId, CancellationToken ct = default);

    Task<Guid> SaveRateCardAsync(Guid tenantId, Guid ownerId, RateCardHeaderInput header, Guid? userId, CancellationToken ct = default);
    Task SaveRateLineAsync(Guid tenantId, Guid ownerId, Guid cardId, string activityType, string basis, decimal? unitPrice,
        string? tierMeasure, string? storageUnit, decimal? markupPct, string? description, string? tiersText, Guid? userId,
        CancellationToken ct = default);
    Task SaveSurchargeAsync(Guid tenantId, Guid ownerId, Guid cardId, SurchargeInput rule, Guid? userId, CancellationToken ct = default);
}

public sealed class BillingService : IBillingService
{
    private static readonly TimeSpan Bangkok = TimeSpan.FromHours(7);
    private readonly IBillingRepositoryFactory _repos;
    private readonly ITenantModuleReader? _modules;
    private readonly TimeProvider _clock;

    // modules null = every source (tests, tools); the app passes the tenant's plan reader.
    public BillingService(IBillingRepositoryFactory repos, ITenantModuleReader? modules = null, TimeProvider? clock = null)
    {
        _repos = repos;
        _modules = modules;
        _clock = clock ?? TimeProvider.System;
    }

    public static DateTime TodayBangkok(TimeProvider clock) => clock.GetUtcNow().ToOffset(Bangkok).Date;

    // Billing is shared by both products: WMS feeds warehouse activities, OMS feeds order activities.
    public static BillingSources SourcesFor(TenantModules m) =>
        (m.Wms ? BillingSources.Warehouse : BillingSources.None) | (m.Oms ? BillingSources.Orders : BillingSources.None);

    public async Task<BillingSources> GetSourcesAsync(Guid tenantId, CancellationToken ct = default) =>
        _modules is null ? BillingSources.All : SourcesFor(await _modules.GetAsync(tenantId, ct));

    private async Task CollectSinceAsync(Guid tenantId, IBillingRepository repo, DateTime sinceUtc, CancellationToken ct) =>
        await repo.CollectAsync(sinceUtc, TodayBangkok(_clock), await GetSourcesAsync(tenantId, ct), ct);

    public async Task<BillingCollectResult> CollectAsync(Guid tenantId, CancellationToken ct = default) =>
        await _repos.Billing(tenantId).CollectAsync(_clock.GetUtcNow().UtcDateTime.AddDays(-70), TodayBangkok(_clock),
            await GetSourcesAsync(tenantId, ct), ct);

    public async Task<(Guid RunId, BillingCalcOutcome Outcome)> CalculateMonthAsync(Guid tenantId, Guid ownerId, int year, int month,
        Guid? userId, CancellationToken ct = default)
    {
        if (month is < 1 or > 12 || year is < 2000 or > 2100) throw new InvalidOperationException("เดือนไม่ถูกต้อง");
        var from = new DateTime(year, month, 1);
        var to = from.AddMonths(1).AddDays(-1);
        if (from > TodayBangkok(_clock)) throw new InvalidOperationException("ยังไม่ถึงเดือนนี้");

        var repo = _repos.Billing(tenantId);
        // Pick up anything from the period that the hourly job has not collected yet.
        var since = new DateTime(Math.Min(from.AddDays(-1).Ticks, _clock.GetUtcNow().UtcDateTime.AddDays(-70).Ticks), DateTimeKind.Utc);
        await CollectSinceAsync(tenantId, repo, since, ct);
        var runId = await repo.GetOrCreateRunAsync(ownerId, from, to, userId, ct);
        var outcome = await repo.CalculateAsync(ownerId, runId, userId, BillingCalculator.Price, ct)
            ?? throw new InvalidOperationException("รอบนี้ยืนยันแล้ว คำนวณใหม่ไม่ได้ ถ้าต้องแก้ ให้ยกเลิกรอบก่อน");
        return (runId, outcome);
    }

    public async Task<BillingCalcOutcome> RecalculateAsync(Guid tenantId, Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Billing(tenantId);
        var run = await repo.GetRunAsync(ownerId, runId, 0, ct) ?? throw new KeyNotFoundException();
        var since = new DateTime(Math.Min(run.Run.PeriodFrom.AddDays(-1).Ticks, _clock.GetUtcNow().UtcDateTime.AddDays(-70).Ticks), DateTimeKind.Utc);
        await CollectSinceAsync(tenantId, repo, since, ct);
        return await repo.CalculateAsync(ownerId, runId, userId, BillingCalculator.Price, ct)
            ?? throw new InvalidOperationException("รอบนี้ยืนยันแล้ว คำนวณใหม่ไม่ได้");
    }

    public async Task AddManualChargeAsync(Guid tenantId, Guid ownerId, Guid runId, string? description, decimal quantity, decimal unitPrice,
        Guid? userId, CancellationToken ct = default)
    {
        var d = description?.Trim();
        if (string.IsNullOrEmpty(d)) throw new InvalidOperationException("ใส่รายละเอียดค่าบริการ");
        if (d.Length > 300) throw new InvalidOperationException("รายละเอียดยาวเกิน 300 ตัวอักษร");
        if (quantity <= 0 || quantity > 1_000_000) throw new InvalidOperationException("จำนวนต้องมากกว่า 0");
        if (unitPrice == 0 || Math.Abs(unitPrice) > 100_000_000) throw new InvalidOperationException("ใส่ราคาต่อหน่วย (ติดลบได้ถ้าเป็นส่วนลด)");
        var repo = _repos.Billing(tenantId);
        if (!await repo.AddManualChargeAsync(ownerId, runId, d, quantity, unitPrice, userId, ct))
            throw new InvalidOperationException("รอบนี้ยืนยันแล้ว เพิ่มรายการไม่ได้");
        await repo.CalculateAsync(ownerId, runId, userId, BillingCalculator.Price, ct);   // minimum top-up follows the new total
    }

    public async Task DeleteManualChargeAsync(Guid tenantId, Guid ownerId, Guid runId, long chargeId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Billing(tenantId);
        if (!await repo.DeleteManualChargeAsync(ownerId, runId, chargeId, ct))
            throw new InvalidOperationException("ลบรายการนี้ไม่ได้ (รอบยืนยันแล้ว หรือไม่มีรายการนี้)");
        await repo.CalculateAsync(ownerId, runId, userId, BillingCalculator.Price, ct);
    }

    public async Task<Guid> CreateInvoiceAsync(Guid tenantId, Guid ownerId, Guid runId, InvoiceInput input, Guid? userId,
        CancellationToken ct = default)
    {
        if (input.VatRate is < 0 or > 30) throw new InvalidOperationException("อัตรา VAT ไม่ถูกต้อง");
        if (input.WhtRate is < 0 or > 15) throw new InvalidOperationException("อัตราหัก ณ ที่จ่ายไม่ถูกต้อง");
        if (input.DueDate is { } due && due.Date < input.InvoiceDate.Date) throw new InvalidOperationException("วันครบกำหนดต้องไม่ก่อนวันที่ใบแจ้งหนี้");
        return await _repos.Billing(tenantId).CreateInvoiceAsync(ownerId, runId, input, userId, InvoiceGrouping.Group, ct)
            ?? throw new InvalidOperationException("ออกใบแจ้งหนี้ได้เฉพาะรอบที่ยืนยันแล้วและยังไม่มีใบแจ้งหนี้");
    }

    public async Task<(Guid Id, string Number)> CreateCreditNoteAsync(Guid tenantId, Guid ownerId, Guid invoiceId, decimal amount,
        int? invoiceLineNumber, string? reason, Guid? userId, CancellationToken ct = default)
    {
        var why = reason?.Trim() ?? "";
        if (why.Length < 3) throw new InvalidOperationException("ระบุเหตุผลของใบลดหนี้");
        if (why.Length > 500) throw new InvalidOperationException("เหตุผลยาวเกิน 500 ตัวอักษร");
        amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0) throw new InvalidOperationException("ใส่จำนวนเงินที่ลดหนี้ (ก่อน VAT)");
        var repo = _repos.Billing(tenantId);
        var inv = await repo.GetInvoiceAsync(ownerId, invoiceId, ct) ?? throw new KeyNotFoundException();
        if (inv.Invoice.Status is not ("Issued" or "Paid")) throw new InvalidOperationException("ออกใบลดหนี้ได้เฉพาะใบแจ้งหนี้ที่ออกแล้ว");
        if (invoiceLineNumber is { } n && inv.Lines.All(l => l.LineNumber != n)) throw new InvalidOperationException("ไม่พบรายการนี้ในใบแจ้งหนี้");
        // VAT and withholding follow the invoice's own rates.
        var vat = Math.Round(amount * inv.Invoice.VatRate / 100m, 2, MidpointRounding.AwayFromZero);
        var wht = Math.Round(amount * inv.Invoice.WhtRate / 100m, 2, MidpointRounding.AwayFromZero);
        return await repo.CreateCreditNoteAsync(ownerId, invoiceId,
                   new NewBillingCreditNote(TodayBangkok(_clock), invoiceLineNumber, why, amount, vat, wht), userId, ct)
               ?? throw new InvalidOperationException(invoiceLineNumber is null
                   ? "ยอดลดหนี้รวมเกินยอดใบแจ้งหนี้ (ก่อน VAT)"
                   : "ยอดลดหนี้รวมของรายการนี้เกินจำนวนเงินของรายการ");
    }

    public async Task VoidCreditNoteAsync(Guid tenantId, Guid ownerId, Guid creditNoteId, string? reason, Guid? userId, CancellationToken ct = default)
    {
        var why = reason?.Trim() ?? "";
        if (why.Length < 3) throw new InvalidOperationException("ระบุเหตุผลที่ยกเลิก");
        if (!await _repos.Billing(tenantId).VoidCreditNoteAsync(ownerId, creditNoteId, why.Length > 500 ? why[..500] : why, userId, ct))
            throw new InvalidOperationException("ใบลดหนี้นี้ถูกยกเลิกไปแล้ว");
    }

    public async Task<Guid> SaveRateCardAsync(Guid tenantId, Guid ownerId, RateCardHeaderInput h, Guid? userId, CancellationToken ct = default)
    {
        var code = h.Code?.Trim().ToUpperInvariant() ?? "";
        var name = h.Name?.Trim() ?? "";
        if (code.Length is 0 or > 30) throw new InvalidOperationException("ใส่รหัสเรทการ์ด (ไม่เกิน 30 ตัว)");
        if (name.Length is 0 or > 200) throw new InvalidOperationException("ใส่ชื่อเรทการ์ด");
        if (h.EffectiveTo is { } to && to.Date < h.EffectiveFrom.Date) throw new InvalidOperationException("วันสิ้นสุดต้องไม่ก่อนวันเริ่ม");
        if (h.MinimumMonthlyCharge is < 0) throw new InvalidOperationException("ขั้นต่ำรายเดือนต้องไม่ติดลบ");
        return await _repos.Billing(tenantId).SaveRateCardAsync(ownerId, h with { Code = code, Name = name }, userId, ct)
            ?? throw new InvalidOperationException("รหัสนี้มีอยู่แล้ว หรือมีคนแก้เรทการ์ดนี้ไปก่อน กรุณาโหลดใหม่");
    }

    public async Task SaveRateLineAsync(Guid tenantId, Guid ownerId, Guid cardId, string activityType, string basis, decimal? unitPrice,
        string? tierMeasure, string? storageUnit, decimal? markupPct, string? description, string? tiersText, Guid? userId,
        CancellationToken ct = default)
    {
        if (!BillingLabels.ActivityTypes.Contains(activityType)) throw new InvalidOperationException("เลือกกิจกรรม");
        if (!BillingLabels.Bases.Contains(basis)) throw new InvalidOperationException("เลือกวิธีคิดราคา");
        IReadOnlyList<RateTierInput> tiers = Array.Empty<RateTierInput>();
        switch (basis)
        {
            case "PerOrderTiered":
                if (!BillingLabels.TierMeasures.Contains(tierMeasure)) throw new InvalidOperationException("เลือกว่านับขั้นบันไดจากจำนวนชิ้นหรือจำนวนรายการ");
                tiers = RateTierParser.Parse(tiersText, out var err);
                if (err is not null) throw new InvalidOperationException(err);
                if (tiers.Count == 0) throw new InvalidOperationException("ใส่ขั้นบันไดอย่างน้อย 1 ช่วง");
                unitPrice = null;
                break;
            case "PassThrough":
                if (markupPct is < 0 or > 1000) throw new InvalidOperationException("บวกเพิ่ม % ไม่ถูกต้อง");
                unitPrice = null;
                break;
            default:
                if (unitPrice is not { } p || p <= 0) throw new InvalidOperationException("ใส่ราคาต่อหน่วย");
                break;
        }
        if (basis != "PerOrderTiered") tierMeasure = null;
        if (basis != "PassThrough") markupPct = null;
        if (activityType == "Storage")
        {
            if (basis != "PerDay") throw new InvalidOperationException("ค่าเก็บสินค้าคิดต่อวันเท่านั้น");
            if (!BillingLabels.StorageUnits.Contains(storageUnit)) throw new InvalidOperationException("เลือกหน่วยเก็บ (ช่องเก็บ หรือ พาเลท)");
        }
        else
        {
            storageUnit = null;
            if (basis == "PerDay") throw new InvalidOperationException("คิดต่อวันใช้กับค่าเก็บสินค้าเท่านั้น");
        }
        if (activityType == "MonthlyFee" && basis != "Flat") throw new InvalidOperationException("ค่าบริการรายเดือนต้องเป็นแบบเหมาต่อเดือน");
        if (basis == "Flat" && activityType != "MonthlyFee") throw new InvalidOperationException("เหมาต่อเดือนใช้กับค่าบริการรายเดือนเท่านั้น");
        if (basis == "PassThrough" && activityType != "Shipping") throw new InvalidOperationException("ตามจริง + บวกเพิ่ม ใช้กับค่าขนส่งเท่านั้น");
        var desc = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (desc is { Length: > 200 }) throw new InvalidOperationException("คำอธิบายยาวเกิน 200 ตัวอักษร");

        if (!await _repos.Billing(tenantId).SaveRateLineAsync(ownerId, cardId,
                new RateCardLineInput(activityType, basis, unitPrice, tierMeasure, storageUnit, markupPct, desc, tiers), userId, ct))
            throw new InvalidOperationException("แก้เรทการ์ดนี้ไม่ได้ (หมดอายุแล้ว หรือไม่มีเรทการ์ดนี้)");
    }

    public async Task SaveSurchargeAsync(Guid tenantId, Guid ownerId, Guid cardId, SurchargeInput r, Guid? userId, CancellationToken ct = default)
    {
        var code = r.Code?.Trim().ToUpperInvariant() ?? "";
        var name = r.Name?.Trim() ?? "";
        if (code.Length is 0 or > 30) throw new InvalidOperationException("ใส่รหัสค่าบวกเพิ่ม (ไม่เกิน 30 ตัว)");
        if (name.Length is 0 or > 200) throw new InvalidOperationException("ใส่ชื่อค่าบวกเพิ่ม");
        if (!BillingLabels.SurchargeMeasures.Contains(r.Measure)) throw new InvalidOperationException("เลือกเงื่อนไข");
        if (r.AppliesToActivityType is { } at && !BillingLabels.ActivityTypes.Contains(at)) throw new InvalidOperationException("เลือกกิจกรรม");
        if (r.AmountType is not ("Fixed" or "Percent")) throw new InvalidOperationException("เลือกบาท หรือ %");
        if (r.Amount <= 0) throw new InvalidOperationException("ใส่จำนวนเงินหรือ %");
        if (r.Scope is not ("PerParcel" or "PerOrder")) throw new InvalidOperationException("เลือกคิดต่อกล่องหรือต่อออเดอร์");
        var weightBasis = r.Measure == "ParcelWeightKg" ? r.WeightBasis : "Actual";
        if (!BillingLabels.WeightBases.Contains(weightBasis)) throw new InvalidOperationException("เลือกน้ำหนักจริงหรือน้ำหนักตามปริมาตร");
        var match = r.Measure == "Province" ? r.MatchText?.Trim() : null;
        if (r.Measure == "Province" && string.IsNullOrEmpty(match)) throw new InvalidOperationException("ใส่ชื่อจังหวัด");
        decimal? from = r.Measure == "Province" ? null : r.RangeFrom, to = r.Measure == "Province" ? null : r.RangeTo;
        if (r.Measure != "Province" && from is null && to is null) throw new InvalidOperationException("ใส่ช่วงอย่างน้อยหนึ่งด้าน");
        if (from is { } f && to is { } t && t <= f) throw new InvalidOperationException("ช่วงสิ้นสุดต้องมากกว่าช่วงเริ่ม");

        if (!await _repos.Billing(tenantId).SaveSurchargeAsync(ownerId, cardId,
                r with { Code = code, Name = name, WeightBasis = weightBasis, MatchText = match, RangeFrom = from, RangeTo = to }, userId, ct))
            throw new InvalidOperationException("แก้เรทการ์ดนี้ไม่ได้ (หมดอายุแล้ว หรือไม่มีเรทการ์ดนี้)");
    }
}
