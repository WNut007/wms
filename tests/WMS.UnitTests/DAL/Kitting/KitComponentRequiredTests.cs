using WMS.DAL.Repositories.Inventory.Kitting;
using Xunit;

namespace WMS.UnitTests.DAL.Kitting;

// Reservation per kitting work-order line = BOM qty x planned kits + the BOM scrap allowance (whole units stay whole).
public class KitComponentRequiredTests
{
    [Theory]
    [InlineData(2, 0, 5, 10)]          // no allowance
    [InlineData(1, 10, 5, 6)]          // 5.5 pieces -> 6 (never reserve half a bag)
    [InlineData(1, 2, 100, 102)]       // 102 exactly
    [InlineData(0.012, 10, 10, 0.132)] // fractional part (ribbon) keeps 4 decimals
    public void Required_AddsScrapAllowance(decimal per, decimal scrapPct, decimal planned, decimal expected) =>
        Assert.Equal(expected, KitComponent.Required(per, scrapPct, planned));
}
