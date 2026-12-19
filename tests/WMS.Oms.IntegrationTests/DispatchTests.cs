using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Outbound;
using WMS.BLL.Strategies.Allocation;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Leftover warehouse-dispatch work against a real database: the split decision
// on a stock hold, the automatic retry when stock arrives, allocation right
// after release, and the two-step cancel (stop / already shipped / return to
// stock / refuse).
[Collection("oms-db")]
public sealed class DispatchTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;
    private readonly OrderCancelService _cancel;

    public DispatchTests(OmsDbFixture db)
    {
        _db = db;
        var tc = db.TenantConnections;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var soRepos = new SalesOrderRepositoryFactory(tc);
        var allocRepos = new OrderAllocationRepositoryFactory(tc);
        var stockRepos = new StockRepositoryFactory(tc);
        var pickRepos = new PickTaskRepositoryFactory(tc);
        var allocation = new AllocationService(soRepos, allocRepos, stockRepos,
            new AllocationStrategyResolver(new IAllocationStrategy[] { new FifoAllocationStrategy() }),
            NullLogger<AllocationService>.Instance);
        var salesOrders = new SalesOrderService(soRepos, allocation, pickRepos, NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance, allocation: allocation);
        var returnToStock = new SalesOrderReturnToStockService(soRepos, pickRepos, new PackTaskRepositoryFactory(tc),
            new ShipmentRepositoryFactory(tc), stockRepos, salesOrders, allocation,
            NullLogger<SalesOrderReturnToStockService>.Instance);
        _cancel = new OrderCancelService(db.Repos, salesOrders, returnToStock, _orders, NullLogger<OrderCancelService>.Instance);
    }

    // Owner with two warehouses (W1 preferred): W1 = q1, W2 = q2.
    private (Guid Owner, Guid W1, Guid W2) NewOwner(decimal q1, decimal q2)
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var w1 = Guid.NewGuid();
        var w2 = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        var rp = _db.ReserveProduct(owner);
        c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, @code, N'Owner ' + @tag, 'Customer3PL');" + OmsDbFixture.OwnerProductSql + @"
                    --",
            new { owner, code = "D-" + tag, tag, product = rp.Id, pcode = rp.Code });
        var ea = c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'");
        foreach (var (wh, prio, qty) in new[] { (w1, 1, q1), (w2, 2, q2) })
        {
            c.Execute(@"DECLARE @zone UNIQUEIDENTIFIER = NEWID(), @loc UNIQUEIDENTIFIER = NEWID();
                        INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, @whCode, N'คลังทดสอบ', 1, SYSUTCDATETIME());
                        INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                        INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'A-01', SYSUTCDATETIME());
                        INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @loc, @product, @owner, @ea, @qty, 0, SYSUTCDATETIME());
                        INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, @prio);",
                new { wh, whCode = $"D{prio}-{tag}", product = _db.ProductFor(owner).Id, owner, ea, qty, prio });
        }
        return (owner, w1, w2);
    }

    private async Task<Guid> NewOrderAsync(Guid owner, decimal qty)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), ShipByDeadline = DateTime.UtcNow.AddDays(1),
            RecipientName = "ผู้รับ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ",
            PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductFor(owner).Id, ProductCode = _db.ProductFor(owner).Code, Quantity = qty, UnitPrice = 100 } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Field + ": " + p.Message)));
        return r.OrderId!.Value;
    }

    private Guid NewUser()
    {
        using var c = _db.Open();
        var id = Guid.NewGuid();
        c.Execute(@"INSERT INTO security.Users (Id, Email, PasswordHash, FullName, IsActive, CreatedAt)
                    VALUES (@id, @email, 'x', N'คลัง', 1, SYSUTCDATETIME())", new { id, email = $"{id:N}@test.local" });
        return id;
    }

    private string Status(Guid orderId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId })!;
    }

    private int Version(Guid orderId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>("SELECT Version FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId });
    }

    private (decimal OnHand, decimal Allocated) StockOf(Guid owner, Guid warehouse)
    {
        using var c = _db.Open();
        return c.QuerySingle<(decimal, decimal)>(
            @"SELECT SUM(s.QuantityOnHand), SUM(s.QuantityAllocated) FROM inventory.Stock s
              JOIN master.Locations l ON l.Id = s.LocationId WHERE s.OwnerId = @owner AND l.WarehouseId = @warehouse",
            new { owner, warehouse });
    }

    private async Task<Guid> CancelOrderAsync(Guid owner, Guid orderId)
    {
        var to = await _orders.CancelAsync(T, owner, orderId, Version(orderId), "ลูกค้าขอยกเลิก", null);
        Assert.Equal("CancelRequested", to);
        return orderId;
    }

    [SqlFact]
    public async Task Release_AutoAllocatesStock()
    {
        var (owner, _, w2) = NewOwner(0, 5);
        var orderId = await NewOrderAsync(owner, 2);

        var r = await _release.ReleaseAsync(T, owner, orderId, null, null);

        Assert.True(r.Released, r.Message ?? r.HoldReason);
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        Assert.Equal("Allocated", fo.SoStatus);
        Assert.Equal((5m, 2m), StockOf(owner, w2));
    }

    [SqlFact]
    public async Task Release_AutoAllocateOff_LeavesSalesOrderOpen_JobAllocatesWhenTurnedOn()
    {
        var (owner, _, w2) = NewOwner(0, 5);
        using (var c = _db.Open())
            c.Execute("INSERT oms.OwnerSettings (OwnerId, AutoAllocate) VALUES (@owner, 0)", new { owner });
        var orderId = await NewOrderAsync(owner, 2);

        Assert.True((await _release.ReleaseAsync(T, owner, orderId, null, null)).Released);
        Assert.Equal("Open", Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId)).SoStatus);
        Assert.Equal((5m, 0m), StockOf(owner, w2));

        using (var c = _db.Open())
            c.Execute("UPDATE oms.OwnerSettings SET AutoAllocate = 1 WHERE OwnerId = @owner", new { owner });
        await _release.AllocatePendingAsync(T);
        Assert.Equal((5m, 2m), StockOf(owner, w2));
    }

    [SqlFact]
    public async Task StockHold_Preview_ThenSplitNow_ReleasesTwoParts()
    {
        var (owner, w1, w2) = NewOwner(1, 2);
        var orderId = await NewOrderAsync(owner, 3);   // no single warehouse has 3
        var held = await _release.ReleaseAsync(T, owner, orderId, null, null);
        Assert.Equal("AwaitingSplitDecision", held.HoldReason);

        var p = await _release.PreviewAsync(T, owner, orderId);
        Assert.True(p.CurrentPlan.IsHold);
        Assert.NotNull(p.SplitPlan);
        Assert.False(p.SplitPlan!.IsHold);

        var r = await _release.ResolveStockHoldAsync(T, owner, orderId, p.Version, split: true, null);

        Assert.True(r.Released, r.Message ?? r.HoldReason);
        Assert.Equal("InFulfillment", Status(orderId));
        var parts = await _release.GetFulfillmentAsync(T, owner, orderId);
        Assert.Equal(new[] { w1, w2 }, parts.Select(x => x.WarehouseId));
        Assert.All(parts, x => Assert.Equal("Allocated", x.SoStatus));
        using var c = _db.Open();
        Assert.Equal(0, c.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM oms.ChannelOrderHolds WHERE ChannelOrderId = @orderId AND Status = 'Open'", new { orderId }));

        // A stale version is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _release.ResolveStockHoldAsync(T, owner, orderId, p.Version, split: true, null));
    }

    [SqlFact]
    public async Task StockHold_RetryJob_ReleasesWhenStockArrives()
    {
        var (owner, _, w2) = NewOwner(0, 0);
        var orderId = await NewOrderAsync(owner, 2);
        Assert.Equal("InsufficientStock", (await _release.ReleaseAsync(T, owner, orderId, null, null)).HoldReason);

        using (var c = _db.Open())
        {
            c.Execute(@"UPDATE oms.ChannelOrderHolds SET CreatedAt = DATEADD(HOUR, -1, CreatedAt), UpdatedAt = DATEADD(HOUR, -1, SYSUTCDATETIME())
                        WHERE ChannelOrderId = @orderId", new { orderId });
            c.Execute(@"UPDATE s SET QuantityOnHand = 4 FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
                        WHERE s.OwnerId = @owner AND l.WarehouseId = @w2", new { owner, w2 });
        }

        await _release.RetryStockHoldsAsync(T);

        Assert.Equal("InFulfillment", Status(orderId));
        Assert.Equal(w2, Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId)).WarehouseId);
        Assert.Equal((4m, 2m), StockOf(owner, w2));
    }

    [SqlFact]
    public async Task StockHold_RetryJob_StillShort_KeepsHoldAndTouchesIt()
    {
        var (owner, _, _) = NewOwner(0, 0);
        var orderId = await NewOrderAsync(owner, 2);
        Assert.Equal("InsufficientStock", (await _release.ReleaseAsync(T, owner, orderId, null, null)).HoldReason);
        using (var c = _db.Open())
            c.Execute(@"UPDATE oms.ChannelOrderHolds SET CreatedAt = DATEADD(HOUR, -1, CreatedAt), UpdatedAt = DATEADD(HOUR, -1, SYSUTCDATETIME())
                        WHERE ChannelOrderId = @orderId", new { orderId });

        await _release.RetryStockHoldsAsync(T);

        Assert.Equal("OnHold", Status(orderId));
        using var c2 = _db.Open();
        var touched = c2.ExecuteScalar<DateTime>(
            "SELECT MAX(UpdatedAt) FROM oms.ChannelOrderHolds WHERE ChannelOrderId = @orderId AND Status = 'Open'", new { orderId });
        Assert.True(touched > DateTime.UtcNow.AddMinutes(-5));
    }

    [SqlFact]
    public async Task Cancel_NotPicked_StopsSalesOrder_OrderCancelled_StockFreed()
    {
        var (owner, _, w2) = NewOwner(0, 5);
        var orderId = await NewOrderAsync(owner, 2);
        Assert.True((await _release.ReleaseAsync(T, owner, orderId, null, null)).Released);
        Assert.Equal((5m, 2m), StockOf(owner, w2));

        await CancelOrderAsync(owner, orderId);
        var progress = await _cancel.ProcessAsync(T, owner, orderId, null);

        Assert.Equal("Cancelled", progress.OrderStatus);
        Assert.Equal(1, progress.Stopped);
        Assert.Equal("Cancelled", Status(orderId));
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        Assert.Equal("Cancelled", fo.SoStatus);
        Assert.Equal("Stopped", fo.WmsCancelResult);
        Assert.Equal((5m, 0m), StockOf(owner, w2));
    }

    [SqlFact]
    public async Task Cancel_AlreadyShipped_OrderGoesBackToFulfilment()
    {
        var (owner, _, _) = NewOwner(0, 5);
        var orderId = await NewOrderAsync(owner, 1);
        Assert.True((await _release.ReleaseAsync(T, owner, orderId, null, null)).Released);
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        using (var c = _db.Open())
            c.Execute("UPDATE outbound.SalesOrders SET Status = 'Shipped' WHERE Id = @id", new { id = fo.SalesOrderId });

        await CancelOrderAsync(owner, orderId);
        var progress = await _cancel.ProcessAsync(T, owner, orderId, null);

        Assert.Equal(1, progress.Shipping);
        Assert.NotEqual("CancelRequested", Status(orderId));
        Assert.NotEqual("Cancelled", Status(orderId));
        Assert.Equal("AlreadyShipped", Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId)).WmsCancelResult);
    }

    private async Task<(Guid Owner, Guid W2, Guid OrderId, Guid FoId, Guid User)> PickedAndCancelRequestedAsync()
    {
        var (owner, _, w2) = NewOwner(0, 5);
        var user = NewUser();
        var orderId = await NewOrderAsync(owner, 2);
        Assert.True((await _release.ReleaseAsync(T, owner, orderId, null, null)).Released);
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));

        // The pick itself is done in SQL: PickTaskService.SubmitAsync spans several
        // connections in one scope, which needs MSDTC (Windows only). The rows
        // below are what a full pick leaves behind.
        using (var c = _db.Open())
            c.Execute(@"DECLARE @task UNIQUEIDENTIFIER = NEWID();
                INSERT outbound.PickTasks (Id, PickNumber, SalesOrderId, Status, GeneratedAt, GeneratedBy,
                    StartedAt, StartedBy, CompletedAt, CompletedBy, CreatedAt)
                VALUES (@task, 'PICK-T-' + LEFT(CONVERT(VARCHAR(36), @task), 8), @so, 'Picked', SYSUTCDATETIME(), @user,
                    SYSUTCDATETIME(), @user, SYSUTCDATETIME(), @user, SYSUTCDATETIME());
                INSERT outbound.PickTaskLines (Id, PickTaskId, LineNumber, OrderAllocationId, StockId, ProductId, OwnerId, UomId,
                    LocationId, ExpectedQuantity, PickedQuantity, LineStatus, CreatedAt)
                SELECT NEWID(), @task, ROW_NUMBER() OVER (ORDER BY oa.Id), oa.Id, oa.StockId, s.ProductId, s.OwnerId, s.UomId,
                    s.LocationId, oa.AllocatedQuantity, oa.AllocatedQuantity, 'Picked', SYSUTCDATETIME()
                FROM outbound.OrderAllocations oa JOIN inventory.Stock s ON s.Id = oa.StockId
                JOIN outbound.SalesOrderLines sol ON sol.Id = oa.SalesOrderLineId
                WHERE sol.SalesOrderId = @so AND oa.Status = 'Active';
                UPDATE s SET QuantityOnHand = s.QuantityOnHand - oa.AllocatedQuantity,
                             QuantityAllocated = s.QuantityAllocated - oa.AllocatedQuantity
                FROM inventory.Stock s JOIN outbound.OrderAllocations oa ON oa.StockId = s.Id
                JOIN outbound.SalesOrderLines sol ON sol.Id = oa.SalesOrderLineId
                WHERE sol.SalesOrderId = @so AND oa.Status = 'Active';
                UPDATE sol SET PickedQuantity = sol.AllocatedQuantity, AllocatedQuantity = 0
                FROM outbound.SalesOrderLines sol WHERE sol.SalesOrderId = @so;
                UPDATE oa SET Status = 'Picked', PickedAt = SYSUTCDATETIME(), PickedBy = @user
                FROM outbound.OrderAllocations oa JOIN outbound.SalesOrderLines sol ON sol.Id = oa.SalesOrderLineId
                WHERE sol.SalesOrderId = @so AND oa.Status = 'Active';
                UPDATE outbound.SalesOrders SET Status = 'Picked' WHERE Id = @so;",
                new { so = fo.SalesOrderId, user });
        Assert.Equal((3m, 0m), StockOf(owner, w2));

        await CancelOrderAsync(owner, orderId);
        var progress = await _cancel.ProcessAsync(T, owner, orderId, user);
        Assert.Equal("CancelRequested", progress.OrderStatus);
        Assert.Equal(1, progress.Waiting);
        return (owner, w2, orderId, fo.Id, user);
    }

    [SqlFact]
    public async Task Cancel_Picked_WaitsForPerson_ReturnToStockPutsGoodsBack()
    {
        var (owner, w2, orderId, foId, user) = await PickedAndCancelRequestedAsync();

        var progress = await _cancel.ReturnToStockAsync(T, owner, foId, user);

        Assert.Equal("Cancelled", progress.OrderStatus);
        Assert.Equal("Cancelled", Status(orderId));
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        Assert.Equal("ReturnedToStock", fo.WmsCancelResult);
        Assert.Equal("Cancelled", fo.SoStatus);
        Assert.Equal((5m, 0m), StockOf(owner, w2));
        using var c = _db.Open();
        Assert.Equal(2m, c.ExecuteScalar<decimal>(
            @"SELECT SUM(m.QuantityDelta) FROM inventory.StockMovements m
              WHERE m.MovementType = 'Return' AND m.ReferenceType = 'SalesOrderCancel' AND m.ReferenceId = @so",
            new { so = fo.SalesOrderId }));
    }

    [SqlFact]
    public async Task Cancel_Picked_Refuse_ShipsAnyway()
    {
        var (owner, w2, orderId, foId, user) = await PickedAndCancelRequestedAsync();

        var progress = await _cancel.RefuseAsync(T, owner, foId, user);

        Assert.Equal(1, progress.Shipping);
        Assert.Equal("InFulfillment", Status(orderId));
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        Assert.Equal("Refused", fo.WmsCancelResult);
        Assert.Equal("Picked", fo.SoStatus);
        Assert.Equal((3m, 0m), StockOf(owner, w2));
    }

    [SqlFact]
    public async Task Settings_SaveAndRead_OwnerAndShop()
    {
        var (owner, _, _) = NewOwner(0, 1);
        var orderId = await NewOrderAsync(owner, 1);   // creates the manual-entry shop for this owner
        var repo = _db.Repos.Dispatch(T);

        var before = await repo.GetSettingsAsync(owner);
        Assert.Equal("HoldForDecision", before.IncompleteStockMode);
        Assert.True(before.AutoAllocate);
        var shop = Assert.Single(before.Shops);
        Assert.False(string.IsNullOrEmpty(shop.Name));

        await repo.SaveOwnerSettingsAsync(owner, "AutoSplit", false, null);
        Assert.True(await repo.SaveShopSettingsAsync(owner, shop.Id, "HoldForDecision", true, null));
        Assert.False(await repo.SaveShopSettingsAsync(_db.OwnerB, shop.Id, "AutoSplit", true, null));   // other Owner's shop

        var after = await repo.GetSettingsAsync(owner);
        Assert.Equal("AutoSplit", after.IncompleteStockMode);
        Assert.False(after.AutoAllocate);
        Assert.Equal("HoldForDecision", Assert.Single(after.Shops).IncompleteStockMode);
        Assert.True(after.Shops[0].AllowSplitShipment);
        Assert.Equal("Received", Status(orderId));
    }

    private sealed class FixedModules(TenantModules m) : ITenantModuleReader
    {
        public Task<TenantModules> GetAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(m);
        public void Invalidate(Guid tenantId) { }
    }

    [SqlFact]
    public async Task OmsOnlyTenant_CannotSendToOurWarehouse()
    {
        var (owner, _, _) = NewOwner(0, 5);
        var orderId = await NewOrderAsync(owner, 1);
        var tc = _db.TenantConnections;
        var salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(tc), new NoopAllocation(),
            new PickTaskRepositoryFactory(tc), NullLogger<SalesOrderService>.Instance);
        var omsOnly = new OrderReleaseService(_db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance,
            modules: new FixedModules(new TenantModules(Wms: false, Oms: true)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => omsOnly.ReleaseAsync(T, owner, orderId, null, null));
        Assert.Equal(OrderReleaseService.NoWmsMessage, ex.Message);
        Assert.Equal("Received", Status(orderId));
        Assert.Empty(await _release.GetFulfillmentAsync(T, owner, orderId));
    }

    private sealed class NoopAllocation : IAllocationService
    {
        public Task<AllocationResult> AllocateAsync(Guid tenantId, Guid salesOrderId, string? strategyName, Guid currentUserId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<AllocationResult> AllocateWithStrategyAsync(Guid tenantId, Guid salesOrderId, Guid? strategyId, Guid currentUserId, bool fullOnly, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ReleaseAllForSalesOrderAsync(Guid tenantId, Guid salesOrderId, string reason, Guid currentUserId, CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
