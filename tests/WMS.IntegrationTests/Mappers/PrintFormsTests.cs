using WMS.Web.Services.Printing;
using Xunit;

namespace WMS.IntegrationTests.Mappers;

// Shared print form template: layering (owner -> standard -> default), whitelisting, stored JSON.
public sealed class PrintFormsTests
{
    [Fact]
    public void Resolve_NoSettings_UsesDocumentDefaults()
    {
        var f = PrintForms.Resolve(PrintForms.Pick, null, null);
        Assert.Equal("a5l", f.Paper);
        Assert.True(f.Compact);
        Assert.Equal("ใบหยิบสินค้า", f.Cap("title"));
        Assert.False(f.Show("strategy"));
        Assert.Equal("default", f.Source);
    }

    [Fact]
    public void Resolve_OwnerWinsOverStandard()
    {
        var std = """{"paper":"a4","captions":{"title":"ใบเบิก"},"show":{"qr":false}}""";
        var own = """{"paper":"a5p"}""";
        var f = PrintForms.Resolve(PrintForms.Pick, std, own);
        Assert.Equal("a5p", f.Paper);
        Assert.Equal("ใบเบิก", f.Cap("title"));
        Assert.False(f.Show("qr"));
        Assert.Equal("owner", f.Source);
    }

    [Fact]
    public void Resolve_DropsUnknownKeysAndValues()
    {
        var json = """{"paper":"letter","density":"tiny","show":{"hack":true,"title":false},"captions":{"evil":"x"}}""";
        var f = PrintForms.Resolve(PrintForms.Grn, json, null);
        Assert.Equal("a4", f.Paper);
        Assert.Equal("full", f.Density);
        Assert.True(f.Show("title"));          // title has no toggle: always shown
        Assert.Equal("evil", f.Cap("evil"));   // unknown key: nothing stored, falls back to the key
    }

    [Fact]
    public void Resolve_BadJson_IsIgnored()
    {
        var f = PrintForms.Resolve(PrintForms.Grn, "{not json", null);
        Assert.Equal("a4", f.Paper);
    }

    [Fact]
    public void ToJson_StoresOnlyDifferencesAndTrimsCaptions()
    {
        var s = new PrintSettings
        {
            Paper = "a4l", Density = "compact",
            Show = new() { ["qr"] = true, ["picked"] = false },
            Captions = new() { ["title"] = "  ใบเบิกสินค้า  ", ["subtitle"] = "", ["sPicker"] = new string('ก', 80) },
        };
        var json = PrintForms.ToJson(PrintForms.Pick, s);
        var back = PrintForms.Resolve(PrintForms.Pick, json, null);
        Assert.Equal("a4l", back.Paper);
        Assert.False(back.Show("picked"));
        Assert.True(back.Show("qr"));
        Assert.Equal("ใบเบิกสินค้า", back.Cap("title"));
        Assert.Equal("PICK LIST", back.Cap("subtitle"));
        Assert.Equal(60, back.Cap("sPicker").Length);
        Assert.DoesNotContain("\"qr\"", json);   // same as default -> not stored
    }

    [Theory]
    [InlineData("a4", "A4 portrait", "")]
    [InlineData("a4l", "A4 landscape", "a4l")]
    [InlineData("a5l", "A5 landscape", "a5")]
    [InlineData("a5p", "A5 portrait", "a5p")]
    public void Paper_MapsToPageSizeAndClass(string paper, string size, string cls)
    {
        var f = PrintForms.Resolve(PrintForms.Grn, "{\"paper\":\"" + paper + "\"}", null);
        Assert.Equal(size, f.PageSize);
        Assert.Equal(cls, f.PaperClass);
    }
}
