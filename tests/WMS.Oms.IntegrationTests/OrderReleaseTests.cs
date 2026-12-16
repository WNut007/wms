using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Sending channel orders into WMS against a real database: warehouse choice,
// hold on split, auto split with COD on the first parcel, sales orders created
// through SalesOrderService, and the status sync back from WMS.
[Collection("oms-db")]
public sealed class OrderReleaseTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;

    public OrderReleaseTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(
            new SalesOrderRepositoryFactory(db.TenantConnections),
            new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections),
            NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance);
    }

    // A fresh Owner with two warehouses (W1 preferred) and stock W1 = 1, W2 = 5.
    private (Guid Owner, Guid W1, Guid W2) NewOwnerWithStock()
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var w1 = Guid.NewGuid();
        var w2 = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        var rp = _db.ReserveProduct(owner);
        c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, @code, N'Owner ' + @tag, 'Customer3PL');" + OmsDbFixture.OwnerProductSql + @"
                    --",
            new { owner, code = "R-" + tag, tag, product = rp.Id, pcode = rp.Code });
        var ea = c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'");
        foreach (var (wh, prio, qty) in new[] { (w1, 1, 1m), (w2, 2, 5m) })
        {
            c.Execute(@"DECLARE @zone UNIQUEIDENTIFIER = NEWID(), @loc UNIQUEIDENTIFIER = NEWID();
                        INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, @whCode, N'คลังทดสอบ', 1, SYSUTCDATETIME());
                        INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                        INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'A-01', SYSUTCDATETIME());
                        INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @loc, @product, @owner, @ea, @qty, 0, SYSUTCDATETIME());
                        INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, @prio);",
                new { wh, whCode = $"W{prio}-{tag}", product = _db.ProductFor(owner).Id, owner, ea, qty, prio });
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

    private string Status(Guid orderId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId })!;
    }

    [SqlFact]
    public async Task Release_SingleWarehouse_CreatesOpenSalesOrder()
    {
        var (owner, _, w2) = NewOwnerWithStock();
        var orderId = await NewOrderAsync(owner, 2);

        var r = await _release.ReleaseAsync(T, owner, orderId, null, null);

        Assert.True(r.Released, r.Message ?? r.HoldReason);
        Assert.Equal("InFulfillment", Status(orderId));
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));
        Assert.Equal(w2, fo.WarehouseId);            // W1 has only 1
        Assert.Equal("SentToWms", fo.Status);
        Assert.Equal("Open", fo.SoStatus);
        Assert.Equal(r.SalesOrderNumbers.Single(), fo.SoNumber);

        using var c = _db.Open();
        var so = c.QuerySingle<(Guid CustomerId, Guid WarehouseId, DateTime? ShipByDeadline, string? Notes)>(
            "SELECT CustomerId, WarehouseId, ShipByDeadline, Notes FROM outbound.SalesOrders WHERE Id = @id", new { id = fo.SalesOrderId });
        var shopCustomer = c.ExecuteScalar<Guid>(
            "SELECT s.DefaultCustomerId FROM oms.ChannelOrders o JOIN oms.Shops s ON s.Id = o.ShopId WHERE o.Id = @orderId", new { orderId });
        Assert.Equal(shopCustomer, so.CustomerId);
        Assert.Equal(w2, so.WarehouseId);
        Assert.NotNull(so.ShipByDeadline);
        Assert.Contains(fo.FulfillmentNumber, so.Notes);
        var unlinked = c.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM oms.FulfillmentOrderLines WHERE FulfillmentOrderId = @id AND SalesOrderLineId IS NULL", new { id = fo.Id });
        Assert.Equal(0, unlinked);
        var soQty = c.ExecuteScalar<decimal>("SELECT SUM(OrderedQuantity) FROM outbound.SalesOrderLines WHERE SalesOrderId = @id", new { id = fo.SalesOrderId });
        Assert.Equal(2, soQty);

        // A second release is refused: the order is no longer new.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _release.ReleaseAsync(T, owner, orderId, null, null));
    }

    [SqlFact]
    public async Task Release_NeedsSplit_HoldsThenAutoSplitsWithCodOnFirstParcel()
    {
        var (owner, w1, w2) = NewOwnerWithStock();
        var first = await NewOrderAsync(owner, 2);   // takes 2 of W2's 5 (not yet allocated in WMS)
        Assert.True((await _release.ReleaseAsync(T, owner, first, null, null)).Released);

        var orderId = await NewOrderAsync(owner, 4);   // COD 400; W1 1 + W2 3 free = 4, no single warehouse
        var held = await _release.ReleaseAsync(T, owner, orderId, null, null);
        Assert.Equal("AwaitingSplitDecision", held.HoldReason);
        Assert.Equal("OnHold", Status(orderId));

        using (var c = _db.Open())
            c.Execute("INSERT oms.OwnerSettings (OwnerId, IncompleteStockMode) VALUES (@owner, 'AutoSplit')", new { owner });
        var detail = await _orders.GetDetailAsync(T, owner, orderId);
        await _orders.ReleaseAsync(T, owner, orderId, detail!.Header.Version, null);   // back to Received

        var r = await _release.ReleaseAsync(T, owner, orderId, null, null);
        Assert.True(r.Released, r.Message ?? r.HoldReason);
        Assert.Equal(2, r.SalesOrderNumbers.Count);
        var parts = await _release.GetFulfillmentAsync(T, owner, orderId);
        Assert.Equal(new[] { w1, w2 }, parts.Select(p => p.WarehouseId));
        Assert.Equal(new[] { 1m, 3m }, parts.Select(p => p.TotalQuantity));
        Assert.Equal(new[] { 400m, 0m }, parts.Select(p => p.CodAmount));

        // Nothing left: a third order is held for stock.
        var third = await NewOrderAsync(owner, 1);
        Assert.Equal("InsufficientStock", (await _release.ReleaseAsync(T, owner, third, null, null)).HoldReason);
    }

    [SqlFact]
    public async Task Sync_FollowsSalesOrderStatus()
    {
        var (owner, _, _) = NewOwnerWithStock();
        var orderId = await NewOrderAsync(owner, 1);
        Assert.True((await _release.ReleaseAsync(T, owner, orderId, null, null)).Released);
        var fo = Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId));

        using (var c = _db.Open())
            c.Execute("UPDATE outbound.SalesOrders SET Status = 'Picking' WHERE Id = @id", new { id = fo.SalesOrderId });
        await _release.SyncFromWmsAsync(T);
        Assert.Equal("Picking", Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId)).Status);
        Assert.Equal("InFulfillment", Status(orderId));

        using (var c = _db.Open())
            c.Execute("UPDATE outbound.SalesOrders SET Status = 'Shipped' WHERE Id = @id", new { id = fo.SalesOrderId });
        Assert.True(await _release.SyncFromWmsAsync(T) >= 1);
        Assert.Equal("Shipped", Assert.Single(await _release.GetFulfillmentAsync(T, owner, orderId)).Status);
        Assert.Equal("Shipped", Status(orderId));
        var detail = await _orders.GetDetailAsync(T, owner, orderId);
        Assert.Contains(detail!.History, h => h.ToStatus == "Shipped" && h.Source == "System");
    }

    [SqlFact]
    public async Task Release_OtherOwnersOrder_NotFound()
    {
        var (owner, _, _) = NewOwnerWithStock();
        var orderId = await NewOrderAsync(owner, 1);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _release.ReleaseAsync(T, _db.OwnerB, orderId, null, null));
        Assert.Equal("Received", Status(orderId));
    }

    private sealed class NoAllocation : IAllocationService
    {
        public Task<AllocationResult> AllocateAsync(Guid tenantId, Guid salesOrderId, string? strategyName, Guid currentUserId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<AllocationResult> AllocateWithStrategyAsync(Guid tenantId, Guid salesOrderId, Guid? strategyId, Guid currentUserId, bool fullOnly, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ReleaseAllForSalesOrderAsync(Guid tenantId, Guid salesOrderId, string reason, Guid currentUserId, CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
