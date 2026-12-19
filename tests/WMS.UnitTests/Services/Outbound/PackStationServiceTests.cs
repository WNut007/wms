using Moq;
using WMS.BLL.Services.Outbound;
using WMS.BLL.Services.Outbound.PackStation;
using WMS.DAL.Repositories.Outbound.PackStation;

namespace WMS.UnitTests.Services.Outbound;

public class PackStationServiceTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Task = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Product = Guid.NewGuid();

    private static (PackStationService Svc, Mock<IPackStationRepository> Repo) Build()
    {
        var repo = new Mock<IPackStationRepository> { DefaultValue = DefaultValue.Empty };
        var factory = new Mock<IPackStationRepositoryFactory>();
        factory.Setup(f => f.For(Tenant)).Returns(repo.Object);
        repo.Setup(r => r.GetOrderHeaderAsync(Task, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackOrderHeader { PackTaskId = Task, Status = "Pending", SoNumber = "SO-1", OwnerId = Owner, OwnerCode = "SMP" });
        repo.Setup(r => r.GetLinesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackLineRow>());
        repo.Setup(r => r.GetCartonsAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<CartonRow>());
        repo.Setup(r => r.GetCartonItemsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<CartonItemRow>());
        repo.Setup(r => r.GetScanLogAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ScanLogRow>());
        repo.Setup(r => r.GetBoxesForOwnerAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<BoxOptionRow>());
        repo.Setup(r => r.GetSettingsAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PackSettingsRow());
        return (new PackStationService(factory.Object, Mock.Of<IPackTaskService>()), repo);
    }

    private static PackContext Ctx => new(Tenant, Guid.NewGuid(), Guid.NewGuid(), null, null, "dev");

    private static PackLineRow Line(decimal picked, decimal packed, string tracking = "None") => new()
    {
        Id = Guid.NewGuid(), ProductId = Product, OwnerId = Owner, ProductCode = "SMP-001", PickedQuantity = picked, PackedSoFar = packed, TrackingMethod = tracking,
    };

    [Theory]
    [InlineData("885001", "885001", 1, false)]
    [InlineData("5*885001", "885001", 5, false)]
    [InlineData("-885001", "885001", 1, true)]
    [InlineData("-3*885001", "885001", 3, true)]
    [InlineData("  885001  ", "885001", 1, false)]
    [InlineData("A*B", "A*B", 1, false)]
    [InlineData("0*885001", "0*885001", 1, false)]
    public void ParsedScan_HandlesQtyAndRemovePrefixes(string raw, string value, decimal qty, bool remove)
    {
        var p = ParsedScan.Parse(raw);
        Assert.Equal(value, p.Value);
        Assert.Equal(qty, p.Quantity);
        Assert.Equal(remove, p.Remove);
    }

    [Fact]
    public async System.Threading.Tasks.Task Scan_ItemWithoutOpenCarton_AsksForCarton_AndPacksNothing()
    {
        var (svc, repo) = Build();
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Line(5, 0) });
        repo.Setup(r => r.ResolveProductAsync(Owner, "885001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProduct { ProductId = Product, ProductCode = "SMP-001", TrackingMethod = "None" });

        var s = await svc.ScanAsync(Ctx, Task, null, "885001", null);

        Assert.Equal("needCarton", s.Feedback.Kind);
        repo.Verify(r => r.AddToCartonAsync(It.IsAny<Guid>(), It.IsAny<PackLineRow>(), It.IsAny<decimal>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async System.Threading.Tasks.Task Scan_SerialTrackedItem_AsksForSerial()
    {
        var (svc, repo) = Build();
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Line(2, 0, "LotAndSerial") });
        repo.Setup(r => r.ResolveProductAsync(Owner, "885001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProduct { ProductId = Product, ProductCode = "SMP-001", TrackingMethod = "LotAndSerial" });

        var s = await svc.ScanAsync(Ctx, Task, null, "885001", null);

        Assert.Equal("needSerial", s.Feedback.Kind);
        Assert.Equal(Product, s.Feedback.ProductId);
    }

    [Fact]
    public async System.Threading.Tasks.Task Scan_MoreThanRemaining_IsRejected()
    {
        var (svc, repo) = Build();
        var carton = new CartonRow { Id = Guid.NewGuid(), PackTaskId = Task, Status = "Open", Seq = 1, CartonNumber = "CTN-1" };
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Line(2, 1) });
        repo.Setup(r => r.GetOpenCartonAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(carton);
        repo.Setup(r => r.ResolveProductAsync(Owner, "885001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProduct { ProductId = Product, ProductCode = "SMP-001", TrackingMethod = "None" });

        var s = await svc.ScanAsync(Ctx, Task, null, "5*885001", null);

        Assert.False(s.Feedback.Ok);
        Assert.Contains("เหลือแพ็กได้อีก 1", s.Feedback.Message);
        repo.Verify(r => r.AddToCartonAsync(It.IsAny<Guid>(), It.IsAny<PackLineRow>(), It.IsAny<decimal>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async System.Threading.Tasks.Task Scan_Item_PacksIntoOpenCarton()
    {
        var (svc, repo) = Build();
        var carton = new CartonRow { Id = Guid.NewGuid(), PackTaskId = Task, Status = "Open", Seq = 1, CartonNumber = "CTN-1" };
        var line = Line(5, 0);
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { line });
        repo.Setup(r => r.GetOpenCartonAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(carton);
        repo.Setup(r => r.ResolveProductAsync(Owner, "885001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProduct { ProductId = Product, ProductCode = "SMP-001", TrackingMethod = "None" });

        var s = await svc.ScanAsync(Ctx, Task, null, "3*885001", null);

        Assert.Equal("ok", s.Feedback.Kind);
        repo.Verify(r => r.AddToCartonAsync(carton.Id, line, 3m, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(r => r.CommitAsync(), Times.Once);
    }

    [Fact]
    public async System.Threading.Tasks.Task CloseOrder_WithItemsInOpenCarton_IsRefused()
    {
        var (svc, repo) = Build();
        repo.Setup(r => r.GetOpenCartonAsync(Task, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CartonRow { Id = Guid.NewGuid(), PackTaskId = Task, Status = "Open", Seq = 2, Pieces = 3 });

        var s = await svc.CloseOrderAsync(Ctx, Task, null);

        Assert.False(s.Feedback.Ok);
        Assert.Contains("ยังเปิดอยู่", s.Feedback.Message);
        repo.Verify(r => r.CompleteOrderAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async System.Threading.Tasks.Task CloseOrder_Short_WithoutReason_AsksForReason()
    {
        var (svc, repo) = Build();
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Line(5, 3) });

        var s = await svc.CloseOrderAsync(Ctx, Task, null);

        Assert.Equal("short", s.Feedback.Kind);
        repo.Verify(r => r.CompleteOrderAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async System.Threading.Tasks.Task CloseOrder_Short_WithReason_CompletesAndQueuesEvent()
    {
        var (svc, repo) = Build();
        repo.Setup(r => r.GetLinesAsync(Task, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Line(5, 3) });

        var s = await svc.CloseOrderAsync(Ctx, Task, "สินค้าชำรุด");

        Assert.Equal("orderClosed", s.Feedback.Kind);
        repo.Verify(r => r.CompleteOrderAsync(Task, "สินค้าชำรุด", It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(r => r.AddOutboxAsync("order.packed", "PackTask", Task, Owner, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
