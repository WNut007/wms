using WMS.BLL.Services.Oms;

namespace WMS.UnitTests.Services.Oms;

public class OffPlatformOrderValidatorTests
{
    private static OffPlatformOrderRequest Valid() => new()
    {
        OwnerId = Guid.NewGuid(),
        OrderedAt = DateTime.UtcNow.AddHours(-1),
        RecipientName = "คุณสมชาย",
        RecipientPhone = "081-234-5678",
        PostalCode = "50200",
        AddressLine = "12/3 ถนนสุเทพ",
        Lines = { new OffPlatformOrderLineRequest { ProductCode = "SKU-1", Quantity = 2, UnitPrice = 100 } },
    };

    [Fact]
    public void ValidRequest_HasNoProblems() => Assert.Empty(OffPlatformOrderValidator.Validate(Valid()));

    [Theory]
    [InlineData("1012")]
    [InlineData("abcde")]
    [InlineData("102000")]
    public void PostalCode_MustBeFiveDigits(string postal)
    {
        var r = Valid();
        r.PostalCode = postal;
        var p = Assert.Single(OffPlatformOrderValidator.Validate(r));
        Assert.Equal("PostalCode", p.Field);
        Assert.False(p.IsWarning);
    }

    [Fact]
    public void MissingPhone_IsErrorOnForm_WarningOnImport()
    {
        var r = Valid();
        r.RecipientPhone = " ";
        Assert.False(Assert.Single(OffPlatformOrderValidator.Validate(r)).IsWarning);
        Assert.True(Assert.Single(OffPlatformOrderValidator.Validate(r, phoneRequired: false)).IsWarning);
    }

    [Fact]
    public void BadPhone_IsError()
    {
        var r = Valid();
        r.RecipientPhone = "12ab";
        Assert.Equal("RecipientPhone", Assert.Single(OffPlatformOrderValidator.Validate(r)).Field);
    }

    [Fact]
    public void NoLines_IsError()
    {
        var r = Valid();
        r.Lines.Clear();
        Assert.Equal("Lines", Assert.Single(OffPlatformOrderValidator.Validate(r)).Field);
    }

    [Fact]
    public void LineProblems_CarryTheLineIndex()
    {
        var r = Valid();
        r.Lines.Add(new OffPlatformOrderLineRequest { ProductCode = "SKU-2", Quantity = 0 });
        r.Lines.Add(new OffPlatformOrderLineRequest { ProductCode = "SKU-3", Quantity = 1, UnitPrice = 10, LineDiscount = 11 });
        var problems = OffPlatformOrderValidator.Validate(r);
        Assert.Contains(problems, p => p.Field == "Quantity" && p.LineIndex == 1);
        Assert.Contains(problems, p => p.Field == "LineDiscount" && p.LineIndex == 2);
    }

    [Fact]
    public void ShipByBeforeOrderDate_IsError()
    {
        var r = Valid();
        r.ShipByDeadline = r.OrderedAt.AddDays(-2);
        Assert.Equal("ShipByDeadline", Assert.Single(OffPlatformOrderValidator.Validate(r)).Field);
    }

    [Theory]
    [InlineData("Cash")]
    [InlineData("")]
    public void UnknownPaymentMethod_IsError(string pm)
    {
        var r = Valid();
        r.PaymentMethod = pm;
        Assert.Equal("PaymentMethod", Assert.Single(OffPlatformOrderValidator.Validate(r)).Field);
    }

    [Fact]
    public void Totals_CodCollectsNet_OthersCollectNothing()
    {
        var lines = new[] { (2m, 100m, 10m), (1m, 49.995m, 0m) };
        var cod = OffPlatformOrderValidator.Totals(lines, shippingFee: 40, orderDiscount: 20, "COD");
        Assert.Equal(240m, cod.Subtotal);   // 190 + 50.00 (rounded away from zero)
        Assert.Equal(260m, cod.Total);
        Assert.Equal(260m, cod.Cod);
        Assert.Equal(0m, OffPlatformOrderValidator.Totals(lines, 40, 20, "Prepaid").Cod);
    }

    [Fact]
    public void Totals_NeverNegative() =>
        Assert.Equal(0m, OffPlatformOrderValidator.Totals(new[] { (1m, 10m, 0m) }, 0, 50, "Prepaid").Total);
}
