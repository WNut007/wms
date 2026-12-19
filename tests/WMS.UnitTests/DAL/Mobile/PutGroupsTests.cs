using WMS.DAL.Repositories.Mobile;
using Xunit;

namespace WMS.UnitTests.DAL.Mobile;

public class PutGroupsTests
{
    private static readonly Guid Hdr = Guid.NewGuid(), Kit = Guid.NewGuid(), A = Guid.NewGuid(), B = Guid.NewGuid();
    private static MStockRow Row(Guid product, decimal qty, Guid? pallet = null) =>
        new() { StockId = Guid.NewGuid(), ProductId = product, ProductCode = product == A ? "A" : "B", OnHand = qty, PalletId = pallet, Since = DateTime.UtcNow.AddMinutes(-5) };
    private static MKitLink Link(MStockRow r) => new() { StockId = r.StockId, HeaderId = Hdr, ReceivingNumber = "GR-1", KitProductId = Kit, KitCode = "K" };
    private static readonly MKitPart[] Parts = { new() { HeaderId = Hdr, KitProductId = Kit, ProductId = A, QtyPerKit = 1 }, new() { HeaderId = Hdr, KitProductId = Kit, ProductId = B, QtyPerKit = 2 } };

    [Fact]
    public void WholeKits_GroupTogether_LeftoverStaysSingle()
    {
        var a = Row(A, 3); var b = Row(B, 5); // A 3/1 = 3, B 5/2 = 2 -> 2 kits; leftover A 1, B 1
        var g = PutGroups.Build(new[] { a, b }, new[] { Link(a), Link(b) }, Parts);
        var kit = Assert.Single(g, x => x.IsKit);
        Assert.Equal(2, kit.Kits);
        Assert.Equal(2m, kit.Lines.Single(l => l.Row == a).Qty);
        Assert.Equal(4m, kit.Lines.Single(l => l.Row == b).Qty);
        Assert.Equal(1m, g.Single(x => x.Id == "s:" + a.StockId).Qty);
        Assert.Equal(1m, g.Single(x => x.Id == "s:" + b.StockId).Qty);
    }

    [Fact]
    public void MissingPart_NoKitGroup()
    {
        var a = Row(A, 3); // B already put away
        var g = PutGroups.Build(new[] { a }, new[] { Link(a) }, Parts);
        Assert.DoesNotContain(g, x => x.IsKit);
        Assert.Equal(3m, Assert.Single(g).Qty);
    }

    [Fact]
    public void Lpn_And_UnlinkedLoose_Unchanged()
    {
        var p = Guid.NewGuid(); var l1 = Row(A, 2, p); var l2 = Row(B, 1, p); var s = Row(A, 4);
        var g = PutGroups.Build(new[] { l1, l2, s }, Array.Empty<MKitLink>(), Array.Empty<MKitPart>());
        Assert.Equal(2, g.Count);
        Assert.Equal(3m, g.Single(x => x.Kind == "lpn").Qty);
        Assert.Equal(4m, g.Single(x => x.Kind == "stock").Qty);
    }
}
