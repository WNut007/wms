using WMS.BLL.Services.Oms.Billing;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

public class BillingCalculatorTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTime May1 = new(2026, 5, 1), May31 = new(2026, 5, 31);
    private static long _ids;

    private static BillableActivityRow Act(string type, decimal qty = 1, DateTime? date = null, string? unit = null, decimal? pieces = null,
        int? lines = null, int? parcels = null, decimal? kg = null, decimal? vol = null, decimal? cod = null, string? province = null,
        decimal? cost = null, string? number = "SO-1") =>
        new(++_ids, Owner, null, type, date ?? new DateTime(2026, 5, 10), qty, unit, pieces, lines, parcels, kg, vol, null, cod, province, cost,
            "Test", number, false, null);

    private static RateCardSet Card(IEnumerable<RateCardLineRow> lines, IEnumerable<RateCardTierRow>? tiers = null,
        IEnumerable<SurchargeRuleRow>? rules = null, DateTime? from = null, DateTime? to = null, decimal? minimum = null,
        string status = "Active", string code = "STD", Guid? id = null)
    {
        var cardId = id ?? Guid.NewGuid();
        return new RateCardSet(new RateCardRow(cardId, Owner, code, code, from ?? new DateTime(2026, 1, 1), to, "THB", minimum, status, 0, 0),
            lines.Select(l => l with { RateCardId = cardId }).ToList(), (tiers ?? Array.Empty<RateCardTierRow>()).ToList(),
            (rules ?? Array.Empty<SurchargeRuleRow>()).Select(r => r with { RateCardId = cardId }).ToList());
    }

    private static RateCardLineRow Line(string type, string basis, decimal? price = null, string? tier = null, string? storage = null,
        decimal? markup = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), Guid.Empty, type, basis, price, tier, storage, markup, null, true);

    private static SurchargeRuleRow Rule(string measure, decimal amount, decimal? from = null, decimal? to = null, string amountType = "Fixed",
        string scope = "PerParcel", string weightBasis = "Actual", string? match = null, string? appliesTo = null) =>
        new(Guid.NewGuid(), Guid.Empty, measure, measure, appliesTo, measure, weightBasis, scope, from, to, match, amountType, amount, true);

    private static IReadOnlyList<ChargeLineDraft> Price(IEnumerable<BillableActivityRow> acts, params RateCardSet[] cards) =>
        BillingCalculator.Price(acts.ToList(), cards, May31, 0);

    [Fact]
    public void Bases_PerEach_PerOrder_PerParcel()
    {
        var card = Card(new[] { Line("PickPiece", "PerEach", 2.5m), Line("PickOrder", "PerOrder", 10), Line("Pack", "PerParcel", 7) });
        var lines = Price(new[] { Act("PickPiece", 4), Act("PickOrder", 1, pieces: 4), Act("Pack", 2, parcels: 2) }, card);
        Assert.Equal(new[] { 10m, 10m, 14m }, lines.Select(l => l.Amount));
        Assert.All(lines, l => Assert.Equal("Base", l.ChargeType));
        Assert.Contains("SO-1", lines[0].Description);
    }

    [Fact]
    public void TypeNotOnCard_OrNoCardInForce_NotCharged()
    {
        var card = Card(new[] { Line("PickOrder", "PerOrder", 10) }, from: new DateTime(2026, 5, 15));
        var lines = Price(new[] { Act("PickOrder", date: new DateTime(2026, 5, 14)), Act("PickOrder", date: new DateTime(2026, 5, 15)),
                                  Act("Receiving", 100) }, card);
        Assert.Single(lines);
    }

    [Fact]
    public void LatestCardInForceWins_DraftCardsIgnored()
    {
        var old = Card(new[] { Line("PickOrder", "PerOrder", 10) }, code: "OLD");
        var newer = Card(new[] { Line("PickOrder", "PerOrder", 12) }, from: new DateTime(2026, 5, 20), code: "NEW");
        var draft = Card(new[] { Line("PickOrder", "PerOrder", 99) }, from: new DateTime(2026, 5, 25), status: "Draft", code: "DRAFT");
        var lines = Price(new[] { Act("PickOrder", date: new DateTime(2026, 5, 19)), Act("PickOrder", date: new DateTime(2026, 5, 26)) },
            old, newer, draft);
        Assert.Equal(new[] { 10m, 12m }, lines.Select(l => l.Amount));
    }

    [Fact]
    public void Tiered_FlatPriceForBand_ByPiecesOrLines()
    {
        var lineId = Guid.NewGuid();
        var tiers = RateTierParser.Parse("1-2=25\n3-5=30\n6+=40", out var err)
            .Select(t => new RateCardTierRow(Guid.NewGuid(), lineId, t.RangeFrom, t.RangeTo, t.Price)).ToList();
        Assert.Null(err);
        var card = Card(new[] { Line("PickOrder", "PerOrderTiered", tier: "PiecesPerOrder", id: lineId) }, tiers);
        var lines = Price(new[] { Act("PickOrder", pieces: 1), Act("PickOrder", pieces: 2), Act("PickOrder", pieces: 3),
                                  Act("PickOrder", pieces: 5.5m), Act("PickOrder", pieces: 6), Act("PickOrder", pieces: 600),
                                  Act("PickOrder", pieces: 0.5m), Act("PickOrder") }, card);
        Assert.Equal(new[] { 25m, 25m, 30m, 30m, 40m, 40m }, lines.Select(l => l.Amount));   // 0.5 and no count: no band
        Assert.All(lines, l => Assert.NotNull(l.RateCardTierId));

        var byLines = Card(new[] { Line("PickOrder", "PerOrderTiered", tier: "LinesPerOrder", id: lineId) }, tiers);
        Assert.Equal(30m, Price(new[] { Act("PickOrder", pieces: 1, lines: 4) }, byLines).Single().Amount);
    }

    [Fact]
    public void Storage_PerDay_MatchesUnit()
    {
        var card = Card(new[] { Line("Storage", "PerDay", 3, storage: "Pallet") });
        var lines = Price(new[] { Act("Storage", 12, unit: "Location", number: null), Act("Storage", 4, unit: "Pallet", number: null) }, card);
        var l = Assert.Single(lines);
        Assert.Equal((4m, 12m), (l.Quantity, l.Amount));
        Assert.Contains("พาเลท", l.Description);
    }

    [Fact]
    public void PassThrough_CostPlusMarkup_SkipsUnknownCost()
    {
        var card = Card(new[] { Line("Shipping", "PassThrough", markup: 10) });
        var lines = Price(new[] { Act("Shipping", parcels: 1, cost: 45), Act("Shipping", parcels: 1) }, card);
        var l = Assert.Single(lines);
        Assert.Equal(("PassThrough", 49.5m), (l.ChargeType, l.Amount));
    }

    [Fact]
    public void Surcharges_Weight_Size_Cod_Province()
    {
        var card = Card(new[] { Line("Shipping", "PerParcel", 30) }, rules: new[]
        {
            Rule("ParcelWeightKg", 20, from: 5, to: 10),
            Rule("ParcelWeightKg", 50, from: 10, weightBasis: "Greater"),
            Rule("CodAmount", 3, from: 0.01m, amountType: "Percent"),
            Rule("Province", 15, match: "แม่ฮ่องสอน"),
        });
        var lines = Price(new[]
        {
            Act("Shipping", parcels: 1, kg: 4),                      // nothing extra
            Act("Shipping", parcels: 1, kg: 5),                      // 5 ≤ w < 10 → +20
            Act("Shipping", parcels: 1, kg: 3, vol: 12),             // greater of actual / volumetric = 12 → +50
            Act("Shipping", parcels: 1, kg: 1, cod: 1000),           // 3% of COD → +30
            Act("Shipping", parcels: 1, kg: 1, province: "จ.แม่ฮ่องสอน"),   // +15
        }, card);
        Assert.Equal(new[] { 30m, 30m, 20m, 30m, 50m, 30m, 30m, 30m, 15m }, lines.Select(l => l.Amount));
        Assert.Equal(4, lines.Count(l => l.ChargeType == "Surcharge"));
    }

    [Fact]
    public void Surcharge_OnlyOnItsActivityType_PercentOfBase()
    {
        var card = Card(new[] { Line("PickOrder", "PerOrder", 40), Line("Shipping", "PerParcel", 30) },
            rules: new[] { Rule("ParcelWeightKg", 10, from: 0, amountType: "Percent", appliesTo: "PickOrder") });
        var lines = Price(new[] { Act("PickOrder", kg: 2), Act("Shipping", parcels: 1, kg: 2) }, card);
        Assert.Equal(new[] { 40m, 4m, 30m }, lines.Select(l => l.Amount));
    }

    [Fact]
    public void MonthlyFee_And_MinimumTopUp_CountManual()
    {
        var card = Card(new[] { Line("PickOrder", "PerOrder", 10), Line("MonthlyFee", "Flat", 500) }, minimum: 1000);
        var lines = BillingCalculator.Price(new[] { Act("PickOrder"), Act("PickOrder") }, new[] { card }, May31, manualTotal: 100);
        Assert.Equal(new[] { 10m, 10m, 500m, 380m }, lines.Select(l => l.Amount));   // 20 + 500 + 100 manual + 380 = 1000
        Assert.Equal("MinimumTopUp", lines[^1].ChargeType);

        var over = BillingCalculator.Price(Enumerable.Range(0, 60).Select(_ => Act("PickOrder")).ToList(), new[] { card }, May31, 0);
        Assert.DoesNotContain(over, l => l.ChargeType == "MinimumTopUp");
    }

    [Fact]
    public void NoActivities_NoCard_NothingCharged()
    {
        Assert.Empty(BillingCalculator.Price(Array.Empty<BillableActivityRow>(), Array.Empty<RateCardSet>(), May31, 0));
        var minOnly = Card(Array.Empty<RateCardLineRow>(), minimum: 300);
        Assert.Equal(300m, Assert.Single(BillingCalculator.Price(Array.Empty<BillableActivityRow>(), new[] { minOnly }, May31, 0)).Amount);
    }

    [Theory]
    [InlineData("1-2=25\n2-4=30", "ทับกัน")]
    [InlineData("5+=10\n6-8=12", "ทับกัน")]
    [InlineData("abc", "รูปแบบ")]
    [InlineData("3-1=5", "ช่วง")]
    public void TierParser_RejectsBadInput(string text, string error)
    {
        RateTierParser.Parse(text, out var err);
        Assert.Contains(error, err);
    }

    [Fact]
    public void TierParser_RoundTrips()
    {
        var tiers = RateTierParser.Parse(" 6+ = 40 \n1-2=25\n3-5=30", out var err);
        Assert.Null(err);
        Assert.Equal(new decimal?[] { 3, 6, null }, tiers.Select(t => t.RangeTo));
        var rows = tiers.Select(t => new RateCardTierRow(Guid.NewGuid(), Guid.Empty, t.RangeFrom, t.RangeTo, t.Price));
        Assert.Equal("1-2=25\n3-5=30\n6+=40", RateTierParser.Format(rows));
    }

    [Fact]
    public void InvoiceGrouping_OneLinePerType_SurchargeByRule_ManualSeparate()
    {
        static ChargeLineRow C(long id, string chargeType, string? type, decimal qty, decimal price, string? surcharge = null,
            string desc = "x", long? act = 1) => new(id, act, chargeType, type, null, null, desc, qty, price, qty * price, surcharge);
        var lines = InvoiceGrouping.Group(new[]
        {
            C(1, "Base", "Shipping", 1, 30), C(2, "Base", "PickOrder", 1, 10), C(3, "Base", "PickOrder", 1, 12),
            C(4, "Surcharge", null, 1, 20, "น้ำหนักเกิน"), C(5, "Surcharge", null, 1, 20, "น้ำหนักเกิน"),
            C(6, "Manual", null, 2, 100, desc: "ค่าแรงนับสต็อก", act: null), C(7, "Manual", null, 1, -50, desc: "ส่วนลด", act: null),
            C(8, "MinimumTopUp", null, 1, 5, desc: "ขั้นต่ำ", act: null),
        });
        Assert.Equal(new[] { "ค่าหยิบสินค้า (ต่อออเดอร์)", "ค่าขนส่ง", "ค่าบริการเพิ่ม: น้ำหนักเกิน", "ค่าแรงนับสต็อก", "ส่วนลด", "ขั้นต่ำ" },
            lines.Select(l => l.Description));
        Assert.Null(lines[0].UnitPrice);                 // mixed prices
        Assert.Equal((2m, 22m), (lines[0].Quantity!.Value, lines[0].Amount));
        Assert.Equal(new long[] { 4, 5 }, lines[2].ChargeLineIds);
        Assert.Equal(247m, lines.Sum(l => l.Amount));
    }
}
