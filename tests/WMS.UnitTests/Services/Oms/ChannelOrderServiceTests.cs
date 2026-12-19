using Microsoft.Extensions.Caching.Memory;
using Moq;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;
using static WMS.UnitTests.Services.Oms.OmsMocks;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.UnitTests.Services.Oms;

public class ChannelOrderServiceTests
{
    private static (OmsMocks M, ChannelOrderService Svc) Build(string status = S.Received)
    {
        var m = new OmsMocks();
        m.Orders.Setup(o => o.GetDetailAsync(Owner, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChannelOrderDetail { Header = new ChannelOrderHeaderRow { Status = status, Version = 3 } });
        m.Orders.Setup(o => o.ChangeStatusAsync(Owner, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), 3,
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return (m, new ChannelOrderService(m.Factory.Object, new MemoryCache(new MemoryCacheOptions())));
    }

    private static OffPlatformOrderRequest Manual() => new()
    {
        OwnerId = Owner, OrderedAt = DateTime.UtcNow.AddHours(-1), RecipientName = "คุณเอ", RecipientPhone = "0812345678",
        PostalCode = "50200", SubDistrictId = SubSuthep, AddressLine = "1 ถนนห้วยแก้ว", PaymentMethod = "COD", ShippingFee = 30,
        Lines = { new OffPlatformOrderLineRequest { ProductId = Sku1, ProductCode = "SKU-1", UomId = Box, Quantity = 2 } },
    };

    [Fact]
    public async Task CreateManual_ResolvesUomPriceAddress_AndComputesCod()
    {
        var (m, svc) = Build();
        var result = await svc.CreateManualAsync(Tenant, Manual(), null);

        Assert.True(result.Ok);
        var o = Assert.Single(m.Created);
        Assert.Equal("Manual", o.IntakeSource);
        Assert.Equal(S.Received, o.Status);
        Assert.Equal(1230m, o.TotalAmount);           // 2 BOX × 600 + 30 shipping
        Assert.Equal(1230m, o.CodAmount);
        Assert.Equal("สุเทพ", o.SubDistrict);
        Assert.Equal("Structured", o.AddressQuality);
        m.Orders.Verify(r => r.CreateAsync(It.IsAny<ChannelOrder>(),
            It.Is<IReadOnlyList<NewChannelOrderLine>>(l => l.Single().UomCode == "BOX" && l.Single().UnitPrice == 600),
            It.IsAny<IReadOnlyList<NewChannelOrderHold>>(), "MN", null, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task CreateManual_RequiresExactSubDistrict()
    {
        var (m, svc) = Build();
        var req = Manual();
        req.SubDistrictId = null;
        var result = await svc.CreateManualAsync(Tenant, req, null);

        Assert.False(result.Ok);
        Assert.Contains(result.Problems, p => p.Field == "SubDistrictId");
        Assert.Empty(m.Created);
    }

    [Fact]
    public async Task CreateManual_AcceptsOwnerBundleSku_PointingAtItsMapping()
    {
        var (m, svc) = Build();
        var skus = new Mock<ISkuMappingRepository>();
        var item = Guid.NewGuid();
        var mapping = Guid.NewGuid();
        skus.Setup(r => r.FindSellerSkuAsync(Owner, "SET-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SellerSkuHit { ItemId = item, MappingId = mapping, SellerSku = "SET-1", ItemName = "ชุดของขวัญ", MappingType = "Bundle", Price = 199 });
        m.Factory.Setup(f => f.SkuMappings(It.IsAny<Guid>())).Returns(skus.Object);
        var req = Manual();
        req.Lines[0] = new OffPlatformOrderLineRequest { ProductCode = "SET-1", Quantity = 2 };

        var result = await svc.CreateManualAsync(Tenant, req, null);

        Assert.True(result.Ok, string.Join("; ", result.Problems.Select(p => p.Message)));
        Assert.Equal(428m, m.Created.Single().TotalAmount);   // 2 × 199 + 30 shipping
        m.Orders.Verify(r => r.CreateAsync(It.IsAny<ChannelOrder>(),
            It.Is<IReadOnlyList<NewChannelOrderLine>>(l => l.Single().ChannelItemId == item && l.Single().SkuMappingId == mapping
                                                         && l.Single().ProductCode == "SET-1" && l.Single().UnitPrice == 199),
            It.IsAny<IReadOnlyList<NewChannelOrderHold>>(), "MN", null, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task CreateManual_RejectsProductOfAnotherOwner()
    {
        var (m, svc) = Build();
        var req = Manual();
        req.Lines[0].ProductCode = "OTHER-OWNER-SKU";
        var result = await svc.CreateManualAsync(Tenant, req, null);

        Assert.False(result.Ok);
        Assert.Contains(result.Problems, p => p.Field == "Product" && p.LineIndex == 0);
    }

    [Theory]
    [InlineData(S.Received, S.Cancelled)]
    [InlineData(S.OnHold, S.Cancelled)]
    [InlineData(S.Routed, S.CancelRequested)]
    [InlineData(S.InFulfillment, S.CancelRequested)]
    public async Task Cancel_DirectBeforeRouting_RequestAfter(string from, string expected)
    {
        var (m, svc) = Build(from);
        Assert.Equal(expected, await svc.CancelAsync(Tenant, Owner, Guid.NewGuid(), 3, "ลูกค้ายกเลิก", null));
        m.Orders.Verify(o => o.SetCancelInfoAsync(Owner, It.IsAny<Guid>(), "ลูกค้ายกเลิก", "seller", It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Cancel_Shipped_IsRejected()
    {
        var (_, svc) = Build(S.Shipped);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CancelAsync(Tenant, Owner, Guid.NewGuid(), 3, "เหตุผล", null));
    }

    [Fact]
    public async Task Hold_StaleVersion_Throws()
    {
        var (m, svc) = Build();
        m.Orders.Setup(o => o.ChangeStatusAsync(Owner, It.IsAny<Guid>(), S.Received, S.OnHold, 2,
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.HoldAsync(Tenant, Owner, Guid.NewGuid(), 2, "เช็กที่อยู่", null));
        Assert.Equal(ChannelOrderService.ConcurrencyMessage, ex.Message);
    }

    [Fact]
    public async Task Release_OnlyFromOnHold()
    {
        var (_, svc) = Build(S.Received);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ReleaseAsync(Tenant, Owner, Guid.NewGuid(), 3, null));
    }

    [Fact]
    public async Task TabCounts_GroupStatuses_AndAreCached()
    {
        var (m, svc) = Build();
        m.Orders.Setup(o => o.GetStatusCountsAsync(Owner, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new StatusCount { Status = S.Received, Count = 5 },
            new StatusCount { Status = S.Routed, Count = 2 },
            new StatusCount { Status = S.InFulfillment, Count = 3 },
            new StatusCount { Status = S.Cancelled, Count = 1 },
        });

        var tabs = await svc.GetTabCountsAsync(Tenant, Owner);
        await svc.GetTabCountsAsync(Tenant, Owner);

        Assert.Equal(11, tabs["all"]);
        Assert.Equal(5, tabs["new"]);
        Assert.Equal(5, tabs["wip"]);
        Assert.Equal(0, tabs["hold"]);
        m.Orders.Verify(o => o.GetStatusCountsAsync(Owner, It.IsAny<CancellationToken>()), Times.Once);
    }
}
