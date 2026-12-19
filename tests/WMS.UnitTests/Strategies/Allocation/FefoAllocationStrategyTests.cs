using WMS.BLL.Services.Inventory;
using WMS.BLL.Strategies.Allocation;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Master;
using WMS.Domain.Entities.Inventory;

namespace WMS.UnitTests.Strategies.Allocation;

public class FefoAllocationStrategyTests
{
    private static Stock S(decimal onHand, Guid? lot, int ageDays = 0) => new()
    {
        Id = Guid.NewGuid(), LotId = lot, QuantityOnHand = onHand,
        CreatedAt = DateTime.UtcNow.AddDays(-ageDays),
    };

    [Fact]
    public void EarliestExpiryFirst_NoExpiryLast_ThenFifo()
    {
        Guid l1 = Guid.NewGuid(), l2 = Guid.NewGuid();
        var noLotOld = S(5, null, ageDays: 100);
        var late = S(5, l1, ageDays: 50);
        var early = S(5, l2, ageDays: 1);
        var lots = new Dictionary<Guid, LotDates>
        {
            [l1] = new(new DateOnly(2027, 12, 1), null, null),
            [l2] = new(new DateOnly(2027, 3, 1), null, null),
        };

        var d = new FefoAllocationStrategy().Allocate(new AllocationContext(
            Guid.NewGuid(), 12m, new[] { noLotOld, late, early }, lots));

        Assert.Equal(new[] { early.Id, late.Id, noLotOld.Id }, d.Picks.Select(p => p.StockId));
        Assert.Equal(new[] { 5m, 5m, 2m }, d.Picks.Select(p => p.Quantity));
        Assert.Equal(0m, d.Shortfall);
    }

    [Fact]
    public void Shortfall_WhenNotEnough_AndSkipsFullyAllocatedRows()
    {
        var a = S(5, null); a.QuantityAllocated = 5;
        var b = S(3, null);
        var d = new FefoAllocationStrategy().Allocate(new AllocationContext(Guid.NewGuid(), 10m, new[] { a, b }));
        Assert.Single(d.Picks);
        Assert.Equal(7m, d.Shortfall);
    }

    [Fact]
    public void Resolver_FindsFefoByName()
    {
        var r = new AllocationStrategyResolver(new IAllocationStrategy[] { new FifoAllocationStrategy(), new FefoAllocationStrategy() });
        Assert.Equal("FEFO", r.Resolve("fefo").Name);
        Assert.True(r.Resolve("FEFO").NeedsLotDates);
        Assert.False(r.Resolve(null).NeedsLotDates);
    }
}

public class InventoryPolicyMergeTests
{
    [Fact]
    public void MostSpecificRowWins_PerField()
    {
        Guid owner = Guid.NewGuid(), product = Guid.NewGuid(), tpl = Guid.NewGuid();
        var rows = new[]
        {
            new InventoryPolicyRow { AllocationStrategy = "FIFO", MinRemainingShelfLifeDays = 0, IsActive = true },
            new InventoryPolicyRow { OwnerId = owner, AllocationStrategy = "FEFO", MinRemainingShelfLifeDays = 30, IsActive = true },
            new InventoryPolicyRow { ProductId = product, LotAttributeTemplateId = tpl, IsActive = true },
            new InventoryPolicyRow { OwnerId = owner, ProductId = product, MinRemainingShelfLifeDays = 90, IsActive = true },
        };
        var p = EffectiveInventoryPolicy.Merge(rows);
        Assert.Equal("FEFO", p.AllocationStrategy);       // owner (product rows don't set it)
        Assert.Equal(90, p.MinRemainingShelfLifeDays);     // owner+product
        Assert.Equal(tpl, p.LotAttributeTemplateId);        // product
    }

    [Fact]
    public void InactiveRowsIgnored_DefaultsWhenEmpty()
    {
        var p = EffectiveInventoryPolicy.Merge(new[]
        {
            new InventoryPolicyRow { OwnerId = Guid.NewGuid(), AllocationStrategy = "FEFO", IsActive = false },
        });
        Assert.Equal("FIFO", p.AllocationStrategy);
        Assert.Equal(0, p.MinRemainingShelfLifeDays);
        Assert.Null(p.LotAttributeTemplateId);
    }
}

public class LotAttributeValidationTests
{
    private static LotAttributeFieldRow F(string key, string mode, string type = "Text", string? list = null) =>
        new() { FieldKey = key, Label = key, Mode = mode, DataType = type, ListValues = list };

    [Fact]
    public void RequiredMissing_WrongTypes_AndExpiryBeforeMfg_AreReported()
    {
        var fields = new[]
        {
            F("ExpiryDate", "Required", "Date"),
            F("Attr01", "Optional", "Number"),
            F("Attr02", "Optional", "List", "A|B"),
            F("SupplierLotNumber", "Required"),
        };
        var problems = LotAttributeRulesService.Validate(fields, new LotAttributeValues(
            ExpiryDate: new DateOnly(2026, 1, 1), ManufactureDate: new DateOnly(2026, 6, 1),
            Attr01: "abc", Attr02: "C"));
        Assert.Contains(problems, p => p.Contains("SupplierLotNumber is required"));
        Assert.Contains(problems, p => p.Contains("Attr01 must be a number"));
        Assert.Contains(problems, p => p.Contains("Attr02 must be one of"));
        Assert.Contains(problems, p => p.Contains("Expiry date cannot be before"));
    }

    [Fact]
    public void ValidValues_NoProblems()
    {
        var fields = new[] { F("ExpiryDate", "Required", "Date"), F("Attr02", "Optional", "List", "A|B") };
        Assert.Empty(LotAttributeRulesService.Validate(fields,
            new LotAttributeValues(ExpiryDate: new DateOnly(2027, 1, 1), Attr02: "b")));
    }
}
