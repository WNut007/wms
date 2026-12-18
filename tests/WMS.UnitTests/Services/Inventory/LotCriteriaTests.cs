using WMS.BLL.Services.Inventory;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Master;
using Xunit;

namespace WMS.UnitTests.Services.Inventory;

// Order line lot criteria: cleaning, JSON round trip, SQL filter (whitelisted columns + parameters)
// and the order-grid checks against the lot template's OutboundMode.
public class LotCriteriaTests
{
    private static LotAttributeFieldRow F(string key, string outbound = "Optional", string type = "Text", string? pattern = null, string? list = null) =>
        new() { FieldKey = key, Label = key, OutboundMode = outbound, DataType = type, Pattern = pattern, ListValues = list };

    [Fact]
    public void Clean_DropsBlanksAndUnknownKeys_Trims()
    {
        var c = LotCriteria.Clean(new Dictionary<string, string?> { ["Attr01"] = " BT-1 ", ["Attr02"] = "  ", ["Evil]; DROP"] = "x" });
        Assert.Single(c);
        Assert.Equal("BT-1", c["Attr01"]);
    }

    [Fact]
    public void Json_RoundTrip_EmptyIsNull()
    {
        Assert.Null(LotCriteria.Normalize(new Dictionary<string, string?> { ["Attr01"] = "" }));
        var json = LotCriteria.Normalize(new Dictionary<string, string?> { ["Attr02"] = "F1", ["Attr01"] = "BT" });
        var back = LotCriteria.Parse(json);
        Assert.Equal("BT", back["Attr01"]);
        Assert.Equal("F1", back["Attr02"]);
        Assert.Empty(LotCriteria.Parse("not json"));
    }

    [Fact]
    public void ToSql_UsesParametersOnly()
    {
        var (sql, p) = LotCriteria.ToSql(new Dictionary<string, string> { ["Attr01"] = "x' OR 1=1 --", ["ExpiryDate"] = "2027-02-28" });
        Assert.DoesNotContain("OR 1=1", sql);
        Assert.Contains("lot.[Attr01] = @", sql);
        Assert.Contains("lot.[ExpiryDate] = @", sql);
        Assert.Equal(2, p.Count);
        Assert.Contains(p.Values, v => v is DateTime);
    }

    [Fact]
    public void ToSql_BadDate_MatchesNothing() =>
        Assert.Contains("1 = 0", LotCriteria.ToSql(new Dictionary<string, string> { ["ExpiryDate"] = "28/02/2027" }).Sql);

    [Fact]
    public void ValidateCriteria_RequiredOnlyOnConfirm()
    {
        var fields = new[] { F("Attr04", "Required", "List", list: "Ambient|Chill") };
        Assert.Empty(LotAttributeRulesService.ValidateCriteria(fields, new Dictionary<string, string>(), checkRequired: false));
        var p = LotAttributeRulesService.ValidateCriteria(fields, new Dictionary<string, string>(), checkRequired: true);
        Assert.Equal("Attr04", Assert.Single(p).Key);
    }

    [Fact]
    public void ValidateCriteria_PatternListAndHiddenField()
    {
        var fields = new[] { F("Attr01", pattern: "AA-NNNN"), F("Attr04", type: "List", list: "Ambient|Chill"), F("Attr05", "Hidden") };
        var p = LotAttributeRulesService.ValidateCriteria(fields,
            new Dictionary<string, string> { ["Attr01"] = "1234", ["Attr04"] = "Frozen", ["Attr05"] = "x" }, checkRequired: true);
        Assert.Equal(new[] { "Attr05", "Attr01", "Attr04" }, p.Select(x => x.Key).ToArray());
        Assert.Empty(LotAttributeRulesService.ValidateCriteria(fields,
            new Dictionary<string, string> { ["Attr01"] = "BT-1001", ["Attr04"] = "chill" }, checkRequired: true));
    }
}
