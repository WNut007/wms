using WMS.BLL.Services.Oms.Verification;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

public class VerificationEngineTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Shop = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private static RuleDef Rule(string type, string? json = null, string onFail = "Hold", bool auto = true,
        decimal minConf = 90, Guid? owner = null, Guid? shop = null, int priority = 10) =>
        new(Guid.NewGuid(), type, type, json, null, onFail, auto, minConf, owner ?? Owner, shop, priority);

    private static SlipFacts Slip(decimal? amount = 1250m, DateTime? paid = null, string? account = "xxx-x-x1234-x",
        decimal? conf = 98, bool dup = false, bool unreadable = false) =>
        new(amount, paid ?? Now.AddHours(-1), "REF123456", "KBANK", "ร้านดี", account, conf, dup, dup ? "ซ้ำ" : null, unreadable);

    private static OrderFacts Order(decimal total = 1250m, string method = "OwnCarrier", string? phone = "0812345678",
        string? postal = "10110", decimal[]? qty = null, int refusals = 0) =>
        new(total, Now.AddHours(-2), "สมชาย ใจดี", phone, "1/2 ถนนสุขุมวิท", postal, "กรุงเทพมหานคร", "วัฒนา", method,
            qty ?? new[] { 1m, 2m }, refusals);

    private static readonly ReceiverAccount[] Accounts = { new("KBANK", "ร้านดี", "123-4-51234-6") };

    // ── amount ──────────────────────────────────────────────────────────

    [Fact]
    public void Amount_Exact_Passes() =>
        Assert.Equal("Pass", VerificationEngine.CheckSlip(Rule("SlipAmountMatch", "{\"toleranceBaht\":0}"), Slip(), Order(), Accounts, Now).Result);

    [Fact]
    public void Amount_Underpaid_Fails() =>
        Assert.Equal("Fail", VerificationEngine.CheckSlip(Rule("SlipAmountMatch"), Slip(amount: 1200m), Order(), Accounts, Now).Result);

    [Fact]
    public void Amount_Overpaid_OnlyFlags() =>
        Assert.Equal("Flag", VerificationEngine.CheckSlip(Rule("SlipAmountMatch"), Slip(amount: 1300m), Order(), Accounts, Now).Result);

    [Fact]
    public void Amount_WithinTolerance_Passes() =>
        Assert.Equal("Pass", VerificationEngine.CheckSlip(Rule("SlipAmountMatch", "{\"toleranceBaht\":1}"), Slip(amount: 1249.5m), Order(), Accounts, Now).Result);

    [Fact]
    public void Amount_FailWithFlagRule_BecomesFlag() =>
        Assert.Equal("Flag", VerificationEngine.CheckSlip(Rule("SlipAmountMatch", onFail: "Flag"), Slip(amount: 1000m), Order(), Accounts, Now).Result);

    [Fact]
    public void LowConfidence_Flags_EvenWhenValuesMatch()
    {
        var o = VerificationEngine.CheckSlip(Rule("SlipAmountMatch", minConf: 90), Slip(conf: 60), Order(), Accounts, Now);
        Assert.Equal("Flag", o.Result);
        Assert.Equal(60, o.ConfidencePct);
    }

    [Fact]
    public void Unreadable_Flags_ButDuplicateStillChecked()
    {
        Assert.Equal("Flag", VerificationEngine.CheckSlip(Rule("SlipAmountMatch"), Slip(unreadable: true), Order(), Accounts, Now).Result);
        Assert.Equal("Fail", VerificationEngine.CheckSlip(Rule("SlipDuplicate", onFail: "Reject"), Slip(unreadable: true, dup: true), Order(), Accounts, Now).Result);
    }

    // ── date ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(-1, "Pass")]     // an hour ago
    [InlineData(-100, "Fail")]   // older than 72 h
    [InlineData(2, "Fail")]      // in the future
    [InlineData(-27, "Fail")]    // more than 24 h before the order (order was 2 h ago)
    [InlineData(-20, "Pass")]    // before the order but within 24 h
    public void Date_Window(int hoursFromNow, string expected) =>
        Assert.Equal(expected, VerificationEngine.CheckSlip(Rule("SlipDateWithin", "{\"maxAgeHours\":72,\"allowBeforeOrderHours\":24}"),
            Slip(paid: Now.AddHours(hoursFromNow)), Order(), Accounts, Now).Result);

    // ── receiver account ────────────────────────────────────────────────

    [Theory]
    [InlineData("xxx-x-x1234-x", "1234512346", true)]
    [InlineData("xxx-x-51234-6", "1234512346", true)]
    [InlineData("1234512346", "123-4-51234-6", true)]
    [InlineData("xxx-x-x1234", "1234512346", false)] // aligned from the right: 1234 sits in the wrong place
    [InlineData("xxx-x-x9999-x", "1234512346", false)]
    [InlineData("xxxxxxx-x6", "1234512346", false)] // only one visible digit
    [InlineData("12345123461", "1234512346", false)] // longer than the account
    [InlineData("", "1234512346", false)]
    public void AccountMatches_Cases(string printed, string full, bool expected) =>
        Assert.Equal(expected, VerificationEngine.AccountMatches(printed, full));

    [Fact]
    public void Receiver_NoAccountsSet_Flags() =>
        Assert.Equal("Flag", VerificationEngine.CheckSlip(Rule("SlipReceiverAccount"), Slip(), Order(), Array.Empty<ReceiverAccount>(), Now).Result);

    [Fact]
    public void Receiver_OtherAccount_Fails() =>
        Assert.Equal("Fail", VerificationEngine.CheckSlip(Rule("SlipReceiverAccount"), Slip(account: "xxx-x-x7777-x"), Order(), Accounts, Now).Result);

    [Fact]
    public void Receiver_ShopAccount_Passes() =>
        Assert.Equal("Pass", VerificationEngine.CheckSlip(Rule("SlipReceiverAccount"), Slip(), Order(), Accounts, Now).Result);

    // ── order rules ─────────────────────────────────────────────────────

    [Fact]
    public void Address_Complete_Passes() =>
        Assert.Equal("Pass", VerificationEngine.CheckOrder(Rule("AddressComplete"), Order()).Result);

    [Fact]
    public void Address_BadPhoneAndPostal_FailsListingBoth()
    {
        var o = VerificationEngine.CheckOrder(Rule("AddressComplete"), Order(phone: "12", postal: "1011"));
        Assert.Equal("Fail", o.Result);
        Assert.Contains("เบอร์โทร", o.Detail);
        Assert.Contains("รหัสไปรษณีย์", o.Detail);
    }

    [Theory]
    [InlineData("SelfPickup")]
    [InlineData("PlatformLogistics")]
    public void Address_NotNeeded_Passes(string method) =>
        Assert.Equal("Pass", VerificationEngine.CheckOrder(Rule("AddressComplete"), Order(method: method, phone: null, postal: null)).Result);

    [Fact]
    public void HighValue_OverThreshold_FlagsWhenRuleFlags() =>
        Assert.Equal("Flag", VerificationEngine.CheckOrder(Rule("HighValue", "{\"thresholdBaht\":1000}", onFail: "Flag"), Order(total: 5000m)).Result);

    [Fact]
    public void Quantity_PerLineAndTotal()
    {
        var r = Rule("QuantityAnomaly", "{\"maxQtyPerLine\":5,\"maxTotalQty\":8}");
        Assert.Equal("Fail", VerificationEngine.CheckOrder(r, Order(qty: new[] { 6m })).Result);
        Assert.Equal("Fail", VerificationEngine.CheckOrder(r, Order(qty: new[] { 5m, 4m })).Result);
        Assert.Equal("Pass", VerificationEngine.CheckOrder(r, Order(qty: new[] { 5m, 3m })).Result);
    }

    [Fact]
    public void RepeatRefuser_OverLimit_Fails() =>
        Assert.Equal("Fail", VerificationEngine.CheckOrder(Rule("RepeatRefuser", "{\"maxRefusals\":1}"), Order(refusals: 2)).Result);

    // ── combining ───────────────────────────────────────────────────────

    [Fact]
    public void Overall_FailBeatsFlagBeatsPass()
    {
        Assert.Equal("Failed", VerificationEngine.Overall(new[] { "Pass", "Flag", "Fail" }));
        Assert.Equal("Flagged", VerificationEngine.Overall(new[] { "Pass", "Error" }));
        Assert.Equal("Passed", VerificationEngine.Overall(new[] { "Pass" }));
    }

    [Fact]
    public void AutoRelease_NeedsEveryRulePassingAndOptedIn()
    {
        var pass = new RuleOutcome("Pass", "");
        Assert.True(VerificationEngine.AutoRelease(new[] { (Rule("SlipAmountMatch"), pass), (Rule("SlipDuplicate"), pass) }));
        Assert.False(VerificationEngine.AutoRelease(new[] { (Rule("SlipAmountMatch"), pass), (Rule("SlipDuplicate", auto: false), pass) }));
        Assert.False(VerificationEngine.AutoRelease(new[] { (Rule("SlipAmountMatch"), new RuleOutcome("Flag", "")) }));
        Assert.False(VerificationEngine.AutoRelease(Array.Empty<(RuleDef, RuleOutcome)>()));
    }

    [Fact]
    public void SlipStatus_DuplicateFirst()
    {
        var pass = new[] { (Rule("SlipAmountMatch"), new RuleOutcome("Pass", "")) };
        Assert.Equal("Duplicate", VerificationEngine.SlipMatchStatus(Slip(dup: true), pass));
        Assert.Equal("Unreadable", VerificationEngine.SlipMatchStatus(Slip(unreadable: true), pass));
        Assert.Equal("Matched", VerificationEngine.SlipMatchStatus(Slip(), pass));
    }

    [Fact]
    public void Effective_ShopBeatsOwnerBeatsTenant_CustomRulesKept()
    {
        var tenant = new RuleDef(Guid.NewGuid(), "HighValue", "t", null, null, "Flag", false, 90, null, null, 10);
        var owner = Rule("HighValue", "{\"thresholdBaht\":5}");
        var shop = Rule("HighValue", "{\"thresholdBaht\":9}", shop: Shop);
        var otherShop = Rule("HighValue", shop: Guid.NewGuid());
        var otherOwner = Rule("AddressComplete", owner: Guid.NewGuid());
        var c1 = Rule("Custom", priority: 200);
        var c2 = Rule("Custom", priority: 201);

        var eff = VerificationEngine.Effective(new[] { tenant, owner, shop, otherShop, otherOwner, c1, c2 }, Owner, Shop);

        Assert.Equal(new[] { shop.Id, c1.Id, c2.Id }, eff.Select(r => r.Id));
        Assert.Equal(owner.Id, VerificationEngine.Effective(new[] { tenant, owner }, Owner, Shop).Single().Id);
    }

    [Fact]
    public void Defaults_CoverEverySlipRuleWithAutoRelease()
    {
        var d = VerificationEngine.Defaults(Owner);
        Assert.All(VerificationEngine.SlipRuleTypes, t => Assert.True(d.Single(r => r.RuleType == t).OnPassAutoRelease));
        Assert.Equal("Reject", d.Single(r => r.RuleType == "SlipDuplicate").OnFail);
    }

    [Theory]
    [InlineData("สมชาย ใจดี", "สมชาย ใ***")]
    [InlineData("สมชาย", "สม***")]
    [InlineData(null, null)]
    public void MaskName_Cases(string? name, string? expected) => Assert.Equal(expected, VerificationEngine.MaskName(name));

    // ── AI value parsing ────────────────────────────────────────────────

    [Theory]
    [InlineData("1,250.50", 1250.50)]
    [InlineData("฿ 99", 99.0)]
    [InlineData("0", null)]
    [InlineData("abc", null)]
    [InlineData(null, null)]
    public void ParseAmount_Cases(string? s, double? expected) =>
        Assert.Equal(expected is null ? null : (decimal)expected.Value, ClaudeVerificationAi.ParseAmount(s));

    [Fact]
    public void ParseBangkokTime_ConvertsToUtc_AndBuddhistYear()
    {
        Assert.Equal(new DateTime(2026, 12, 10, 7, 5, 0), ClaudeVerificationAi.ParseBangkokTime("2026-12-10T14:05"));
        Assert.Equal(new DateTime(2026, 12, 10, 7, 5, 0), ClaudeVerificationAi.ParseBangkokTime("2569-12-10 14:05"));
        Assert.Null(ClaudeVerificationAi.ParseBangkokTime("10/12/2026"));
    }
}
