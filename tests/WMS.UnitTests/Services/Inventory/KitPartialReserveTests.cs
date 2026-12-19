using WMS.BLL.Services.Inventory;
using WMS.DAL.Repositories.Inventory.Kitting;
using Xunit;

namespace WMS.UnitTests.Services.Inventory;

// Kitting v2 partial reservation: reservations are whole kits (line RequiredQty scaled to K kits, scrap allowance kept).
public class KitPartialReserveTests
{
    private static KitWoWork Wo(decimal planned, params (decimal per, decimal required, decimal allocated)[] lines)
    {
        var wo = new KitWoWork { WoType = "Assemble", PlannedQty = planned };
        var no = 0;
        foreach (var (per, req, alloc) in lines)
            wo.Lines.Add(new KitWoLineWork { Id = Guid.NewGuid(), LineNo = ++no, ProductId = Guid.NewGuid(), QtyPerKit = per, RequiredQty = req, AllocatedQty = alloc });
        return wo;
    }

    [Fact]
    public void Target_FullPlan_IsRequiredQty()
    {
        var wo = Wo(40, (2, 81, 0));
        Assert.Equal(81m, KitWorkOrderService.Target(wo, wo.Lines[0], 40));
    }

    [Fact]
    public void Target_PartialWholeUnits_RoundsUp()
    {
        var wo = Wo(40, (2, 81, 0));   // 2/kit + 1% allowance
        Assert.Equal(47m, KitWorkOrderService.Target(wo, wo.Lines[0], 23));
    }

    [Fact]
    public void Target_Fractional_KeepsFourDecimals()
    {
        var wo = Wo(10, (0.012m, 0.12m, 0));
        Assert.Equal(0.036m, KitWorkOrderService.Target(wo, wo.Lines[0], 3));
    }

    [Fact]
    public void Target_Disassemble_IsPerTimesKits()
    {
        var wo = Wo(5, (1, 5, 0)); wo.WoType = "Disassemble";
        Assert.Equal(2m, KitWorkOrderService.Target(wo, wo.Lines[0], 2));
    }

    [Fact]
    public void Covered_ShortestLineSetsKits()
    {
        var wo = Wo(40, (2, 81, 47), (1, 40, 23));
        Assert.Equal(23m, KitWorkOrderService.Covered(wo));
    }

    [Fact]
    public void Covered_NeverBelowProduced()
    {
        var wo = Wo(10, (1, 10, 4)); wo.ProducedQty = 6;
        Assert.Equal(6m, KitWorkOrderService.Covered(wo));
    }
}
