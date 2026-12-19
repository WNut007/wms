using WMS.BLL.Services.Layout;
using Xunit;

namespace WMS.UnitTests.Services.Layout;

public class RackRunGeneratorTests
{
    private static RackRunSpec Spec(int dir = 0, int racks = 2, int levels = 3, int pos = 2, int step = 1,
        string pattern = "{AA}-{RR}-{LL}-{PP}", string aisle = "3") =>
        new(aisle, 10m, 5m, dir, 11, step, racks, 2.7m, 1.1m, levels, 1.5m, 0m, pos, pattern);

    [Fact]
    public void Code_PadsEachTokenToItsLength() =>
        Assert.Equal("03-12-04-02", RackRunGenerator.Code("{AA}-{RR}-{LL}-{PP}", "3", 12, 4, 2));

    [Fact]
    public void Code_ThreePartPattern() =>
        Assert.Equal("12-04-02", RackRunGenerator.Code("{RR}-{LL}-{PP}", "3", 12, 4, 2));

    [Fact]
    public void Code_AlphaAisleKeptUppercase() =>
        Assert.Equal("A-012-1", RackRunGenerator.Code("{A}-{RRR}-{L}", "a", 12, 1, 1));

    [Fact]
    public void Generate_CountIsRacksTimesLevelsTimesPositions()
    {
        var slots = RackRunGenerator.Generate(Spec());
        Assert.Equal(2 * 3 * 2, slots.Count);
        Assert.Equal(slots.Count, slots.Select(s => s.Code).Distinct().Count());
        Assert.Contains(slots, s => s.Code == "03-12-03-02");
    }

    [Fact]
    public void Generate_RackStepTwoGivesOddNumbers()
    {
        var racks = RackRunGenerator.Generate(Spec(step: 2, racks: 3)).Select(s => s.Rack).Distinct();
        Assert.Equal(new[] { 11, 13, 15 }, racks);
    }

    [Fact]
    public void Generate_NorthRun_GrowsAlongYAndSitsRightOfLine()
    {
        var s = RackRunGenerator.Generate(Spec(dir: 0)).First(x => x.Rack == 12 && x.Position == 1 && x.Level == 2);
        // along = 1*2.7 + 0.5*1.35 = 3.375 ; right of north = +X by depth/2
        Assert.Equal(10.55m, s.X);
        Assert.Equal(8.375m, s.Y);
        Assert.Equal(1.5m, s.Z);
        Assert.Equal(135m, s.LengthCm);
        Assert.Equal(110m, s.WidthCm);
        Assert.Equal(150m, s.HeightCm);
    }

    [Fact]
    public void Generate_EastRun_GrowsAlongX()
    {
        var s = RackRunGenerator.Generate(Spec(dir: 90)).First(x => x.Rack == 11 && x.Position == 1);
        Assert.Equal(10.675m, s.X);
        Assert.Equal(4.45m, s.Y);
        Assert.Equal(90, s.Rotation);
    }

    [Theory]
    [InlineData(45, 2, 3, 2, 1, "{AA}-{RR}-{LL}-{PP}")]
    [InlineData(0, 0, 3, 2, 1, "{AA}-{RR}-{LL}-{PP}")]
    [InlineData(0, 2, 3, 2, 3, "{AA}-{RR}-{LL}-{PP}")]
    [InlineData(0, 2, 3, 2, 1, "{AA}-{RR}-{LL}")]
    [InlineData(0, 200, 3, 2, 1, "{AA}-{RR}-{LL}-{PP}")]
    public void Validate_RejectsBadInput(int dir, int racks, int levels, int pos, int step, string pattern)
    {
        Assert.NotEmpty(RackRunGenerator.Validate(Spec(dir, racks, levels, pos, step, pattern)));
        Assert.Throws<ArgumentException>(() => RackRunGenerator.Generate(Spec(dir, racks, levels, pos, step, pattern)));
    }
}
