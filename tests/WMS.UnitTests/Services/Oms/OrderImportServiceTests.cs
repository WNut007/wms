using Moq;
using WMS.BLL.Services.Oms;
using WMS.Domain.Entities.Oms;
using static WMS.UnitTests.Services.Oms.OmsMocks;

namespace WMS.UnitTests.Services.Oms;

public class OrderImportServiceTests
{
    [Fact]
    public async Task RowsWithSameOrderNo_BecomeOneOrder()
    {
        var m = new OmsMocks();
        var rows = new[] { Row(2), Row(3, sku: "SKU-2", qty: "2"), Row(4, orderNo: "A2", postal: "10110", sub: null) };

        var check = await m.Import().CheckImportAsync(Tenant, Owner, rows);

        Assert.Equal(3, check.TotalRows);
        Assert.Equal(2, check.Orders);
        Assert.Equal(0, check.ErrorRows);
        Assert.Equal(1, check.WarningRows);   // SKU-2 has no price
        Assert.Contains(check.Findings, f => f.RowNo == 3 && f.ColumnName == "ราคาต่อหน่วย");
    }

    [Fact]
    public async Task UnknownSku_RejectsTheWholeOrder_AndSaysWhyOnSiblingRows()
    {
        var m = new OmsMocks();
        var check = await m.Import().CheckImportAsync(Tenant, Owner, new[] { Row(2), Row(3, sku: "TS-BLK-XL") });

        Assert.Equal(2, check.ErrorRows);
        Assert.Contains(check.Findings, f => f.RowNo == 3 && f.ColumnName == "SKU" && f.Message.Contains("TS-BLK-XL"));
        Assert.Contains(check.Findings, f => f.RowNo == 2 && f.ReasonCode == "OrderRejected" && f.Message.Contains("แถว 3"));
        Assert.Equal(0, check.Orders);
    }

    [Fact]
    public async Task SameOrderNo_DifferentRecipient_IsDuplicate()
    {
        var m = new OmsMocks();
        var check = await m.Import().CheckImportAsync(Tenant, Owner, new[] { Row(2), Row(88, name: "คุณบี") });

        Assert.Contains(check.Findings, f => f.RowNo == 88 && f.ReasonCode == "Duplicate" && f.Message.Contains("แถว 2"));
        Assert.Equal(2, check.ErrorRows);
    }

    [Fact]
    public async Task OrderNoAlreadyInSystem_IsError()
    {
        var m = new OmsMocks();
        m.Orders.Setup(o => o.GetStatusByExternalIdsAsync(Owner, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["A1"] = "Received" });

        var check = await m.Import().CheckImportAsync(Tenant, Owner, new[] { Row(2) });

        Assert.Equal(1, check.ErrorRows);
        Assert.Contains(check.Findings, f => f.ReasonCode == "Duplicate");
    }

    [Fact]
    public async Task BadPostalCode_And_BadQuantity_AreReportedPerColumn()
    {
        var m = new OmsMocks();
        var check = await m.Import().CheckImportAsync(Tenant, Owner, new[] { Row(2, postal: "1012"), Row(3, orderNo: "B", qty: "สาม") });

        Assert.Contains(check.Findings, f => f.RowNo == 2 && f.ColumnName == "รหัสไปรษณีย์" && f.Message.Contains("5 หลัก"));
        Assert.Contains(check.Findings, f => f.RowNo == 3 && f.ColumnName == "จำนวน");
        Assert.Equal(2, check.ErrorRows);
    }

    [Fact]
    public async Task UnmatchedSubDistrict_IsWarning_AndOrderGoesOnHold()
    {
        var m = new OmsMocks();
        var result = await m.Import().ApplyImportAsync(Tenant, Owner, new[] { Row(2, sub: "ไม่มีตำบลนี้") }, allOrNothing: false, null);

        Assert.Equal(1, result.Orders);
        var order = Assert.Single(m.Created);
        Assert.Equal(ChannelOrderStatus.OnHold, order.Status);
        Assert.Equal("Raw", order.AddressQuality);
        Assert.Equal("เชียงใหม่", order.Province);   // still known from the postal code
        m.Orders.Verify(o => o.CreateAsync(It.IsAny<ChannelOrder>(), It.IsAny<IReadOnlyList<WMS.DAL.Repositories.Oms.NewChannelOrderLine>>(),
            It.Is<IReadOnlyList<WMS.DAL.Repositories.Oms.NewChannelOrderHold>>(h => h.Single().ReasonCode == "InvalidAddress"),
            "IM", null, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Apply_SkipBadRows_WritesOnlyGoodOrders()
    {
        var m = new OmsMocks();
        var rows = new[] { Row(2), Row(3, orderNo: "B", sku: "NOPE"), Row(4, orderNo: "C", qty: "2") };

        var result = await m.Import().ApplyImportAsync(Tenant, Owner, rows, allOrNothing: false, null);

        Assert.False(result.Failed);
        Assert.Equal(2, result.Orders);
        Assert.Equal(2, result.AppliedRows);
        Assert.All(m.Created, o => Assert.Equal("Import", o.IntakeSource));
        var a1 = m.Created.Single(o => o.ExternalOrderId == "A1");
        Assert.Equal(SubSuthep, a1.SubDistrictId);
        Assert.Equal(59m, a1.TotalAmount);
        m.OrderService.Verify(s => s.InvalidateCounts(Tenant, Owner));
    }

    [Fact]
    public async Task Apply_AllOrNothing_WritesNothingWhenAnyRowFails()
    {
        var m = new OmsMocks();
        var result = await m.Import().ApplyImportAsync(Tenant, Owner, new[] { Row(2), Row(3, orderNo: "B", sku: "NOPE") }, allOrNothing: true, null);

        Assert.True(result.Failed);
        Assert.Empty(m.Created);
    }

    [Fact]
    public async Task Update_ChecksExistence_Status_AndAddress()
    {
        var m = new OmsMocks();
        m.Orders.Setup(o => o.GetStatusByExternalIdsAsync(Owner, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["A1"] = "Received", ["A2"] = "Shipped", ["A3"] = "OnHold" });
        var rows = new[]
        {
            new OrderUpdateRow { RowNo = 2, OrderNo = "A1", PostalCode = "50200", SubDistrict = "ต.สุเทพ" },
            new OrderUpdateRow { RowNo = 3, OrderNo = "A2", RecipientName = "x" },
            new OrderUpdateRow { RowNo = 4, OrderNo = "ZZ", RecipientName = "x" },
            new OrderUpdateRow { RowNo = 5, OrderNo = "A3", PostalCode = "50200" },
            new OrderUpdateRow { RowNo = 6, OrderNo = "A1", Note = "dup" },
        };

        var check = await m.Import().CheckUpdateAsync(Tenant, Owner, rows);

        Assert.DoesNotContain(check.Findings, f => f.RowNo == 2);
        Assert.Contains(check.Findings, f => f.RowNo == 3 && f.ReasonCode == "Locked");
        Assert.Contains(check.Findings, f => f.RowNo == 4 && f.ReasonCode == "NotFound");
        Assert.Contains(check.Findings, f => f.RowNo == 5 && f.Message.Contains("3 ตำบล"));
        Assert.Contains(check.Findings, f => f.RowNo == 6 && f.ReasonCode == "Duplicate");
        Assert.Equal(1, check.OkRows);
        Assert.Equal(1, check.Orders);
    }
}
