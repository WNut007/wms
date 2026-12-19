using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// SKU mapping against a real database: pack / bundle SKUs used in orders and
// exploded into WMS lines, remapping keeps old orders' meaning, an order held
// on an unmapped item goes back to Received once it is mapped, auto-match by
// product code, and Owner isolation.
[Collection("oms-db")]
public sealed class SkuMappingTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;
    private readonly SkuMappingService _skus;

    public SkuMappingTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(
            new SalesOrderRepositoryFactory(db.TenantConnections),
            new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections),
            NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance);
        _skus = new SkuMappingService(db.Repos, _orders, NullLogger<SkuMappingService>.Instance);
    }

    private sealed record World(Guid Owner, string Tag, Guid P1, string P1Code, Guid P2, string P2Code, Guid Ea, Guid Warehouse);

    // Fresh Owner, two of its products, one warehouse with 100 of each.
    private World NewWorld()
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        var ea = c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'");
        var cat = c.ExecuteScalar<Guid>("SELECT TOP 1 Id FROM master.ProductCategories WHERE Code = 'TEST'");
        var (p1, p2, wh) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'S-' + @tag, N'Owner ' + @tag, 'Customer3PL');
                    INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId) VALUES
                        (@p1, 'SOAP-' + @tag, N'สบู่', @cat, @ea, 'Active', @owner, (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA')),
                        (@p2, 'SHAM-' + @tag, N'แชมพู', @cat, @ea, 'Active', @owner, (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA'));
                    DECLARE @zone UNIQUEIDENTIFIER = NEWID(), @loc UNIQUEIDENTIFIER = NEWID();
                    INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, 'SW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'A-01', SYSUTCDATETIME());
                    INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt) VALUES
                        (NEWID(), @loc, @p1, @owner, @ea, 100, 0, SYSUTCDATETIME()),
                        (NEWID(), @loc, @p2, @owner, @ea, 100, 0, SYSUTCDATETIME());
                    INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
            new { owner, tag, ea, cat, p1, p2, wh });
        return new World(owner, tag, p1, "SOAP-" + tag, p2, "SHAM-" + tag, ea, wh);
    }

    private async Task<CreateOrderResult> OrderAsync(Guid owner, string code, decimal qty) =>
        await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5),
            RecipientName = "ผู้รับ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ",
            PaymentMethod = "Prepaid",
            Lines = { new OffPlatformOrderLineRequest { ProductCode = code, Quantity = qty, UnitPrice = 100 } },
        }, null);

    private async Task<SkuItemDetail> DetailAsync(Guid owner, Guid itemId) =>
        (await _skus.GetDetailAsync(T, owner, itemId))!;

    [SqlFact]
    public async Task BundleSku_UsedInOrder_ExplodesIntoWarehouseLines()
    {
        var w = NewWorld();
        var sku = "SET-" + w.Tag;
        var itemId = await _skus.CreateSellerSkuAsync(T, w.Owner, sku, "ชุดของขวัญ", 199, null);
        var item = await DetailAsync(w.Owner, itemId);
        Assert.Equal("Unmapped", item.Item.MappingStatus);

        // Not usable until it is mapped.
        Assert.False((await OrderAsync(w.Owner, sku, 1)).Ok);

        await _skus.SaveAsync(T, w.Owner, itemId, item.Item.Version, new SkuMappingInput("Bundle", null, null, null, new[]
        {
            new SkuComponentInput(w.P1, w.Ea, 2, false),
            new SkuComponentInput(w.P2, w.Ea, 1, true),
        }), null);
        item = await DetailAsync(w.Owner, itemId);
        Assert.Equal("Mapped", item.Item.MappingStatus);
        Assert.Equal(2, item.Components.Count);

        var o = await OrderAsync(w.Owner, sku, 3);
        Assert.True(o.Ok, string.Join("; ", o.Problems.Select(p => p.Message)));
        using (var c = _db.Open())
        {
            var line = c.QuerySingle<(Guid? ChannelItemId, Guid? SkuMappingId, string SellerSku)>(
                "SELECT ChannelItemId, SkuMappingId, SellerSku FROM oms.ChannelOrderLines WHERE ChannelOrderId = @id", new { id = o.OrderId });
            Assert.Equal(itemId, line.ChannelItemId);
            Assert.Equal(item.Item.MappingId, line.SkuMappingId);
            Assert.Equal(sku, line.SellerSku);
        }
        var detail = await _orders.GetDetailAsync(T, w.Owner, o.OrderId!.Value);
        Assert.Equal(sku, detail!.Lines.Single().ProductCode);
        Assert.Equal("ชุด", detail.Lines.Single().UomCode);

        var r = await _release.ReleaseAsync(T, w.Owner, o.OrderId!.Value, null, null);
        Assert.True(r.Released, r.Message ?? r.HoldReason);
        using (var c = _db.Open())
        {
            var so = c.Query<(Guid ProductId, decimal Qty)>(
                @"SELECT sol.ProductId, sol.OrderedQuantity FROM outbound.SalesOrderLines sol
                  JOIN outbound.SalesOrders s ON s.Id = sol.SalesOrderId WHERE s.SoNumber = @n", new { n = r.SalesOrderNumbers.Single() })
                .ToDictionary(x => x.ProductId, x => x.Qty);
            Assert.Equal(6m, so[w.P1]);
            Assert.Equal(3m, so[w.P2]);
        }
    }

    [SqlFact]
    public async Task Remap_NewOrdersUseNewMapping_OldOrdersKeepTheirs()
    {
        var w = NewWorld();
        var sku = "PACK-" + w.Tag;
        var itemId = await _skus.CreateSellerSkuAsync(T, w.Owner, sku, "สบู่แพ็ก", null, null);
        var v = (await DetailAsync(w.Owner, itemId)).Item.Version;
        await _skus.SaveAsync(T, w.Owner, itemId, v, new SkuMappingInput("Single", w.P1, w.Ea, 1, Array.Empty<SkuComponentInput>()), null);
        var first = await OrderAsync(w.Owner, sku, 2);

        var d = await DetailAsync(w.Owner, itemId);
        await _skus.SaveAsync(T, w.Owner, itemId, d.Item.Version, new SkuMappingInput("Single", w.P1, w.Ea, 6, Array.Empty<SkuComponentInput>()), null);
        var second = await OrderAsync(w.Owner, sku, 2);

        // Stale version is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _skus.SaveAsync(T, w.Owner, itemId, d.Item.Version,
            new SkuMappingInput("Single", w.P1, w.Ea, 3, Array.Empty<SkuComponentInput>()), null));

        var fulfillment = _db.Repos.Fulfillment(T);
        Assert.Equal(2m, (await fulfillment.GetRoutingLinesAsync(w.Owner, first.OrderId!.Value)).Single().Quantity);
        Assert.Equal(12m, (await fulfillment.GetRoutingLinesAsync(w.Owner, second.OrderId!.Value)).Single().Quantity);

        d = await DetailAsync(w.Owner, itemId);
        Assert.Equal(2, d.History.Count);
        Assert.Equal(new[] { "Active", "Superseded" }, d.History.Select(h => h.Status));
        Assert.All(d.History.Skip(1), h => Assert.NotNull(h.EffectiveTo));
    }

    [SqlFact]
    public async Task UnmappedItem_HoldsOrder_MappingSendsItBackToReceived()
    {
        var w = NewWorld();
        var o = await OrderAsync(w.Owner, w.P1Code, 1);
        Assert.True(o.Ok);
        var orderId = o.OrderId!.Value;

        // Simulate a platform item nobody mapped yet: point the line at it.
        Guid itemId;
        using (var c = _db.Open())
        {
            itemId = Guid.NewGuid();
            c.Execute(@"INSERT oms.ChannelItems (Id, ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName, MappingStatus)
                        SELECT @itemId, ShopId, 'EXT-' + @tag, 'V1', 'PLAT-' + @tag, N'สบู่จากแพลตฟอร์ม', 'Unmapped'
                        FROM oms.ChannelOrders WHERE Id = @orderId;
                        UPDATE oms.ChannelOrderLines SET ChannelItemId = @itemId, SkuMappingId = NULL WHERE ChannelOrderId = @orderId;",
                new { itemId, orderId, tag = w.Tag });
        }

        var held = await _release.ReleaseAsync(T, w.Owner, orderId, null, null);
        Assert.Equal("UnmappedSku", held.HoldReason);
        var page = await _skus.GetPageAsync(T, new SkuItemQuery(w.Owner, MappingStatus: "Unmapped"));
        var row = Assert.Single(page.Items);
        Assert.Equal(1, row.WaitingOrders);
        Assert.Equal(1, (await _skus.GetCountsAsync(T, w.Owner, null))["Unmapped"]);

        // Ignoring is refused while orders wait on it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _skus.SetIgnoredAsync(T, w.Owner, itemId, row.Version, true, null));

        var saved = await _skus.SaveAsync(T, w.Owner, itemId, row.Version,
            new SkuMappingInput("Single", w.P1, w.Ea, 1, Array.Empty<SkuComponentInput>()), null);
        Assert.Equal(1, saved.OrdersReleased);

        using (var c = _db.Open())
        {
            Assert.Equal("Received", c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId }));
            Assert.Equal(saved.MappingId, c.ExecuteScalar<Guid?>("SELECT SkuMappingId FROM oms.ChannelOrderLines WHERE ChannelOrderId = @orderId", new { orderId }));
            var hold = c.QuerySingle<(string Status, string ResolutionAction)>(
                "SELECT Status, ResolutionAction FROM oms.ChannelOrderHolds WHERE ChannelOrderId = @orderId", new { orderId });
            Assert.Equal(("Resolved", "Mapped"), hold);
            Assert.Equal("จับคู่ SKU แล้ว", c.ExecuteScalar<string>(
                "SELECT TOP 1 Note FROM oms.ChannelOrderStatusHistory WHERE ChannelOrderId = @orderId ORDER BY ChangedAt DESC, Id DESC", new { orderId }));
        }
        Assert.True((await _release.ReleaseAsync(T, w.Owner, orderId, null, null)).Released);
    }

    [SqlFact]
    public async Task AutoMatch_MapsItemsWhoseSkuIsAProductCode()
    {
        var w = NewWorld();
        var shop = await _db.Repos.Shops(T).EnsureOffPlatformShopAsync(w.Owner, "MANUAL", null);
        using (var c = _db.Open())
            c.Execute(@"INSERT oms.ChannelItems (ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName, MappingStatus) VALUES
                            (@shop, 'X1', '', @code, N'ตรงรหัส', 'Unmapped'),
                            (@shop, 'X2', '', 'NOPE-' + @tag, N'ไม่ตรง', 'Unmapped');",
                new { shop = shop.Id, code = w.P2Code, tag = w.Tag });

        var r = await _skus.AutoMatchAsync(T, w.Owner, null, null);
        Assert.Equal(1, r.Matched);
        Assert.Equal(1, r.Skipped);

        var mapped = Assert.Single((await _skus.GetPageAsync(T, new SkuItemQuery(w.Owner, MappingStatus: "Mapped"))).Items);
        Assert.Equal(w.P2Code, mapped.ProductCode);
        Assert.Equal("AutoSku", mapped.MatchMethod);
        Assert.Equal(1m, mapped.QuantityPerUnit);
    }

    [SqlFact]
    public async Task OtherOwner_CannotSeeOrUseTheSku_AndBadInputIsRefused()
    {
        var w = NewWorld();
        var other = NewWorld();
        var sku = "SET-" + w.Tag;
        var itemId = await _skus.CreateSellerSkuAsync(T, w.Owner, sku, "ชุด", null, null);
        var v = (await DetailAsync(w.Owner, itemId)).Item.Version;

        Assert.Null(await _skus.GetDetailAsync(T, other.Owner, itemId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _skus.SaveAsync(T, other.Owner, itemId, v,
            new SkuMappingInput("Single", other.P1, other.Ea, 1, Array.Empty<SkuComponentInput>()), null));

        // A component that belongs to another Owner, duplicates, gift-only: refused.
        await Assert.ThrowsAsync<ArgumentException>(() => _skus.SaveAsync(T, w.Owner, itemId, v,
            new SkuMappingInput("Bundle", null, null, null, new[] { new SkuComponentInput(other.P1, w.Ea, 1, false) }), null));
        await Assert.ThrowsAsync<ArgumentException>(() => _skus.SaveAsync(T, w.Owner, itemId, v,
            new SkuMappingInput("Bundle", null, null, null, new[] { new SkuComponentInput(w.P1, w.Ea, 1, false), new SkuComponentInput(w.P1, w.Ea, 2, false) }), null));
        await Assert.ThrowsAsync<ArgumentException>(() => _skus.SaveAsync(T, w.Owner, itemId, v,
            new SkuMappingInput("Bundle", null, null, null, new[] { new SkuComponentInput(w.P1, w.Ea, 1, true) }), null));

        await _skus.SaveAsync(T, w.Owner, itemId, v, new SkuMappingInput("Single", w.P1, w.Ea, 2, Array.Empty<SkuComponentInput>()), null);
        Assert.NotNull(await _db.Repos.SkuMappings(T).FindSellerSkuAsync(w.Owner, sku));
        Assert.Null(await _db.Repos.SkuMappings(T).FindSellerSkuAsync(other.Owner, sku));
        Assert.False((await OrderAsync(other.Owner, sku, 1)).Ok);

        // Same SKU twice, or a SKU equal to a product code: refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _skus.CreateSellerSkuAsync(T, w.Owner, sku, "ซ้ำ", null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => _skus.CreateSellerSkuAsync(T, w.Owner, w.P1Code, "ซ้ำรหัสสินค้า", null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => _skus.CreateSellerSkuAsync(T, w.Owner, "has space", "x", null, null));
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
