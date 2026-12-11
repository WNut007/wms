using WMS.BLL.Services.Oms.Stock;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms.Platforms;

public class StockSyncCalculatorTests
{
    private static readonly Guid Shop = Guid.NewGuid(), Other = Guid.NewGuid(), P = Guid.NewGuid(), P2 = Guid.NewGuid(), U = Guid.NewGuid();
    private static readonly StockSyncOwnerSettings Owner = new() { DefaultBufferQty = 2, DefaultBufferPct = 10 };

    [Fact]
    public void PickRule_MostSpecificWins()
    {
        var all = new StockBufferRuleRow(Guid.NewGuid(), null, null, 1, null);
        var shop = new StockBufferRuleRow(Guid.NewGuid(), Shop, null, 2, null);
        var product = new StockBufferRuleRow(Guid.NewGuid(), null, P, 3, null);
        var both = new StockBufferRuleRow(Guid.NewGuid(), Shop, P, 4, null);
        var rules = new[] { all, shop, product, both };
        Assert.Same(both, StockSyncCalculator.PickRule(rules, Shop, P));
        Assert.Same(product, StockSyncCalculator.PickRule(rules, Other, P));
        Assert.Same(shop, StockSyncCalculator.PickRule(rules, Shop, P2));
        Assert.Same(all, StockSyncCalculator.PickRule(rules, Other, P2));
        Assert.Null(StockSyncCalculator.PickRule(Array.Empty<StockBufferRuleRow>(), Shop, P));
    }

    [Theory]
    [InlineData(100, "Shared", null, 88)]       // 100 - 2 - 10%
    [InlineData(100, "Percentage", 50.0, 44)]
    [InlineData(-5, "Shared", null, 0)]
    [InlineData(2, "Shared", null, 0)]          // buffer eats it all
    public void ShopQuantity_OwnerDefaultsAndShopMode(decimal free, string mode, double? pct, decimal expected) =>
        Assert.Equal(expected, StockSyncCalculator.ShopQuantity(free, null, Owner, mode, (decimal?)pct, null, 0));

    [Fact]
    public void ShopQuantity_RuleReplacesDefaults_ProductAllocationOverridesShopMode_PreBlackoutExtra()
    {
        var rule = new StockBufferRuleRow(Guid.NewGuid(), Shop, P, 5, null);
        Assert.Equal(95, StockSyncCalculator.ShopQuantity(100, rule, Owner, "Shared", null, null, 0));
        Assert.Equal(20, StockSyncCalculator.ShopQuantity(100, rule, Owner, "Percentage", 50, new ShopStockAllocationRow(P, "Fixed", 20), 0));
        Assert.Equal(95, StockSyncCalculator.ShopQuantity(100, rule, Owner, "Shared", null, new ShopStockAllocationRow(P, "Fixed", 500), 0));
        Assert.Equal(85, StockSyncCalculator.ShopQuantity(100, rule, Owner, "Shared", null, null, 10));
    }

    [Fact]
    public void ItemQuantity_SingleDividesByPack_BundleTakesScarcestNonGift()
    {
        decimal Qty(Guid p, Guid u) => p == P ? 25 : 7;
        var single = new StockSyncItemRow { MappingType = "Single", ProductId = P, UomId = U, QuantityPerUnit = 6 };
        Assert.Equal(4, StockSyncCalculator.ItemQuantity(single, Array.Empty<BundleComponentRow>(), Qty));

        var bundle = new StockSyncItemRow { MappingType = "Bundle", MappingId = Guid.NewGuid() };
        var comps = new[]
        {
            new BundleComponentRow(bundle.MappingId.Value, P, U, 2, false),     // 12 bundles
            new BundleComponentRow(bundle.MappingId.Value, P2, U, 3, false),    // 2 bundles
            new BundleComponentRow(bundle.MappingId.Value, Guid.Empty, U, 100, true), // gift: ignored
        };
        Assert.Equal(2, StockSyncCalculator.ItemQuantity(bundle, comps, Qty));
        Assert.Equal(0, StockSyncCalculator.ItemQuantity(bundle, comps.Where(c => c.IsGift).ToArray(), Qty));
    }
}
