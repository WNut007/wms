using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;
using E = WMS.BLL.Services.Oms.Verification.VerificationEngine;

namespace WMS.BLL.Services.Oms.Verification;

// Payment slips: attach → read (AI, or typed by staff) → slip rules → auto-release or a person decides.
// Orders: order rules (VerificationService.Orders.cs). Settings: VerificationService.Settings.cs.
// Every change to an order (results, payment status, holds) commits in one TransactionScope; repositories
// close their connection after each call, so the scope stays a local SQL transaction.
public sealed partial class VerificationService : IVerificationService
{
    public const string HoldPayment = "PaymentUnverified", HoldFlag = "AiFlagged";

    private readonly IOmsRepositoryFactory _repos;
    private readonly IVerificationAi _ai;
    private readonly ISlipImageSource _images;
    private readonly ISecretProtector _secrets;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<VerificationService> _logger;
    private readonly TimeProvider _clock;

    public VerificationService(IOmsRepositoryFactory repos, IVerificationAi ai, ISlipImageSource images, ISecretProtector secrets,
        IChannelOrderService orders, ILogger<VerificationService> logger, TimeProvider? clock = null)
    {
        _repos = repos;
        _ai = ai;
        _images = images;
        _secrets = secrets;
        _orders = orders;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public bool AiEnabled => _ai.IsEnabled;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async Task<Guid> AttachSlipAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid fileId, byte[] sha256, string source,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        var order = await repo.GetOrderFactsAsync(ownerId, orderId, ct) ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.PaymentMethod != "Transfer") throw new VerificationException("ออเดอร์นี้ไม่ได้ชำระด้วยการโอน ไม่ต้องแนบสลิป");
        if (order.PaymentStatus == "Verified") throw new VerificationException("ออเดอร์นี้ตรวจการชำระเงินผ่านแล้ว");
        if (order.Status is not ("Received" or "OnHold")) throw new VerificationException("ออเดอร์นี้ส่งเข้าคลังหรือยกเลิกไปแล้ว");

        var id = Guid.NewGuid();
        var dupOf = await repo.FindSlipByHashAsync(ownerId, sha256, id, ct);
        using (var scope = Scope())
        {
            await repo.InsertSlipAsync(new NewPaymentSlip(id, ownerId, orderId, fileId, source, sha256, dupOf), userId, ct);
            await repo.SetPaymentStatusAsync(ownerId, orderId, "Verifying", userId, ct);
            scope.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
        // The same image again: no need to read it to know.
        if (dupOf is not null) await CheckSlipAsync(tenantId, ownerId, id, userId, ct);
        return id;
    }

