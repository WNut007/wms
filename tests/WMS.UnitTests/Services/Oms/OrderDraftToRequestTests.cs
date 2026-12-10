using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Drafts;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

// Draft → one order request per delivery point: the point's address replaces the order's, its name goes in the note.
public class OrderDraftToRequestTests
{
    private static OffPlatformOrderRequest Header() => new()
    {
        OwnerId = Guid.NewGuid(), RecipientName = "คุณเอ", RecipientPhone = "0811111111", PostalCode = "10110",
        AddressLine = "1 ถนนหนึ่ง", Note = "ห่อของขวัญ", PaymentMethod = "Prepaid", DeliveryMethod = "Carrier",
    };

    private static OrderDraftLineRow Line(long id, int no) =>
        new(id, no, no, Guid.NewGuid(), "P" + no, "สินค้า " + no, Guid.NewGuid(), "EA", 2, 10m, 1m, 0.5m, null);

    private static DeliveryPointRow Point(string? phone) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "ภาคเหนือ", "เชียงใหม่", null, "ผจก.สาขา", phone, "50000", null, "9 ถนนสาขา", true, 1, null, null, null);

    [Fact]
    public void NoPoint_KeepsOrderAddress_AndCopiesLines()
    {
        var r = OrderDraftService.ToRequest(Header(), new[] { Line(1, 1), Line(2, 2) }, null);
        Assert.Equal("คุณเอ", r.RecipientName);
        Assert.Equal("10110", r.PostalCode);
        Assert.Equal("ห่อของขวัญ", r.Note);
        Assert.Equal(2, r.Lines.Count);
        Assert.Equal(2, r.Lines[0].Quantity);
        Assert.Equal(1m, r.Lines[0].LineDiscount);
    }

    [Fact]
    public void Point_ReplacesAddress_AndPrefixesNote()
    {
        var r = OrderDraftService.ToRequest(Header(), new[] { Line(1, 1) }, Point("0822222222"));
        Assert.Equal("ผจก.สาขา", r.RecipientName);
        Assert.Equal("0822222222", r.RecipientPhone);
        Assert.Equal("50000", r.PostalCode);
        Assert.Equal("9 ถนนสาขา", r.AddressLine);
        Assert.Equal("จุดส่ง: ภาคเหนือ · เชียงใหม่ · ห่อของขวัญ", r.Note);
    }

    [Fact]
    public void PointWithoutPhone_UsesOrderPhone()
    {
        var r = OrderDraftService.ToRequest(Header(), new[] { Line(1, 1) }, Point(null));
        Assert.Equal("0811111111", r.RecipientPhone);
    }
}
