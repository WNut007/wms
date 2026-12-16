using WMS.BLL.Strategies.Outbound;
using WMS.DAL.Repositories.Outbound.Docs;
using Xunit;

namespace WMS.UnitTests.Strategies.Outbound;

public class WaveBuilderTests
{
    private static int _n;
    private static WaveCandidate O(decimal qty, string? carrier = "Flash", int lines = 1, string? zones = "A", int shipMin = 0) => new()
    {
        Id = Guid.NewGuid(), SoNumber = $"SO-{++_n:0000}", Qty = qty, Lines = lines, Carrier = carrier, Zones = zones,
        ShipBy = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc).AddMinutes(shipMin),
    };

    private static ResolvedStrategy<PickStrategySettings> S(Action<PickStrategySettings>? f = null)
    {
        var s = new PickStrategySettings(); f?.Invoke(s);
        return new ResolvedStrategy<PickStrategySettings>(null, "T", "T", s);
    }

    [Fact]
    public void Single_OneOrderPerJob()
    {
        var plans = WaveBuilder.Build(new[] { O(1), O(2), O(3) }, S(s => s.Method = "single"));
        Assert.Equal(3, plans.Count);
        Assert.All(plans, p => Assert.Single(p.Orders));
    }

    [Fact]
    public void Batch_RespectsMaxOrders()
    {
        var plans = WaveBuilder.Build(Enumerable.Range(0, 25).Select(_ => O(1)), S(s => { s.MaxOrders = 12; s.MaxQty = 0; s.MaxLines = 0; }));
        Assert.Equal(new[] { 12, 12, 1 }, plans.Select(p => p.Orders.Count));
    }

    [Fact]
    public void Batch_BigOrderDoesNotSplitSmallOnes()
    {
        // first fit: 5 + [70 alone] + 5 + 5 -> small ones share one job
        var plans = WaveBuilder.Build(new[] { O(5), O(70), O(5), O(5) }, S(s => { s.MaxQty = 60; s.ByCarrier = false; }));
        Assert.Equal(2, plans.Count);
        Assert.Equal(3, plans[0].Orders.Count);
        Assert.Single(plans[1].Orders);
    }

    [Fact]
    public void Batch_SplitsByCarrier()
    {
        var plans = WaveBuilder.Build(new[] { O(1, "Flash"), O(1, "Kerry"), O(1, "Flash") }, S(s => s.ByCarrier = true));
        Assert.Equal(2, plans.Count);
        Assert.Contains(plans, p => p.Carrier == "Flash" && p.Orders.Count == 2);
    }

    [Fact]
    public void Zone_SplitsByZoneSet()
    {
        var plans = WaveBuilder.Build(new[] { O(1, zones: "A"), O(1, zones: "B"), O(1, zones: "A") }, S(s => { s.Method = "zone"; s.ByCarrier = false; }));
        Assert.Equal(2, plans.Count);
        Assert.All(plans, p => Assert.Equal("zone", p.Method));
    }

    [Fact]
    public void Window_KeepsShipByTogether()
    {
        var plans = WaveBuilder.Build(new[] { O(1, shipMin: 0), O(1, shipMin: 20), O(1, shipMin: 200) }, S(s => { s.Window = 60; s.ByCarrier = false; }));
        Assert.Equal(2, plans.Count);
    }

    [Fact]
    public void Auto_SmallBatched_BigSingle()
    {
        var plans = WaveBuilder.Build(new[] { O(1), O(2), O(10) }, S(s => { s.Method = "auto"; s.SmallMax = 3; s.ByCarrier = false; }));
        Assert.Contains(plans, p => p.Method == "batch" && p.Orders.Count == 2);
        Assert.Contains(plans, p => p.Method == "single" && p.Orders[0].Qty == 10);
    }

    private static WaveLineRow L(string loc, int? seq, string zone = "A", string aisle = "01", int bay = 1) => new()
    {
        LocationCode = loc, PickSequence = seq, ZoneCode = zone, Aisle = aisle, Bay = bay, ProductCode = "P",
    };

    [Fact]
    public void Route_Sequence_UsesPickSequenceThenCode()
    {
        var r = WaveBuilder.Route(new[] { L("01-03", null), L("01-02", 5), L("01-01", 9) }, "sequence").Select(x => x.LocationCode).ToList();
        Assert.Equal(new[] { "01-02", "01-01", "01-03" }, r);
    }
}

public class StrategyMatcherTests
{
    private static StrategyBinding B(string code, Guid? owner = null, Guid? channel = null, Guid? product = null, Guid? cat = null, bool active = true) =>
        new() { StrategyId = Guid.NewGuid(), Code = code, IsActive = active, OwnerId = owner, ChannelId = channel, ProductId = product, CategoryId = cat };

    [Fact]
    public void MostSpecificWins()
    {
        Guid o = Guid.NewGuid(), c = Guid.NewGuid(), p = Guid.NewGuid();
        var all = new[] { B("DEF"), B("OWN", owner: o), B("OC", owner: o, channel: c), B("PROD", product: p) };
        Assert.Equal("PROD", StrategyMatcher.Best(all, o, c, p, null)!.Code);
        Assert.Equal("OC", StrategyMatcher.Best(all, o, c, Guid.NewGuid(), null)!.Code);
        Assert.Equal("OWN", StrategyMatcher.Best(all, o, Guid.NewGuid(), null, null)!.Code);
        Assert.Equal("DEF", StrategyMatcher.Best(all, Guid.NewGuid(), null, null, null)!.Code);
    }

    [Fact]
    public void InactiveIsSkipped_AndStorerBeatsChannel()
    {
        Guid o = Guid.NewGuid(), c = Guid.NewGuid();
        var all = new[] { B("DEF"), B("OWN", owner: o), B("CH", channel: c), B("OFF", owner: o, channel: c, active: false) };
        Assert.Equal("OWN", StrategyMatcher.Best(all, o, c, null, null)!.Code);
    }
}
