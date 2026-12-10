using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.Verification;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Item 9 on a real database: a transfer order waits on its slip, a matching slip releases it on its
// own, a short or duplicate slip stays for a person, approve / reject, the AI reading path (faked),
// order checks that hold or only flag, and another Owner sees none of it.
[Collection("oms-db")]
public sealed class VerificationTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private const string ShopAccount = "1234512346";
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly FakeAi _ai = new();

    public VerificationTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
    }

    private VerificationService Service(bool ai = false)
    {
        _ai.Enabled = ai;
        return new VerificationService(_db.Repos, _ai, new FakeImages(), new ReverseProtector(), _orders, NullLogger<VerificationService>.Instance);
    }

    private async Task<Guid> NewOwnerAsync(VerificationService svc)
    {
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        using (var c = _db.Open())
            c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'VF-' + @tag, N'Owner ' + @tag, 'Customer3PL');
                        INSERT master.ProductOwners (Id, ProductId, OwnerId, IsPreferred, IsActive, EffectiveFrom, CreatedAt)
                            VALUES (NEWID(), @product, @owner, 0, 1, '2026-01-01', SYSUTCDATETIME());",
                new { owner, tag, product = _db.ProductId });
        await svc.AddAccountAsync(T, owner, "KBANK", "ร้านทดสอบ", "123-4-51234-6", null);
        return owner;
    }

    private async Task<Guid> OrderAsync(Guid owner, string payment = "Transfer", decimal qty = 2, decimal price = 500m)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = owner, OrderedAt = DateTime.UtcNow.AddHours(-1), RecipientName = "ผู้ซื้อ ทดสอบ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = payment,
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductId, ProductCode = "TEST-001", Quantity = qty, UnitPrice = price } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Message)));
        return r.OrderId!.Value;
    }

    private (Guid FileId, byte[] Hash) File(string content)
    {
        var id = Guid.NewGuid();
        using (var c = _db.Open())
            c.Execute(@"INSERT documents.Files (Id, EntityType, EntityId, FileName, ContentType, FileSize, Extension, Category, StorageProvider, StorageKey)
                        VALUES (@id, 'ChannelOrder', 'x', 'slip.png', 'image/png', 10, '.png', 'PaymentSlip', 'Local', 'k')", new { id });
        return (id, SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
    }

    private (string Status, string Payment, string Verification, int OpenHolds) State(Guid order)
    {
        using var c = _db.Open();
        return c.QuerySingle<(string, string, string, int)>(
            @"SELECT o.Status, o.PaymentStatus, o.VerificationStatus,
                     (SELECT COUNT(*) FROM oms.ChannelOrderHolds h WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open')
              FROM oms.ChannelOrders o WHERE o.Id = @order", new { order });
    }

    private static ManualSlipValues Values(decimal amount, string account = "xxx-x-x1234-x", string? reference = null) =>
        new(amount, DateTime.UtcNow.AddHours(7).AddMinutes(-20), reference ?? "REF" + Guid.NewGuid().ToString("N")[..10], "SCB", account, "ร้านทดสอบ");

    [SqlFact]
    public async Task TransferOrder_WaitsForSlip_MatchingSlipReleasesItself()
    {
        var svc = Service();
        var owner = await NewOwnerAsync(svc);
        var order = await OrderAsync(owner);
        Assert.Equal(("OnHold", "AwaitingSlip"), (State(order).Status, State(order).Payment));

        var (file, hash) = File("slip-1-" + order);
        var slip = await svc.AttachSlipAsync(T, owner, order, file, hash, "Upload", null);
        Assert.Equal("Verifying", State(order).Payment);

        var r = await svc.SaveManualReadingAsync(T, owner, slip, Values(1000m), null);
        Assert.Equal("Matched", r.MatchStatus);
        Assert.True(r.AutoReleased);
        Assert.All(r.Lines, l => Assert.Equal("Pass", l.Result));
        var s = State(order);
        Assert.Equal(("Received", "Verified", 0), (s.Status, s.Payment, s.OpenHolds));

        // Another Owner sees nothing.
        Assert.Null(await _db.Repos.Verification(T).GetSlipAsync(_db.OwnerB, slip));
        await Assert.ThrowsAnyAsync<Exception>(() => svc.SaveManualReadingAsync(T, _db.OwnerB, slip, Values(1000m), null));
        // Paid already: no more slips.
        var (f2, h2) = File("again-" + order);
        await Assert.ThrowsAsync<VerificationException>(() => svc.AttachSlipAsync(T, owner, order, f2, h2, "Upload", null));
    }

    [SqlFact]
    public async Task ShortSlip_StaysHeld_RejectThenApprove()
    {
        var svc = Service();
        var owner = await NewOwnerAsync(svc);
        var order = await OrderAsync(owner);
        var (file, hash) = File("short-" + order);
        var slip = await svc.AttachSlipAsync(T, owner, order, file, hash, "Upload", null);

        var r = await svc.SaveManualReadingAsync(T, owner, slip, Values(900m), null);
        Assert.Equal("Mismatch", r.MatchStatus);
        Assert.False(r.AutoReleased);
        Assert.Equal("Fail", r.Lines.Single(l => l.RuleType == "SlipAmountMatch").Result);
        Assert.Equal("OnHold", State(order).Status);

        var row = (await _db.Repos.Verification(T).GetSlipAsync(owner, slip))!;
        await Assert.ThrowsAsync<VerificationException>(() => svc.RejectSlipAsync(T, owner, slip, row.Version, "", null));
        await svc.RejectSlipAsync(T, owner, slip, row.Version, "ยอดไม่ครบ", null);
        Assert.Equal(("OnHold", "Rejected"), (State(order).Status, State(order).Payment));

        // The buyer sends the rest: a second slip, approved by a person even though the amount is short.
        var (f2, h2) = File("rest-" + order);
        var slip2 = await svc.AttachSlipAsync(T, owner, order, f2, h2, "Upload", null);
        await svc.SaveManualReadingAsync(T, owner, slip2, Values(100m), null);
        var row2 = (await _db.Repos.Verification(T).GetSlipAsync(owner, slip2))!;
        await svc.ApproveSlipAsync(T, owner, slip2, row2.Version, "รวมสองสลิปครบ", null);
        var s = State(order);
        Assert.Equal(("Received", "Verified", 0), (s.Status, s.Payment, s.OpenHolds));
        Assert.Equal("Approved", (await _db.Repos.Verification(T).GetSlipAsync(owner, slip2))!.MatchStatus);
    }

    [SqlFact]
    public async Task DuplicateImage_AndWrongAccount_NeverAutoRelease()
    {
        var svc = Service();
        var owner = await NewOwnerAsync(svc);
        var o1 = await OrderAsync(owner);
        var o2 = await OrderAsync(owner);
        var (file, hash) = File("dup-" + o1);
        var s1 = await svc.AttachSlipAsync(T, owner, o1, file, hash, "Upload", null);
        await svc.SaveManualReadingAsync(T, owner, s1, Values(1000m, reference: "DUPREF" + o1.ToString("N")[..8]), null);
        Assert.Equal("Received", State(o1).Status);

        var (file2, _) = File("dup-copy");
        var s2 = await svc.AttachSlipAsync(T, owner, o2, file2, hash, "Upload", null);   // same image bytes
        Assert.Equal("Duplicate", (await _db.Repos.Verification(T).GetSlipAsync(owner, s2))!.MatchStatus);
        Assert.Equal("OnHold", State(o2).Status);

        var (file3, hash3) = File("other-account-" + o2);
        var s3 = await svc.AttachSlipAsync(T, owner, o2, file3, hash3, "Upload", null);
        var r = await svc.SaveManualReadingAsync(T, owner, s3, Values(1000m, account: "xxx-x-x9999-x"), null);
        Assert.Equal("Fail", r.Lines.Single(l => l.RuleType == "SlipReceiverAccount").Result);
        Assert.Equal("OnHold", State(o2).Status);

        // The same bank reference on a new image is a duplicate too.
        var (file4, hash4) = File("ref-again-" + o2);
        var s4 = await svc.AttachSlipAsync(T, owner, o2, file4, hash4, "Upload", null);
        var r4 = await svc.SaveManualReadingAsync(T, owner, s4, Values(1000m, reference: "DUPREF" + o1.ToString("N")[..8]), null);
        Assert.Equal("Duplicate", r4.MatchStatus);
        Assert.Equal("OnHold", State(o2).Status);
    }

    [SqlFact]
    public async Task AiReading_FillsSlip_AndReleases()
    {
        var svc = Service(ai: true);
        var owner = await NewOwnerAsync(svc);
        var order = await OrderAsync(owner);
        _ai.Reading = new SlipReading(true, 1000m, DateTime.UtcNow.AddMinutes(-30), "AI" + Guid.NewGuid().ToString("N")[..10], "KBANK",
            "ร้านทดสอบ", "xxx-x-x1234-x", "สมหญิง รักดี", 97m, null, "fake-model");
        var (file, hash) = File("ai-" + order);
        var slip = await svc.AttachSlipAsync(T, owner, order, file, hash, "Upload", null);

        var r = await svc.ReadSlipAsync(T, owner, slip);
        Assert.NotNull(r);
        Assert.True(r!.AutoReleased);
        var row = (await _db.Repos.Verification(T).GetSlipAsync(owner, slip))!;
        Assert.Equal("fake-model", row.ReadBy);
        Assert.Equal("สมหญิง ร***", row.SenderNameMasked);   // stored masked
        Assert.Equal("Received", State(order).Status);

        // Low confidence: a person has to look.
        var o2 = await OrderAsync(owner);
        _ai.Reading = _ai.Reading with { Reference = "AI2" + Guid.NewGuid().ToString("N")[..8], ConfidencePct = 50m };
        var (f2, h2) = File("ai-low-" + o2);
        var s2 = await svc.AttachSlipAsync(T, owner, o2, f2, h2, "Upload", null);
        var r2 = await svc.ReadSlipAsync(T, owner, s2);
        Assert.False(r2!.AutoReleased);
        Assert.Equal("OnHold", State(o2).Status);

        // A transient AI failure leaves the slip unread for the next run.
        var o3 = await OrderAsync(owner);
        _ai.Throw = true;
        var (f3, h3) = File("ai-down-" + o3);
        var s3 = await svc.AttachSlipAsync(T, owner, o3, f3, h3, "Upload", null);
        Assert.Null(await svc.ReadSlipAsync(T, owner, s3));
        Assert.Null((await _db.Repos.Verification(T).GetSlipAsync(owner, s3))!.ReadAt);
    }

    [SqlFact]
    public async Task OrderChecks_FlagOnlyDoesNotHold_HoldRuleHolds_ClearReleases()
    {
        var svc = Service();
        var owner = await NewOwnerAsync(svc);

        // 30 pieces breaks the default quantity rule, which only flags.
        var big = await OrderAsync(owner, payment: "Prepaid", qty: 30, price: 10m);
        var r = (await svc.CheckOrderAsync(T, owner, big, null))!;
        Assert.Equal("Flagged", r.Overall);
        Assert.False(r.Held);
        Assert.Equal("Received", State(big).Status);
        Assert.Null(await svc.CheckIfNeededAsync(T, owner, big, null));   // already checked, nothing holds

        // Make the high-value rule hold, then check an expensive order.
        var rule = (await svc.GetRulesAsync(T, owner, null)).Single(x => x.RuleType == "HighValue");
        await svc.SaveRuleAsync(T, owner, new WMS.DAL.Repositories.Oms.VerificationRuleUpdate(rule.Id, rule.Name, "{\"thresholdBaht\":500}",
            null, "Hold", false, rule.MinConfidencePct, true, rule.Version), null);
        var pricey = await OrderAsync(owner, payment: "Prepaid", qty: 1, price: 900m);
        var held = (await svc.CheckIfNeededAsync(T, owner, pricey, null))!;
        Assert.True(held.Held);
        Assert.Equal(("OnHold", "Failed"), (State(pricey).Status, State(pricey).Verification));

        await Assert.ThrowsAsync<VerificationException>(() => svc.ClearOrderFlagAsync(T, owner, pricey, "", null));
        await svc.ClearOrderFlagAsync(T, owner, pricey, "ลูกค้าประจำ โทรยืนยันแล้ว", null);
        var s = State(pricey);
        Assert.Equal(("Received", "Passed", 0), (s.Status, s.Verification, s.OpenHolds));

        // Rules belong to the Owner: OwnerB still has the defaults.
        Assert.Equal(20000m, decimal.Parse(System.Text.Json.JsonDocument.Parse(
            (await svc.GetRulesAsync(T, _db.OwnerB, null)).Single(x => x.RuleType == "HighValue").ParamsJson!).RootElement.GetProperty("thresholdBaht").ToString()));
    }

    [SqlFact]
    public async Task Accounts_EncryptedAndUnique()
    {
        var svc = Service();
        var owner = await NewOwnerAsync(svc);
        await Assert.ThrowsAsync<VerificationException>(() => svc.AddAccountAsync(T, owner, "KBANK", "ซ้ำ", ShopAccount, null));
        await Assert.ThrowsAsync<VerificationException>(() => svc.AddAccountAsync(T, owner, "KBANK", "สั้น", "12345", null));
        var a = Assert.Single(await _db.Repos.Verification(T).GetAccountsAsync(owner, activeOnly: true));
        Assert.Equal("2346", a.AccountLast4);
        Assert.NotEqual(ShopAccount, System.Text.Encoding.UTF8.GetString(a.AccountNumberEncrypted));
    }

    private sealed class FakeAi : IVerificationAi
    {
        public bool Enabled;
        public bool Throw;
        public SlipReading? Reading;
        public bool IsEnabled => Enabled;
        public string ModelName => "fake-model";
        public Task<SlipReading> ReadSlipAsync(byte[] image, string mediaType, CancellationToken ct = default) =>
            Throw ? throw new VerificationAiException("down", new HttpRequestException("timeout")) : Task.FromResult(Reading!);
        public Task<CustomJudgement> JudgeAsync(string condition, string orderSummary, CancellationToken ct = default) =>
            Task.FromResult(new CustomJudgement(true, "ok", 99m, ModelName));
    }

    private sealed class FakeImages : ISlipImageSource
    {
        public Task<(byte[] Bytes, string ContentType)?> LoadAsync(Guid tenantId, Guid fileId, CancellationToken ct = default) =>
            Task.FromResult<(byte[], string)?>((new byte[] { 1, 2, 3 }, "image/png"));
    }

    private sealed class ReverseProtector : ISecretProtector
    {
        public byte[] Protect(string plaintext) => System.Text.Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray()));
        public string Unprotect(byte[] ciphertext) => new(System.Text.Encoding.UTF8.GetString(ciphertext).Reverse().ToArray());
    }
}
