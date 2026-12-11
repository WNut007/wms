using WMS.BLL.Services.Oms;

namespace WMS.UnitTests.Services.Oms;

public class OrderRoutingPlannerTests
{
    private static readonly Guid W1 = Guid.NewGuid(), W2 = Guid.NewGuid();
    private static readonly Guid P1 = Guid.NewGuid(), P2 = Guid.NewGuid(), Ea = Guid.NewGuid();
    private static readonly Guid L1 = Guid.NewGuid(), L2 = Guid.NewGuid();

    private static RoutingLine Line(Guid lineId, Guid product, decimal qty, string code = "SKU") =>
        new(lineId, product, Ea, code, qty, null);

    private static Dictionary<WarehouseStockKey, decimal> Stock(params (Guid Wh, Guid P, decimal Q)[] rows) =>
        rows.ToDictionary(r => new WarehouseStockKey(r.Wh, r.P, Ea), r => r.Q);

    [Fact]
    public void FirstWarehouseThatCoversEverything_Wins()
    {
        var plan = OrderRoutingPlanner.Plan(
            new[] { Line(L1, P1, 2), Line(L2, P2, 1) },
            new[] { W1, W2 },
            Stock((W1, P1, 5), (W2, P1, 5), (W2, P2, 5)),
            OrderRoutingPlanner.HoldForDecision, splitAllowed: true);

        Assert.False(plan.IsHold);
        var part = Assert.Single(plan.Parts);
        Assert.Equal(W2, part.WarehouseId);
        Assert.Equal("SingleWarehouse", plan.Strategy);
    }

    [Fact]
    public void PriorityOrder_IsRespected()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 1) }, new[] { W2, W1 },
            Stock((W1, P1, 5), (W2, P1, 5)), OrderRoutingPlanner.AutoSplit, true);
        Assert.Equal(W2, Assert.Single(plan.Parts).WarehouseId);
    }

    [Fact]
    public void SameProductOnTwoLines_IsCheckedAsATotal()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 3), Line(L2, P1, 3) }, new[] { W1 },
            Stock((W1, P1, 5)), OrderRoutingPlanner.AutoSplit, true);
        Assert.True(plan.IsHold);
        Assert.Equal("InsufficientStock", plan.HoldReason);
    }

    [Fact]
    public void NotEnoughAnywhere_HoldsWithShortfall()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 10, "A-1") }, new[] { W1, W2 },
            Stock((W1, P1, 3), (W2, P1, 4)), OrderRoutingPlanner.AutoSplit, true);
        Assert.Equal("InsufficientStock", plan.HoldReason);
        Assert.Contains("A-1 ขาด 3", plan.HoldDetail);
    }

    [Fact]
    public void SplitPossible_HoldForDecision_Holds()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 2), Line(L2, P2, 2) }, new[] { W1, W2 },
            Stock((W1, P1, 2), (W2, P2, 2)), OrderRoutingPlanner.HoldForDecision, true);
        Assert.Equal("AwaitingSplitDecision", plan.HoldReason);
    }

    [Fact]
    public void SplitPossible_ShopRefusesSplit_Holds()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 2), Line(L2, P2, 2) }, new[] { W1, W2 },
            Stock((W1, P1, 2), (W2, P2, 2)), OrderRoutingPlanner.AutoSplit, splitAllowed: false);
        Assert.Equal("SplitNotAllowed", plan.HoldReason);
    }

    [Fact]
    public void AutoSplit_FillsByPriority_AndSplitsALineByQuantity()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 5), Line(L2, P2, 1) }, new[] { W1, W2 },
            Stock((W1, P1, 3), (W2, P1, 4), (W2, P2, 1)), OrderRoutingPlanner.AutoSplit, true);

        Assert.False(plan.IsHold);
        Assert.Equal("AutoSplit", plan.Strategy);
        Assert.Equal(2, plan.Parts.Count);
        var first = plan.Parts[0];
        Assert.Equal(W1, first.WarehouseId);
        Assert.Equal(3, Assert.Single(first.Lines).Quantity);
        var second = plan.Parts[1];
        Assert.Equal(W2, second.WarehouseId);
        Assert.Equal(2, second.Lines.Single(l => l.ProductId == P1).Quantity);
        Assert.Equal(1, second.Lines.Single(l => l.ProductId == P2).Quantity);
        Assert.Equal(6, plan.Parts.SelectMany(p => p.Lines).Sum(l => l.Quantity));
    }

    [Fact]
    public void NoWarehouses_Holds()
    {
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 1) }, Array.Empty<Guid>(),
            Stock(), OrderRoutingPlanner.AutoSplit, true);
        Assert.Equal("InsufficientStock", plan.HoldReason);
    }

    [Fact]
    public void NegativeFreeStock_CountsAsZero()
    {
        // Free stock can go below zero when OMS demand exceeds what is on hand.
        var plan = OrderRoutingPlanner.Plan(new[] { Line(L1, P1, 1) }, new[] { W1, W2 },
            Stock((W1, P1, -2), (W2, P1, 1)), OrderRoutingPlanner.AutoSplit, true);
        Assert.Equal(W2, Assert.Single(plan.Parts).WarehouseId);
    }
}
