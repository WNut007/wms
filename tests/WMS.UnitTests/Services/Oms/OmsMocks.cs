using Moq;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.UnitTests.Services.Oms;

// Shared fakes: one Owner with products SKU-1 (PCS 59 / BOX×12 600) and
// SKU-2 (PCS, no price); postal 50200 has three sub-districts, 10110 one.
internal sealed class OmsMocks
{
    public static readonly Guid Tenant = Guid.NewGuid();
    public static readonly Guid Owner = Guid.NewGuid();
    public static readonly Guid Sku1 = Guid.NewGuid(), Sku2 = Guid.NewGuid();
    public static readonly Guid Pcs = Guid.NewGuid(), Box = Guid.NewGuid();
    public static readonly Guid SubSuthep = Guid.NewGuid();

    public Mock<IOmsRepositoryFactory> Factory { get; } = new();
    public Mock<IChannelOrderRepository> Orders { get; } = new();
    public Mock<IOmsCatalogRepository> Catalog { get; } = new();
    public Mock<IGeoRepository> Geo { get; } = new();
    public Mock<IShopRepository> Shops { get; } = new();
    public Mock<IOmsLookupRepository> Lookups { get; } = new();
    public Mock<IChannelOrderService> OrderService { get; } = new();
    public List<ChannelOrder> Created { get; } = new();

    public OmsMocks()
    {
        Factory.Setup(f => f.Orders(It.IsAny<Guid>())).Returns(Orders.Object);
        Factory.Setup(f => f.Catalog(It.IsAny<Guid>())).Returns(Catalog.Object);
        Factory.Setup(f => f.Geo(It.IsAny<Guid>())).Returns(Geo.Object);
        Factory.Setup(f => f.Shops(It.IsAny<Guid>())).Returns(Shops.Object);
        Factory.Setup(f => f.Lookups(It.IsAny<Guid>())).Returns(Lookups.Object);

        Lookups.Setup(l => l.GetOwnerAsync(Owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WMS.DAL.Common.LookupItem(Owner, "GL", "โกลว์แล็บ"));

        Catalog.Setup(c => c.FindOwnerProductAsync(Owner, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string code, CancellationToken _) => code.ToUpperInvariant() switch
            {
                "SKU-1" => new OwnerProductHit { ProductId = Sku1, Code = "SKU-1", Name = "สบู่", BaseUomId = Pcs, BaseUomCode = "PCS", DefaultPrice = 59 },
                "SKU-2" => new OwnerProductHit { ProductId = Sku2, Code = "SKU-2", Name = "แชมพู", BaseUomId = Pcs, BaseUomCode = "PCS" },
                _ => null,
            });
        Catalog.Setup(c => c.GetProductUomsAsync(Owner, Sku1, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ProductUomOption { UomId = Pcs, Code = "PCS", Factor = 1, IsBase = true, Price = 59 },
            new ProductUomOption { UomId = Box, Code = "BOX", Factor = 12, Price = 600 },
        });
        Catalog.Setup(c => c.GetProductUomsAsync(Owner, Sku2, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ProductUomOption { UomId = Pcs, Code = "PCS", Factor = 1, IsBase = true },
        });

        var district = Guid.NewGuid();
        var province = Guid.NewGuid();
        GeoPostalMatch M(Guid id, string th) => new()
        {
            PostalCode = "50200", SubDistrictId = id, SubDistrictTh = th, DistrictId = district, DistrictTh = "เมืองเชียงใหม่",
            ProvinceId = province, ProvinceTh = "เชียงใหม่",
        };
        Geo.Setup(g => g.FindByPostalCodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string pc, CancellationToken _) => pc switch
            {
                "50200" => new[] { M(Guid.NewGuid(), "พระสิงห์"), M(SubSuthep, "สุเทพ"), M(Guid.NewGuid(), "ศรีภูมิ") },
                "10110" => new[] { new GeoPostalMatch { PostalCode = "10110", SubDistrictId = Guid.NewGuid(), SubDistrictTh = "คลองเตย", DistrictTh = "คลองเตย", ProvinceTh = "กรุงเทพมหานคร" } },
                _ => Array.Empty<GeoPostalMatch>(),
            });

        Shops.Setup(s => s.EnsureOffPlatformShopAsync(Owner, It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Shop { Id = Guid.NewGuid(), OwnerId = Owner, ChannelId = Guid.NewGuid() });

        Orders.Setup(o => o.GetStatusByExternalIdsAsync(Owner, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        Orders.Setup(o => o.CreateAsync(It.IsAny<ChannelOrder>(), It.IsAny<IReadOnlyList<NewChannelOrderLine>>(),
                It.IsAny<IReadOnlyList<NewChannelOrderHold>>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback((ChannelOrder o, IReadOnlyList<NewChannelOrderLine> _, IReadOnlyList<NewChannelOrderHold> _, string _, Guid? _, CancellationToken _) => Created.Add(o))
            .ReturnsAsync("IM-2612-00001");
    }

    public OrderImportService Import() => new(Factory.Object, OrderService.Object);

    public static OrderImportRow Row(int no, string? orderNo = "A1", string sku = "SKU-1", string qty = "1",
        string postal = "50200", string? sub = "สุเทพ", string name = "คุณเอ", string? phone = "0812345678") => new()
    {
        RowNo = no, OrderNo = orderNo, OrderDate = "10/12/2569", RecipientName = name, Phone = phone,
        AddressLine = "1 ถนนห้วยแก้ว", SubDistrict = sub, PostalCode = postal, Sku = sku, Quantity = qty,
    };
}
