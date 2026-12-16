using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Carriers;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.Returns;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Returns on a real database: parcel back to sender → RTS request → received with grade +
// location → stock written once (movement Return) → request completed; buyer return from a
// shipped order; cancel puts the order back; an interrupted restock is finished without
// writing stock twice.
[Collection("oms-db")]
public sealed class ReturnsTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;
    private readonly CarrierShippingService _carriers;
    private readonly ReturnService _returns;

    public ReturnsTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(db.TenantConnections), new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections), NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance);
        _carriers = new CarrierShippingService(db.Repos, Array.Empty<ICarrierAdapter>(), new NoProtector(), new NoLabels(),
            NullLogger<CarrierShippingService>.Instance);
        _returns = new ReturnService(db.Repos, new StockRepositoryFactory(db.TenantConnections), NullLogger<ReturnService>.Instance);
    }

    private sealed record World(Guid Owner, string Tag, Guid Storage, Guid ReturnsBin);

    private async Task<World> NewWorldAsync()
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        Guid storage = Guid.NewGuid(), bin = Guid.NewGuid();
        var rp = _db.ReserveProduct(owner);
        c.Execute(@"DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
                    DECLARE @wh UNIQUEIDENTIFIER = NEWID(), @zone UNIQUEIDENTIFIER = NEWID(), @rz UNIQUEIDENTIFIER = NEWID();
                    INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'RT-' + @tag, N'Owner ' + @tag, 'Customer3PL');" + OmsDbFixture.OwnerProductSql + @"

                    INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, 'RW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@rz, @wh, 'RET', N'Returns', 'Returns', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@storage, @wh, @zone, 'A-01', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@bin, @wh, @rz, 'RET-01', SYSUTCDATETIME());
                    INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @storage, @product, @owner, @ea, 100, 0, SYSUTCDATETIME());
                    INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
            new { owner, tag, product = rp.Id, pcode = rp.Code, storage, bin });
        var ship = _db.Repos.Shipping(T);
        var own = (await ship.GetCarriersAsync()).Single(x => x.Code == "OWN");
        await ship.SaveAccountAsync(new CarrierAccountSave(null, own.Id, owner, "RA-" + tag, "บัญชี " + tag, true, "Owner", true, true, null, false), null);
        return new World(owner, tag, storage, bin);
    }

    private async Task<Guid> ReleasedOrderAsync(World w, decimal qty)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = w.Owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = "ผู้รับ " + w.Tag, RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductFor(w.Owner).Id, ProductCode = _db.ProductFor(w.Owner).Code, Quantity = qty, UnitPrice = 100 } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Message)));
        Assert.True((await _release.ReleaseAsync(T, w.Owner, r.OrderId!.Value, null, null)).Released);
        return r.OrderId!.Value;
    }

    private decimal OnHand(World w, Guid location) => _db.Open().ExecuteScalar<decimal?>(
        "SELECT SUM(QuantityOnHand) FROM inventory.Stock WHERE LocationId = @location AND OwnerId = @owner AND ProductId = @p",
        new { location, owner = w.Owner, p = _db.ProductFor(w.Owner).Id }) ?? 0;

    private string OrderStatus(Guid id) => _db.Open().ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE Id = @id", new { id })!;

    private void MarkShipped(Guid orderId) => _db.Open().Execute(
        @"UPDATE oms.FulfillmentOrders SET Status = 'Shipped', ShippedAt = SYSUTCDATETIME() WHERE ChannelOrderId = @orderId;
          UPDATE oms.ChannelOrders SET Status = 'Shipped' WHERE Id = @orderId;", new { orderId });

    [SqlFact]
    public async Task ParcelReturnedToSender_BecomesRts_ReceivedSellable_BackInStockOnce()
    {
        var w = await NewWorldAsync();
        var orderId = await ReleasedOrderAsync(w, 2);
        await _carriers.RunAsync(T);
        MarkShipped(orderId);
        var parcel = Assert.Single(await _db.Repos.Integration(T).GetParcelsForOrderAsync(w.Owner, orderId));
        Assert.True(await _db.Repos.Shipping(T).UpdateCarrierParcelAsync(w.Owner, parcel.Id, "RTS" + w.Tag, "ReturnedToSender"));

        await _returns.RunAsync(T);
        await _returns.RunAsync(T);   // no second request for the same parcel
        var repo = _db.Repos.Returns(T);
        var row = Assert.Single(await repo.GetListAsync(new ReturnFilter(w.Owner, "all", null)));
        Assert.Equal(("RTS", "InTransit", 2m), (row.ReturnType, row.Status, row.ExpectedQty));
        Assert.Equal("ReturnRequested", OrderStatus(orderId));
        Assert.Equal(row.Id, await repo.FindAsync(w.Owner, "RTS" + w.Tag));   // scan the tracking number

        var detail = (await repo.GetDetailAsync(w.Owner, row.Id))!;
        var line = Assert.Single(detail.Lines);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _returns.ReceiveAsync(T, w.Owner,
            new ReturnReceiveRequest(row.Id, null, new[] { new ReturnReceiveLine(line.Id, 3, "Sellable", "Restock", w.Storage, null) }), null));

        var before = OnHand(w, w.Storage);
        await _returns.ReceiveAsync(T, w.Owner, new ReturnReceiveRequest(row.Id, "RTS" + w.Tag, new[]
        {
            new ReturnReceiveLine(line.Id, 2, "Sellable", "Restock", w.Storage, null),
        }), null);
        await _returns.RunAsync(T);
        Assert.Equal(before + 2, OnHand(w, w.Storage));
        detail = (await repo.GetDetailAsync(w.Owner, row.Id))!;
        Assert.Equal("Completed", detail.Header.Status);
        Assert.NotNull(Assert.Single(detail.Received).RestockedAt);
        Assert.Equal("Returned", OrderStatus(orderId));
        Assert.Equal(1, _db.Open().ExecuteScalar<int>(
            @"SELECT COUNT(*) FROM inventory.StockMovements m JOIN returns.ReturnReceiptLines x ON x.Id = m.ReferenceId
              JOIN returns.ReturnReceipts rc ON rc.Id = x.ReturnReceiptId
              WHERE m.ReferenceType = 'ReturnReceiptLine' AND m.MovementType = 'Return' AND rc.ReturnRequestId = @id", new { id = row.Id }));
    }

    [SqlFact]
    public async Task BuyerReturn_PartialDamaged_ThenCancelOther_PutsOrderBack()
    {
        var w = await NewWorldAsync();
        var repo = _db.Repos.Returns(T);
        var o1 = await ReleasedOrderAsync(w, 3);
        Assert.Null(await repo.CreateFromOrderAsync(w.Owner, o1, "ไม่ชอบ", null, null));   // not shipped yet
        MarkShipped(o1);
        Assert.Null(await repo.CreateFromOrderAsync(_db.OwnerB, o1, null, null, null));     // other Owner
        var id = (await repo.CreateFromOrderAsync(w.Owner, o1, "ไซซ์ไม่พอดี", "BR" + w.Tag, null))!.Value;
        Assert.Equal("ReturnRequested", OrderStatus(o1));

        var line = Assert.Single((await repo.GetDetailAsync(w.Owner, id))!.Lines);
        Assert.Equal(3m, line.ExpectedQuantity);
        // Unsellable goods may not go into a sellable zone, nor sellable goods into the returns bin.
        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => _returns.ReceiveAsync(T, w.Owner,
            new ReturnReceiveRequest(id, null, new[] { new ReturnReceiveLine(line.Id, 1, "Damaged", "DamagedHold", w.Storage, null) }), null));
        Assert.Contains("โซนรับคืน", wrong.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _returns.ReceiveAsync(T, w.Owner,
            new ReturnReceiveRequest(id, null, new[] { new ReturnReceiveLine(line.Id, 1, "Sellable", "Restock", w.ReturnsBin, null) }), null));
        Assert.Equal(0m, OnHand(w, w.ReturnsBin));   // refused attempts write nothing
        Assert.Empty((await repo.GetDetailAsync(w.Owner, id))!.Received);
        await _returns.ReceiveAsync(T, w.Owner, new ReturnReceiveRequest(id, null, new[]
        {
            new ReturnReceiveLine(line.Id, 1, "Damaged", "DamagedHold", w.ReturnsBin, "กล่องแตก"),
        }), null);
        Assert.Equal(1m, OnHand(w, w.ReturnsBin));
        Assert.Equal("Completed", (await repo.GetDetailAsync(w.Owner, id))!.Header.Status);
        Assert.Equal("Returned", OrderStatus(o1));

        // A second order: return opened then cancelled → back to Shipped.
        var o2 = await ReleasedOrderAsync(w, 1);
        MarkShipped(o2);
        var id2 = (await repo.CreateFromOrderAsync(w.Owner, o2, null, null, null))!.Value;
        Assert.True(await repo.CancelAsync(w.Owner, id2, null));
        Assert.False(await repo.CancelAsync(w.Owner, id2, null));
        Assert.Equal("Shipped", OrderStatus(o2));
    }

    [SqlFact]
    public async Task InterruptedRestock_FinishedWithoutWritingStockTwice()
    {
        var w = await NewWorldAsync();
        var repo = _db.Repos.Returns(T);
        var o = await ReleasedOrderAsync(w, 1);
        MarkShipped(o);
        var id = (await repo.CreateFromOrderAsync(w.Owner, o, null, null, null))!.Value;
        var detail = (await repo.GetDetailAsync(w.Owner, id))!;
        await repo.ReceiveAsync(w.Owner, id, detail.WarehouseId!.Value, null,
            new[] { new ReturnReceiveLine(detail.Lines[0].Id, 1, "Sellable", "Restock", w.Storage, null) }, null);

        // Stock written, then "crash" before the line is marked.
        var pending = Assert.Single(await repo.GetLinesToRestockAsync(1000), x => x.OwnerId == w.Owner);
        var before = OnHand(w, w.Storage);
        await new StockRepositoryFactory(_db.TenantConnections).For(T).UpsertOnHandAsync(
            new WMS.Common.Inventory.StockKey(w.Storage, _db.ProductFor(w.Owner).Id, null, null, w.Owner, pending.UomId), 1,
            new WMS.Common.Inventory.StockMovementContext(WMS.Common.Inventory.StockMovementType.Return, null, "ReturnReceiptLine", pending.Id));

        await _returns.RunAsync(T);
        Assert.Equal(before + 1, OnHand(w, w.Storage));
        Assert.Equal("Completed", (await repo.GetDetailAsync(w.Owner, id))!.Header.Status);
    }

    private sealed class NoProtector : ISecretProtector
    {
        public byte[] Protect(string plaintext) => throw new NotSupportedException();
        public string Unprotect(byte[] ciphertext) => throw new NotSupportedException();
    }

    private sealed class NoLabels : ILabelFileStore
    {
        public Task<Guid> SaveAsync(Guid tenantId, Guid parcelId, PlatformLabel label, CancellationToken ct) => throw new NotSupportedException();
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
