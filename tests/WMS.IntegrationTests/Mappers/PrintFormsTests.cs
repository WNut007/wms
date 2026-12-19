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

    [Fact]
    public void NewDocs_HaveExpectedDefaults()
    {
        var m = PrintForms.Resolve(PrintForms.Manifest, null, null);
        Assert.Equal("a4", m.Paper);
        Assert.False(m.Compact);
        Assert.False(m.Show("stamp"));
        Assert.False(PrintForms.Manifest.PerOwner);

        var p = PrintForms.Resolve(PrintForms.PackList, null, null);
        Assert.Equal("a5p", p.Paper);
        Assert.True(p.Compact);
        Assert.True(PrintForms.PackList.PerOwner);
    }

    [Fact]
    public void AllDocs_HaveUniqueKeysAndPartKeys()
    {
        Assert.Equal(PrintForms.All.Count, PrintForms.All.Select(d => d.Key).Distinct().Count());
        foreach (var d in PrintForms.All)
        {
            Assert.Equal(d.Parts.Count, d.Parts.Select(x => x.Key).Distinct().Count());
            Assert.False((d.Part("title") ?? d.Part("tFull"))!.Toggle);   // taxdoc: one title per doc type
        }
    }

    [Theory]
    [InlineData(0, "ศูนย์บาทถ้วน")]
    [InlineData(1, "หนึ่งบาทถ้วน")]
    [InlineData(11, "สิบเอ็ดบาทถ้วน")]
    [InlineData(21, "ยี่สิบเอ็ดบาทถ้วน")]
    [InlineData(101, "หนึ่งร้อยเอ็ดบาทถ้วน")]
    [InlineData(0.5, "ห้าสิบสตางค์")]
    [InlineData(16638.50, "หนึ่งหมื่นหกพันหกร้อยสามสิบแปดบาทห้าสิบสตางค์")]
    [InlineData(1000001, "หนึ่งล้านเอ็ดบาทถ้วน")]
    [InlineData(21000000, "ยี่สิบเอ็ดล้านบาทถ้วน")]
    public void BahtText_ThaiWords(decimal v, string expected) => Assert.Equal(expected, BahtText.Of(v));

    [Fact]
    public void OmsDocs_FinancialKeysOnlyTaxDocPerOwner()
    {
        Assert.False(PrintForms.Invoice.PerOwner);
        Assert.False(PrintForms.CreditNote.PerOwner);
        Assert.False(PrintForms.CodPayout.PerOwner);
        Assert.True(PrintForms.TaxDoc.PerOwner);
        Assert.All(new[] { "tReceipt", "tAbbr", "tFull", "tCn" }, k => Assert.NotNull(PrintForms.TaxDoc.Part(k)));
    }
}
