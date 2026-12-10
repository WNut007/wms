using WMS.BLL.Services.Oms;

namespace WMS.UnitTests.Services.Oms;

public class ImportValueParserTests
{
    [Theory]
    [InlineData("10/12/2026", 2026, 12, 10)]
    [InlineData("10/12/2569", 2026, 12, 10)]   // Buddhist era
    [InlineData("2026-12-10", 2026, 12, 10)]
    [InlineData("46366", 2026, 12, 10)]        // Excel serial
    [InlineData("1/2/2026 13:45", 2026, 2, 1)]
    public void TryDate_Accepts(string text, int y, int m, int d)
    {
        Assert.True(ImportValueParser.TryDate(text, out var v));
        Assert.Equal(new DateTime(y, m, d), v.Date);
    }

    [Theory]
    [InlineData("")]
    [InlineData("tomorrow")]
    [InlineData("31/02/2026")]
    [InlineData("10/12/1899")]
    public void TryDate_Rejects(string text) => Assert.False(ImportValueParser.TryDate(text, out _));

    [Theory]
    [InlineData("1,290.50", 1290.50)]
    [InlineData("฿99", 99)]
    [InlineData(" 3 ", 3)]
    public void TryDecimal_Accepts(string text, double expected)
    {
        Assert.True(ImportValueParser.TryDecimal(text, out var v));
        Assert.Equal((decimal)expected, v);
    }

    [Theory]
    [InlineData("", "Prepaid")]
    [InlineData("ชำระแล้ว", "Prepaid")]
    [InlineData("cod", "COD")]
    [InlineData("เก็บเงินปลายทาง", "COD")]
    [InlineData("โอน", "Transfer")]
    [InlineData("credit", null)]
    public void PaymentMethod_MapsThaiWords(string text, string? expected) =>
        Assert.Equal(expected, ImportValueParser.PaymentMethod(text));

    [Theory]
    [InlineData("812345678", "0812345678")]   // Excel dropped the leading zero
    [InlineData("0812345678.0", "0812345678")]
    [InlineData("02-123-4567", "02-123-4567")]
    [InlineData("", null)]
    public void Phone_RestoresLeadingZero(string text, string? expected) =>
        Assert.Equal(expected, ImportValueParser.Phone(text));

    [Fact]
    public void PostalCode_DropsExcelDecimal() => Assert.Equal("10100", ImportValueParser.PostalCode("10100.0"));

    [Fact]
    public void OrderDateToUtc_DateOnly_IsNoonBangkok()
    {
        var v = ImportValueParser.OrderDateToUtc(new DateTime(2026, 12, 1), new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 12, 1, 5, 0, 0), v);
        Assert.Equal(DateTimeKind.Utc, v.Kind);
    }

    [Fact]
    public void OrderDateToUtc_NeverAfterNow()
    {
        var now = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);   // 08:00 in Bangkok
        Assert.Equal(now, ImportValueParser.OrderDateToUtc(new DateTime(2026, 12, 10), now));
    }

    [Fact]
    public void ShipByToUtc_DateOnly_IsEndOfDayBangkok() =>
        Assert.Equal(new DateTime(2026, 12, 12, 16, 59, 0), ImportValueParser.ShipByToUtc(new DateTime(2026, 12, 12)));
}
