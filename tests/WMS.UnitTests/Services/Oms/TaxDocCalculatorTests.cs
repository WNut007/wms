using WMS.BLL.Services.Oms.TaxDocs;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

public class TaxDocCalculatorTests
{
    private static DocOrder Order(decimal shipping = 0, decimal sellerDisc = 0, decimal voucher = 0, params DocOrderLine[] lines) =>
        new(new DocOrderHeader(Guid.NewGuid(), Guid.NewGuid(), "SO1", "SO1", "Shipped", DateTime.UtcNow, "THB",
            shipping, sellerDisc, voucher, 0, "A", null, null, null, null, null, null, null), lines);

    [Fact]
    public void VatIncluded_SplitsSevenOver107()
    {
        var t = TaxDocCalculator.Compute(Order(0, 0, 0, new DocOrderLine(1, "A", "Item", 1, 107m, 0)), true, true);
        Assert.Equal(107m, t.GrandTotal);
        Assert.Equal(7m, t.VatAmount);
        Assert.Equal(100m, t.SubTotal);
        Assert.Equal(7m, t.VatRate);
    }

    [Fact]
    public void VatExcluded_AddsSevenPercent()
    {
        var t = TaxDocCalculator.Compute(Order(0, 0, 0, new DocOrderLine(1, "A", "Item", 2, 50m, 0)), true, false);
        Assert.Equal(100m, t.SubTotal);
        Assert.Equal(7m, t.VatAmount);
        Assert.Equal(107m, t.GrandTotal);
    }

    [Fact]
    public void NotVatRegistered_NoVat()
    {
        var t = TaxDocCalculator.Compute(Order(0, 0, 0, new DocOrderLine(1, "A", "Item", 1, 99m, 0)), false, true);
        Assert.Equal(0m, t.VatAmount);
        Assert.Equal(0m, t.VatRate);
        Assert.Equal(99m, t.GrandTotal);
    }

    [Fact]
    public void ShippingAndDiscounts_AndZeroQtyLinesDropped()
    {
        var t = TaxDocCalculator.Compute(Order(40m, 10m, 5m,
            new DocOrderLine(1, "A", "Item A", 2, 100m, 20m),
            new DocOrderLine(2, "B", "Cancelled", 0, 500m, 0)), true, true);
        Assert.Single(t.Lines);
        Assert.Equal(180m, t.Lines[0].Amount);
        Assert.Equal(205m, t.GrandTotal);   // 180 + 40 − 10 − 5
        Assert.Equal(15m, t.Discount);
        Assert.Equal(13.41m, t.VatAmount);  // 205 × 7/107 = 13.411…
        Assert.Equal(191.59m, t.SubTotal);
    }

    [Theory]
    [InlineData("0105536000313", true)]   // valid check digit
    [InlineData("0105536000315", false)]
    [InlineData("1234567890123", false)]
    [InlineData("12345", false)]
    [InlineData(null, false)]
    public void TaxIdChecksum(string? id, bool ok) => Assert.Equal(ok, TaxDocCalculator.IsValidTaxId(id));

    [Fact]
    public void Prefixes_AndPeriod()
    {
        Assert.Equal("ABB", TaxDocCalculator.Prefix("AbbreviatedTaxInvoice"));
        Assert.Equal("IV", TaxDocCalculator.Prefix("FullTaxInvoice"));
        Assert.Equal("CN", TaxDocCalculator.Prefix("CreditNote"));
        Assert.Equal("RE", TaxDocCalculator.Prefix("Receipt"));
        // 31 Dec 20:00 UTC is already 1 Jan in Bangkok.
        var bkk = TaxDocCalculator.BangkokDate(new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc));
        Assert.Equal("202701", TaxDocCalculator.PeriodKey(bkk));
    }

    [Theory]
    [InlineData(null, "00000")]
    [InlineData("1", "00001")]
    [InlineData(" 00002 ", "00002")]
    public void BranchNormalized(string? input, string expected) => Assert.Equal(expected, TaxDocCalculator.NormalizeBranch(input));
}
