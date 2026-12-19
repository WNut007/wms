using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Outbound;
using WMS.Domain.Entities.Outbound;

namespace WMS.UnitTests.Services.Outbound;

// Phase 14A — SalesOrderService unit tests. MVP foundation has no
// Stock writes / TransactionScope, so coverage focuses on validation,
// state-transition gating, and the ReplaceLines-on-non-Draft guard.
public class SalesOrderServiceTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid CustomerId = Guid.NewGuid();
    private static readonly Guid WarehouseId = Guid.NewGuid();
    private static readonly Guid ProductId = Guid.NewGuid();
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid UomId = Guid.NewGuid();

    // Phase 14A — original single-out helper. Delegates to the richer
    // overload below so existing test bodies don't change.
    private static SalesOrderService NewService(out Mock<ISalesOrderRepository> repo) =>
        NewService(out repo, out _);

    // Phase 14B — richer helper exposing the IAllocationService mock so
    // cancel-after-allocate tests can verify reversal calls.
    private static SalesOrderService NewService(
        out Mock<ISalesOrderRepository> repo,
        out Mock<IAllocationService> allocationService) =>
        NewService(out repo, out allocationService, out _);

    // OMS Part C3c — exposes the pick task repo for cancel-while-picking.
    private static SalesOrderService NewService(
        out Mock<ISalesOrderRepository> repo,
        out Mock<IAllocationService> allocationService,
        out Mock<IPickTaskRepository> pickRepo)
    {
        repo = new Mock<ISalesOrderRepository>();
        var factory = new Mock<ISalesOrderRepositoryFactory>();
        factory.Setup(f => f.For(It.IsAny<Guid>())).Returns(repo.Object);

        allocationService = new Mock<IAllocationService>();
        allocationService.Setup(s => s.ReleaseAllForSalesOrderAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        pickRepo = new Mock<IPickTaskRepository>();
        var pickFactory = new Mock<IPickTaskRepositoryFactory>();
        pickFactory.Setup(f => f.For(It.IsAny<Guid>())).Returns(pickRepo.Object);

        return new SalesOrderService(
            factory.Object,
            allocationService.Object,
            pickFactory.Object,
            NullLogger<SalesOrderService>.Instance);
    }

    private static CreateSalesOrderRequest NewRequest(
        IReadOnlyList<CreateSalesOrderLineRequest>? lines = null,
        Guid? customer = null,
        Guid? warehouse = null) =>
        new(
            CustomerId: customer ?? CustomerId,
            WarehouseId: warehouse ?? WarehouseId,
            OrderDate: DateOnly.FromDateTime(DateTime.UtcNow.Date),
            RequestedShipDate: null,
            Notes: null,
            Lines: lines ?? new List<CreateSalesOrderLineRequest> { NewLine(1) });

    private static CreateSalesOrderLineRequest NewLine(
        int n, decimal qty = 5m, decimal? unitPrice = null) =>
        new(LineNumber: n, ProductId: ProductId, OwnerId: OwnerId, UomId: UomId,
            OrderedQuantity: qty, UnitPrice: unitPrice, Notes: null);

    private static SalesOrder NewHeader(
        Guid id, string status = "Draft", string number = "SO-X") => new()
    {
        Id = id,
        SoNumber = number,
        CustomerId = CustomerId,
        WarehouseId = WarehouseId,
        OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
        Status = status,
    };

    private static SalesOrderLine NewDomainLine(Guid lineId, Guid soId) => new()
    {
        Id = lineId, SalesOrderId = soId, LineNumber = 1,
        ProductId = ProductId, OwnerId = OwnerId, UomId = UomId,
        OrderedQuantity = 5m,
    };

    // ================================================================
    // CreateAsync — validation
    // ================================================================

    [Fact]
    public async Task Create_EmptyCustomerId_Throws()
    {
        var sut = NewService(out _);
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, NewRequest(customer: Guid.Empty), Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_EmptyWarehouseId_Throws()
    {
        var sut = NewService(out _);
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, NewRequest(warehouse: Guid.Empty), Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_NoLines_Throws()
    {
        var sut = NewService(out _);
        var req = NewRequest(lines: new List<CreateSalesOrderLineRequest>());
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_DuplicateLineNumbers_Throws()
    {
        var sut = NewService(out _);
        var req = NewRequest(lines: new List<CreateSalesOrderLineRequest>
        {
            NewLine(1), NewLine(1), // duplicate
        });
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_NonPositiveQuantity_Throws()
    {
        var sut = NewService(out _);
        var req = NewRequest(lines: new List<CreateSalesOrderLineRequest>
        {
            NewLine(1, qty: 0m),
        });
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_NegativeUnitPrice_Throws()
    {
        var sut = NewService(out _);
        var req = NewRequest(lines: new List<CreateSalesOrderLineRequest>
        {
            NewLine(1, unitPrice: -1m),
        });
        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.CreateAsync(TenantId, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Create_HappyPath_AssignsNumberAndPersists()
    {
        var sut = NewService(out var repo);
        var requesterId = Guid.NewGuid();

        repo.Setup(r => r.CountForDatePrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        SalesOrder? capturedHeader = null;
        IReadOnlyList<SalesOrderLine>? capturedLines = null;
        repo.Setup(r => r.CreateAsync(
                It.IsAny<SalesOrder>(),
                It.IsAny<IReadOnlyList<SalesOrderLine>>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<SalesOrder, IReadOnlyList<SalesOrderLine>, Guid?, CancellationToken>(
                (h, l, _, _) => { capturedHeader = h; capturedLines = l; })
            .Returns(Task.CompletedTask);

        repo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) =>
                new SalesOrderDetail(
                    capturedHeader ?? new SalesOrder { Id = id },
                    capturedLines ?? new List<SalesOrderLine>()));

        var saved = await sut.CreateAsync(TenantId, NewRequest(), requesterId);

        Assert.NotNull(capturedHeader);
        Assert.Equal("Draft", capturedHeader!.Status);
        Assert.Equal(CustomerId, capturedHeader.CustomerId);
        var prefix = $"SO-{DateTime.UtcNow:yyyyMMdd}-";
        Assert.StartsWith(prefix, capturedHeader.SoNumber);
        Assert.EndsWith("0005", capturedHeader.SoNumber);  // 4 existing + 1
        Assert.Single(capturedLines!);
    }

    // ================================================================
    // SubmitAsync
    // ================================================================

    [Fact]
    public async Task Submit_AlreadyOpen_ReturnsFalse()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Open"),
                new List<SalesOrderLine> { NewDomainLine(Guid.NewGuid(), id) }));

        var changed = await sut.SubmitAsync(TenantId, id, Guid.NewGuid());
        Assert.False(changed);
    }

    [Fact]
    public async Task Submit_FromCancelled_Throws()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Cancelled"),
                new List<SalesOrderLine>()));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.SubmitAsync(TenantId, id, Guid.NewGuid()));
    }

    [Fact]
    public async Task Submit_ZeroLines_Throws()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Draft"),
                new List<SalesOrderLine>()));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.SubmitAsync(TenantId, id, Guid.NewGuid()));
    }

    [Fact]
    public async Task Submit_HappyPath_FlipsStatus()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();

        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Draft"),
                new List<SalesOrderLine> { NewDomainLine(Guid.NewGuid(), id) }));
        repo.Setup(r => r.SetStatusAsync(id, "Draft", "Open", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ok = await sut.SubmitAsync(TenantId, id, userId);
        Assert.True(ok);
        repo.Verify(r => r.SetStatusAsync(
            id, "Draft", "Open", userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ================================================================
    // CancelAsync
    // ================================================================

    [Fact]
    public async Task Cancel_AlreadyCancelled_ReturnsFalse()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Cancelled"),
                new List<SalesOrderLine>()));

        var changed = await sut.CancelAsync(TenantId, id, Guid.NewGuid());
        Assert.False(changed);
    }

    [Fact]
    public async Task Cancel_FromOpen_TriesEachSourceState()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Open"),
                new List<SalesOrderLine>()));

        // Draft no-ops, Open hits.
        repo.Setup(r => r.SetStatusAsync(id, "Draft", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        repo.Setup(r => r.SetStatusAsync(id, "Open", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ok = await sut.CancelAsync(TenantId, id, userId);
        Assert.True(ok);
        repo.Verify(r => r.SetStatusAsync(
            id, "Open", "Cancelled", userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ================================================================
    // Phase 14B — Cancel-after-allocate reversal
    // ================================================================

    [Fact]
    public async Task Cancel_FromAllocating_CallsReversal_BeforeStatusFlip()
    {
        var sut = NewService(out var repo, out var allocService);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Allocating"),
                new List<SalesOrderLine>()));
        repo.Setup(r => r.SetStatusAsync(
                id, "Allocating", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ok = await sut.CancelAsync(TenantId, id, userId);

        Assert.True(ok);
        allocService.Verify(s => s.ReleaseAllForSalesOrderAsync(
            TenantId, id, "SO cancelled", userId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Cancel_FromAllocated_CallsReversal()
    {
        var sut = NewService(out var repo, out var allocService);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Allocated"),
                new List<SalesOrderLine>()));
        repo.Setup(r => r.SetStatusAsync(
                id, "Allocated", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await sut.CancelAsync(TenantId, id, userId);

        allocService.Verify(s => s.ReleaseAllForSalesOrderAsync(
            TenantId, id, "SO cancelled", userId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Cancel_FromDraft_DoesNotCallReversal()
    {
        var sut = NewService(out var repo, out var allocService);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Draft"),
                new List<SalesOrderLine>()));
        repo.Setup(r => r.SetStatusAsync(
                id, "Draft", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await sut.CancelAsync(TenantId, id, userId);

        allocService.Verify(s => s.ReleaseAllForSalesOrderAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // OMS Part C3c — cancel while picking
    [Fact]
    public async Task Cancel_FromPicking_CancelsPickTask_ReleasesAllocations()
    {
        var sut = NewService(out var repo, out var allocService, out var pickRepo);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(NewHeader(id, "Picking"), new List<SalesOrderLine>()));
        pickRepo.Setup(r => r.GetActiveBySalesOrderAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PickTask { Id = taskId, PickNumber = "PICK-1", Status = "Pending" });
        pickRepo.Setup(r => r.SetCancelledAsync(taskId, "Pending", It.IsAny<string>(), userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repo.Setup(r => r.SetStatusAsync(id, "Picking", "Cancelled", userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var ok = await sut.CancelAsync(TenantId, id, userId);

        Assert.True(ok);
        pickRepo.Verify(r => r.SetCancelledAsync(taskId, "Pending", It.IsAny<string>(), userId, It.IsAny<CancellationToken>()), Times.Once);
        allocService.Verify(s => s.ReleaseAllForSalesOrderAsync(
            TenantId, id, "SO cancelled", userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancel_FromPicking_PickTaskRace_Throws()
    {
        var sut = NewService(out var repo, out var allocService, out var pickRepo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(NewHeader(id, "Picking"), new List<SalesOrderLine>()));
        pickRepo.Setup(r => r.GetActiveBySalesOrderAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PickTask { Id = Guid.NewGuid(), PickNumber = "PICK-1", Status = "InProgress" });
        pickRepo.Setup(r => r.SetCancelledAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CancelAsync(TenantId, id, Guid.NewGuid()));
        allocService.Verify(s => s.ReleaseAllForSalesOrderAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("Picked")]
    [InlineData("PartiallyPicked")]
    [InlineData("Packed")]
    [InlineData("Shipped")]
    public async Task Cancel_AfterStockLeft_Throws(string status)
    {
        var sut = NewService(out var repo, out _);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(NewHeader(id, status), new List<SalesOrderLine>()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CancelAsync(TenantId, id, Guid.NewGuid()));
        repo.Verify(r => r.SetStatusAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ================================================================
    // UpdateAsync — ReplaceLines gating
    // ================================================================

    [Fact]
    public async Task Update_NonExistent_Throws()
    {
        var sut = NewService(out var repo);
        repo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SalesOrderDetail?)null);

        var req = new UpdateSalesOrderRequest(
            DateOnly.FromDateTime(DateTime.UtcNow), null, null, false,
            Array.Empty<UpdateSalesOrderLineRequest>());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.UpdateAsync(TenantId, Guid.NewGuid(), req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Update_OnCancelled_Throws()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Cancelled"), new List<SalesOrderLine>()));

        var req = new UpdateSalesOrderRequest(
            DateOnly.FromDateTime(DateTime.UtcNow), null, null, false,
            Array.Empty<UpdateSalesOrderLineRequest>());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.UpdateAsync(TenantId, id, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Update_ReplaceLinesOnNonDraft_Throws()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Open"), new List<SalesOrderLine>()));

        var req = new UpdateSalesOrderRequest(
            DateOnly.FromDateTime(DateTime.UtcNow), null, null, ReplaceLines: true,
            Lines: new List<UpdateSalesOrderLineRequest>
            {
                new(1, ProductId, OwnerId, UomId, 5m, null, null),
            });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.UpdateAsync(TenantId, id, req, Guid.NewGuid()));
    }

    [Fact]
    public async Task Update_HeaderOnlyEdit_OnOpen_Succeeds()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var existing = new SalesOrderDetail(
            NewHeader(id, "Open"), new List<SalesOrderLine>());
        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        repo.Setup(r => r.UpdateHeaderAsync(
                It.IsAny<SalesOrder>(), userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var req = new UpdateSalesOrderRequest(
            DateOnly.FromDateTime(DateTime.UtcNow), null, "updated", ReplaceLines: false,
            Lines: Array.Empty<UpdateSalesOrderLineRequest>());

        var detail = await sut.UpdateAsync(TenantId, id, req, userId);

        Assert.NotNull(detail);
        repo.Verify(r => r.UpdateHeaderAsync(
            It.IsAny<SalesOrder>(), userId, It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(r => r.ReplaceLinesAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<SalesOrderLine>>(),
            It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_ReplaceLinesOnDraft_Succeeds()
    {
        var sut = NewService(out var repo);
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();

        repo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesOrderDetail(
                NewHeader(id, "Draft"), new List<SalesOrderLine>()));
        repo.Setup(r => r.UpdateHeaderAsync(
                It.IsAny<SalesOrder>(), userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var req = new UpdateSalesOrderRequest(
            DateOnly.FromDateTime(DateTime.UtcNow), null, null, ReplaceLines: true,
            Lines: new List<UpdateSalesOrderLineRequest>
            {
                new(1, ProductId, OwnerId, UomId, 7m, null, null),
            });

        await sut.UpdateAsync(TenantId, id, req, userId);

        repo.Verify(r => r.ReplaceLinesAsync(
            id, It.IsAny<IReadOnlyList<SalesOrderLine>>(),
            userId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
