using Microsoft.Extensions.Caching.Memory;
using Moq;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using static WMS.UnitTests.Services.Oms.OmsMocks;

namespace WMS.UnitTests.Services.Oms;

// Saving an order with many lines looks products and units up in two batch
// queries, and each line carries its total weight.
public class OrderEntrySpeedTests
{
    private static OffPlatformOrderRequest Order(params (string Code, Guid Uom, decimal Qty)[] lines)
    {
        var r = new OffPlatformOrderRequest
        {
            OwnerId = Owner, OrderedAt = DateTime.UtcNow.AddHours(-1), RecipientName = "คุณเอ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = SubSuthep, AddressLine = "1 ถนนห้วยแก้ว", PaymentMethod = "Prepaid",
        };
        foreach (var (code, uom, qty) in lines)
            r.Lines.Add(new OffPlatformOrderLineRequest { ProductCode = code, UomId = uom, Quantity = qty });
        return r;
    }

    [Fact]
    public async Task ManyLines_UseBatchLookups_AndCarryWeight()
    {
        var m = new OmsMocks();
        m.Catalog.Setup(c => c.FindOwnerProductsAsync(Owner, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new OwnerProductKeyHit { Key = "SKU-1", ProductId = Sku1, Code = "SKU-1", Name = "สบู่", BaseUomId = Pcs, BaseUomCode = "PCS", DefaultPrice = 59 },
                new OwnerProductKeyHit { Key = "SKU-2", ProductId = Sku2, Code = "SKU-2", Name = "แชมพู", BaseUomId = Pcs, BaseUomCode = "PCS" },
            });
        m.Catalog.Setup(c => c.GetProductUomsAsync(Owner, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new ProductUomOption { ProductId = Sku1, UomId = Pcs, Code = "PCS", Factor = 1, IsBase = true, Price = 59, WeightKg = 0.25m },
                new ProductUomOption { ProductId = Sku1, UomId = Box, Code = "BOX", Factor = 12, Price = 600, WeightKg = 3.2m },
                new ProductUomOption { ProductId = Sku2, UomId = Pcs, Code = "PCS", Factor = 1, IsBase = true, Price = 10 },
            });
        IReadOnlyList<NewChannelOrderLine>? saved = null;
        m.Orders.Setup(o => o.CreateAsync(It.IsAny<WMS.Domain.Entities.Oms.ChannelOrder>(), It.IsAny<IReadOnlyList<NewChannelOrderLine>>(),
                It.IsAny<IReadOnlyList<NewChannelOrderHold>>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback((WMS.Domain.Entities.Oms.ChannelOrder _, IReadOnlyList<NewChannelOrderLine> l, IReadOnlyList<NewChannelOrderHold> _, string _, Guid? _, CancellationToken _) => saved = l)
            .ReturnsAsync("MN-2612-00001");
        var svc = new ChannelOrderService(m.Factory.Object, new MemoryCache(new MemoryCacheOptions()));

        var result = await svc.CreateManualAsync(Tenant, Order(("SKU-1", Box, 3), ("SKU-2", Pcs, 5), ("sku-1", Pcs, 4)), null);

        Assert.True(result.Ok);
        Assert.Equal(new decimal?[] { 9.6m, null, 1m }, saved!.Select(l => l.WeightKg).ToArray());
        m.Catalog.Verify(c => c.FindOwnerProductAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        m.Catalog.Verify(c => c.GetProductUomsAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        m.Catalog.Verify(c => c.GetProductUomsAsync(Owner, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CodeMissingFromBatch_FallsBackToSingleLookup()
    {
        var m = new OmsMocks();   // batch methods answer nothing: the per-code lookups still resolve
        var svc = new ChannelOrderService(m.Factory.Object, new MemoryCache(new MemoryCacheOptions()));

        var result = await svc.CreateManualAsync(Tenant, Order(("SKU-1", Box, 1), ("SKU-2", Pcs, 1)), null);

        Assert.True(result.Ok);
        m.Catalog.Verify(c => c.FindOwnerProductAsync(Owner, "SKU-1", It.IsAny<CancellationToken>()), Times.Once);
    }
}
