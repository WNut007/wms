using WMS.BLL.Services.Inventory;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Master;
using Xunit;

namespace WMS.UnitTests.Services.Inventory;

public class LotAttributeRulesTests
{
    private static LotAttributeFieldRow F(string key, string mode = "Optional", string type = "Text", string? pattern = null, int? max = null, string? list = null) =>
        new() { FieldKey = key, Label = key, Mode = mode, DataType = type, Pattern = pattern, MaxLength = max, ListValues = list };

    [Theory]
    [InlineData("2703-001", "YYMM-NNN", true)]
    [InlineData("BT-1000", "AA-NNNN", true)]
    [InlineData("12-ABCD", "AA-NNNN", false)]
    [InlineData("BT-100", "AA-NNNN", false)]
    [InlineData("A1b2", "####", true)]
    [InlineData("A1-2", "####", false)]
    public void MatchesPattern_Mask(string value, string pattern, bool ok) =>
        Assert.Equal(ok, LotAttributeRulesService.MatchesPattern(value, pattern));

    [Fact]
    public void Validate_RequiredAttr10_Missing()
    {
        var p = LotAttributeRulesService.Validate(new[] { F("Attr10", "Required") }, new LotAttributeValues());
        Assert.Single(p);
        Assert.Contains("required", p[0]);
    }

    [Fact]
    public void Validate_PatternMaxLengthList()
    {
        var fields = new[] { F("Attr01", pattern: "AA-NNNN"), F("Attr02", max: 3), F("Attr03", type: "List", list: "TH|CN") };
        var p = LotAttributeRulesService.Validate(fields, new LotAttributeValues(Attr01: "12-ABCD", Attr02: "ABCD", Attr03: "JP"));
        Assert.Equal(3, p.Count);
        Assert.Empty(LotAttributeRulesService.Validate(fields, new LotAttributeValues(Attr01: "BT-1000", Attr02: "ABC", Attr03: "th")));
    }

    [Fact]
    public void Validate_HiddenFieldsAreNotPassedIn_OptionalBlankIsFine() =>
        Assert.Empty(LotAttributeRulesService.Validate(new[] { F("Attr09"), F("ExpiryDate", type: "Date") }, new LotAttributeValues()));
}