    public async Task<SlipCheckResult?> ReadSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, CancellationToken ct = default)
    {
        if (!_ai.IsEnabled) return null;
        var repo = _repos.Verification(tenantId);
        var slip = await repo.GetSlipAsync(ownerId, slipId, ct) ?? throw new KeyNotFoundException("ไม่พบสลิป");
        if (slip.MatchStatus is "Approved" or "Rejected") return null;

        var file = await _images.LoadAsync(tenantId, slip.FileId, ct);
        SlipReadingInput reading;
        if (file is not { } f)
            reading = Unread("ไม่พบไฟล์สลิป");
        else if (!f.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            reading = Unread("ไฟล์ไม่ใช่รูปภาพ ให้พนักงานกรอกข้อมูลเอง");
        else
        {
            try
            {
                var r = await _ai.ReadSlipAsync(f.Bytes, f.ContentType, ct);
                reading = new SlipReadingInput(r.Amount, r.PaidAtUtc, r.Reference, r.Bank, r.ReceiverName, r.ReceiverAccount,
                    E.MaskName(r.SenderName), r.ConfidencePct, r.Model,
                    !r.Readable ? "AI อ่านสลิปไม่ได้" + (r.Note is null ? "" : ": " + r.Note) : r.Note is null ? null : "AI สังเกต: " + r.Note);
            }
            catch (VerificationAiException e) when (e.InnerException is not null)
            {
                // The call itself failed (network, limits): leave the slip unread so the next run tries again.
                _logger.LogWarning(e, "Slip {SlipId} not read this time", slipId);
                return null;
            }
            catch (VerificationAiException e)
            {
                reading = Unread(e.Message);
            }
        }
        await repo.SaveReadingAsync(ownerId, slipId, reading, null, ct);
        return await CheckSlipAsync(tenantId, ownerId, slipId, null, ct);

        SlipReadingInput Unread(string why) => new(null, null, null, null, null, null, null, null, _ai.ModelName, why);
    }

    public async Task<SlipCheckResult> SaveManualReadingAsync(Guid tenantId, Guid ownerId, Guid slipId, ManualSlipValues v, Guid? userId,
        CancellationToken ct = default)
    {
        if (v.Amount is not { } amt || amt <= 0 || amt > 100_000_000) throw new VerificationException("กรอกยอดเงินตามสลิป");
        if (v.PaidAtLocal is not { } local) throw new VerificationException("กรอกวันเวลาที่โอนตามสลิป");
        var utc = DateTime.SpecifyKind(local, DateTimeKind.Unspecified).AddHours(-7);
        var account = Clean(v.ReceiverAccount, 40);
        if (account is not null && !System.Text.RegularExpressions.Regex.IsMatch(account, @"^[0-9xX*•\- ]+$"))
            throw new VerificationException("เลขบัญชีผู้รับใช้ได้เฉพาะตัวเลข ขีด และ x แทนเลขที่ถูกปิด");

        var repo = _repos.Verification(tenantId);
        var ok = await repo.SaveReadingAsync(ownerId, slipId, new SlipReadingInput(
            Math.Round(amt, 2), utc, Clean(v.Reference, 100), Clean(v.Bank, 50)?.ToUpperInvariant(), Clean(v.ReceiverName, 200), account,
            null, 100m, "Manual", null), userId, ct);
        if (!ok) throw new VerificationException("สลิปนี้ตัดสินแล้ว แก้ข้อมูลไม่ได้");
        return await CheckSlipAsync(tenantId, ownerId, slipId, userId, ct);
    }

    public async Task<SlipCheckResult> CheckSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        var slip = await repo.GetSlipAsync(ownerId, slipId, ct) ?? throw new KeyNotFoundException("ไม่พบสลิป");
        var order = await repo.GetOrderFactsAsync(ownerId, slip.ChannelOrderId, ct) ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        var rules = E.Effective((await EnsureRulesAsync(repo, ownerId, userId, ct)).Where(r => r.IsActive).Select(ToDef), ownerId, order.ShopId)
            .Where(r => E.IsSlipRule(r.RuleType)).ToList();

        var dupOf = slip.DuplicateOfSlipId;
        if (dupOf is null && slip.ExtractedRef is { Length: >= 6 } reference)
            dupOf = await repo.FindSlipByRefAsync(ownerId, reference, slipId, ct);
        string? dupDetail = null;
        if (dupOf is { } d)
        {
            var other = await repo.GetSlipAsync(ownerId, d, ct);
            dupDetail = other is null ? "สลิปนี้เคยใช้แล้ว"
                : other.ChannelOrderId == slip.ChannelOrderId ? "สลิปนี้ส่งมาแล้วในออเดอร์เดียวกัน"
                : $"สลิปนี้เคยใช้กับออเดอร์ {other.OrderNumber}";
        }

        var facts = new SlipFacts(slip.ExtractedAmount, slip.ExtractedPaidAt, slip.ExtractedRef, slip.ExtractedBank, slip.ReceiverName,
            slip.ReceiverAccountMasked, slip.ConfidencePct, dupOf is not null, dupDetail,
            Unreadable: slip.ReadAt is not null && slip.ExtractedAmount is null);
        var accounts = await AccountsAsync(repo, ownerId, ct);
        var orderFacts = await OrderFactsAsync(repo, order, 0, ct);
        var outcomes = rules.Select(r => (Rule: r, Outcome: E.CheckSlip(r, facts, orderFacts, accounts, Now))).ToList();
        var status = slip.ReadAt is null && dupOf is null ? "Pending" : E.SlipMatchStatus(facts, outcomes);
        if (status == "Pending")
            return new SlipCheckResult(status, false, outcomes.Select(o => Line(o.Rule, o.Outcome)).ToList());   // nothing read yet
        var auto = status == "Matched" && E.AutoRelease(outcomes) && order.PaymentStatus != "Verified";

        using (var scope = Scope())
        {
            await repo.InsertResultsAsync(order.Id, outcomes.Select(o =>
                new NewVerificationResult(o.Rule.Id, slipId, o.Outcome.Result, o.Outcome.Detail, o.Outcome.ConfidencePct,
                    slip.ReadBy is "Manual" or null ? null : slip.ReadBy)).ToList(), ct);
            await repo.SetSlipStatusAsync(ownerId, slipId, status, dupOf, ct);
            if (auto)
            {
                await repo.SetPaymentStatusAsync(ownerId, order.Id, "Verified", userId, ct);
                await repo.ResolveHoldAsync(ownerId, order.Id, HoldPayment, "สลิปผ่านการตรวจอัตโนมัติ", userId, ct);
            }
            scope.Complete();
        }
        if (auto) _orders.InvalidateCounts(tenantId, ownerId);
        return new SlipCheckResult(status, auto, outcomes.Select(o => Line(o.Rule, o.Outcome)).ToList());
    }

    public async Task ApproveSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, int version, string? note, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        var slip = await repo.GetSlipAsync(ownerId, slipId, ct) ?? throw new KeyNotFoundException("ไม่พบสลิป");
        var text = Clean(note, 500);
        using (var scope = Scope())
        {
            if (!await repo.ReviewSlipAsync(ownerId, slipId, "Approved", text, version, userId, ct))
                throw new VerificationException("สลิปนี้ถูกแก้หรือตัดสินไปแล้ว โหลดหน้าใหม่");
            await repo.OverrideResultsAsync(ownerId, slip.ChannelOrderId, slipId, "อนุมัติสลิป" + (text is null ? "" : ": " + text), userId, ct);
            await repo.SetPaymentStatusAsync(ownerId, slip.ChannelOrderId, "Verified", userId, ct);
            await repo.ResolveHoldAsync(ownerId, slip.ChannelOrderId, HoldPayment, "อนุมัติสลิปแล้ว", userId, ct);
            scope.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
    }

    public async Task RejectSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, int version, string note, Guid? userId, CancellationToken ct = default)
    {
        var text = Clean(note, 500);
        if (text is null || text.Length < 3) throw new VerificationException("ระบุเหตุผลที่ปฏิเสธอย่างน้อย 3 ตัวอักษร");
        var repo = _repos.Verification(tenantId);
        var slip = await repo.GetSlipAsync(ownerId, slipId, ct) ?? throw new KeyNotFoundException("ไม่พบสลิป");
        using (var scope = Scope())
        {
            if (!await repo.ReviewSlipAsync(ownerId, slipId, "Rejected", text, version, userId, ct))
                throw new VerificationException("สลิปนี้ถูกแก้หรือตัดสินไปแล้ว โหลดหน้าใหม่");
            if (slip.PaymentStatus != "Verified")
            {
                await repo.SetPaymentStatusAsync(ownerId, slip.ChannelOrderId, "Rejected", userId, ct);
                await repo.HoldAsync(ownerId, slip.ChannelOrderId, HoldPayment, "สลิปถูกปฏิเสธ: " + text, userId, ct);
            }
            scope.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<ReceiverAccount>> AccountsAsync(IVerificationRepository repo, Guid ownerId, CancellationToken ct)
    {
        var list = new List<ReceiverAccount>();
        foreach (var a in await repo.GetAccountsAsync(ownerId, activeOnly: true, ct))
        {
            try { list.Add(new ReceiverAccount(a.BankCode, a.AccountName, _secrets.Unprotect(a.AccountNumberEncrypted))); }
            catch (Exception e) { _logger.LogWarning(e, "Bank account {AccountId} could not be decrypted", a.Id); }
        }
        return list;
    }

    private static RuleDef ToDef(VerificationRuleRow r) =>
        new(r.Id, r.RuleType, r.Name, r.ParamsJson, r.ConditionText, r.OnFail, r.OnPassAutoRelease, r.MinConfidencePct, r.OwnerId, r.ShopId, r.Priority);

    private static CheckLine Line(RuleDef r, RuleOutcome o) => new(r.Name, r.RuleType, o.Result, o.Detail);

    private static TransactionScope Scope() => new(TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(30) },
        TransactionScopeAsyncFlowOption.Enabled);

    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        return t.Length <= max ? t : t[..max];
    }
}
