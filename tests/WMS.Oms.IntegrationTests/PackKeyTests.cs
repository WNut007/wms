using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Outbound;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Master.PackKeys;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Migration 040: Pack Keys, stock always in the base unit, SO lines converted at create,
// OMS free stock in every Pack Key unit, and the guard on editing a unit open documents use.
[Collection("oms-db")]
public sealed class PackKeyTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly StockRepositoryFactory _stock;
    private readonly PackKeyRepositoryFactory _keys;
    private readonly SalesOrderService _salesOrders;

    public PackKeyTests(OmsDbFixture db)
    {
        _db = db;
        var tc = db.TenantConnections;
        _stock = new StockRepositoryFactory(tc);
        _keys = new PackKeyRepositoryFactory(tc);
        _salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(tc), new NoAllocation(),
            new PickTaskRepositoryFactory(tc), NullLogger<SalesOrderService>.Instance);
    }

    private sealed record World(Guid Owner, Guid Product, Guid Key, Guid Ea, Guid Box, Guid Wh, Guid Loc, Guid Customer);

    // Owner + product with its own Pack Key (EA 1, BOX 12) + warehouse / bin / customer.
    private World NewWorld()
    {
        using var c = _db.Open();
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'"),
            c.ExecuteScalar<Guid>(@"IF NOT EXISTS (SELECT 1 FROM master.UnitsOfMeasure WHERE Code = 'BOX')
                                        INSERT master.UnitsOfMeasure (Code, Name, Type, IsBase, IsActive, CreatedAt)
                                        VALUES ('BOX', N'กล่อง', 'Count', 0, 1, SYSUTCDATETIME());
                                    SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'BOX';"),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        c.Execute(@"
DECLARE @z UNIQUEIDENTIFIER = NEWID();
INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@Owner, 'PK-' + @tag, N'Owner ' + @tag, 'Customer3PL');
INSERT master.PackKeys (Id, Code, Name, OwnerId, BaseUomId) VALUES (@Key, 'PK-T' + @tag, N'Key ' + @tag, @Owner, @Ea);
INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, WeightKg) VALUES
    (@Key, 1, 'Piece', @Ea, 1, 0.1), (@Key, 2, 'Carton', @Box, 12, 1.2);
INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId)
SELECT @Product, 'PKP-' + @tag, N'สินค้า ' + @tag, (SELECT TOP 1 Id FROM master.ProductCategories), @Ea, 'Active', @Owner, @Key;
INSERT master.Customers (Id, Code, Name, CustomerType, Status) VALUES (@Customer, 'PKC-' + @tag, N'ลูกค้า', 'B2B', 'Active');
INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@Wh, 'PKW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
INSERT master.Zones (Id, WarehouseId, Code, Name, Type) VALUES (@z, @Wh, 'STO', N'Storage', 'Storage');
INSERT master.Locations (Id, WarehouseId, ZoneId, Code) VALUES (@Loc, @Wh, @z, 'A-01');",
            new { w.Owner, w.Product, w.Key, w.Ea, w.Box, w.Wh, w.Loc, w.Customer, tag });
        return w;
    }

    // An open fulfilment part (1 BOX) for this owner/warehouse: the OMS demand + an open document.
    private async Task OpenBoxDemandAsync(World w)
    {
        var shop = await _db.Repos.Shops(T).EnsureOffPlatformShopAsync(w.Owner, "MANUAL", null);
        using var c = _db.Open();
        c.Execute(@"DECLARE @co UNIQUEIDENTIFIER = NEWID(), @col UNIQUEIDENTIFIER = NEWID(), @fo UNIQUEIDENTIFIER = NEWID();
                    INSERT oms.ChannelOrders (Id, OwnerId, ShopId, ChannelId, ExternalOrderId, OrderedAt, Status, RecipientName)
                    VALUES (@co, @Owner, @shop, @channel, 'PK-' + LEFT(CONVERT(VARCHAR(36), NEWID()), 8), SYSUTCDATETIME(), 'InFulfillment', N'ผู้รับ');
                    INSERT oms.ChannelOrderLines (Id, ChannelOrderId, LineNumber, ItemName, Quantity) VALUES (@col, @co, 1, N'สินค้า', 1);
                    INSERT oms.FulfillmentOrders (Id, FulfillmentNumber, ChannelOrderId, OwnerId, WarehouseId, DeliveryMethod, Status)
                    VALUES (@fo, 'FO-PK-' + LEFT(CONVERT(VARCHAR(36), NEWID()), 8), @co, @Owner, @Wh, 'Carrier', 'Pending');
                    INSERT oms.FulfillmentOrderLines (FulfillmentOrderId, LineNumber, ChannelOrderLineId, ProductId, OwnerId, UomId, Quantity)
                    VALUES (@fo, 1, @col, @Product, @Owner, @Box, 1);",
            new { w.Owner, w.Wh, w.Product, w.Box, shop = shop.Id, channel = shop.ChannelId });
    }

    [SqlFact]
    public async Task ReceiveInBox_StockIsKeptInBaseUnit_OneRow()
    {
        var w = NewWorld();
        var repo = _stock.For(T);
        var ctx = new StockMovementContext(StockMovementType.Receive, null);
        var a = await repo.UpsertOnHandAsync(new StockKey(w.Loc, w.Product, null, null, w.Owner, w.Box), 2, ctx);
        var b = await repo.UpsertOnHandAsync(new StockKey(w.Loc, w.Product, null, null, w.Owner, w.Ea), 5, ctx);

        Assert.Equal(a.Id, b.Id);                 // same base row
        Assert.Equal(w.Ea, b.UomId);
        Assert.Equal(29m, b.QuantityOnHand);      // 2 x 12 + 5
        using var c = _db.Open();
        var moves = c.Query<decimal>("SELECT QuantityDelta FROM inventory.StockMovements WHERE StockId = @id ORDER BY PerformedAt", new { id = a.Id }).ToList();
        Assert.Equal(new[] { 24m, 5m }, moves);
    }

    [SqlFact]
    public async Task UnitNotOnPackKey_IsRefused()
    {
        var w = NewWorld();
        using var c = _db.Open();
        var other = c.ExecuteScalar<Guid>("SELECT TOP 1 Id FROM master.UnitsOfMeasure WHERE Code NOT IN ('EA', 'BOX')");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _stock.For(T).UpsertOnHandAsync(
            new StockKey(w.Loc, w.Product, null, null, w.Owner, other), 1, new StockMovementContext(StockMovementType.Receive, null)));
        Assert.Contains("Pack Key", ex.Message);
    }

    [SqlFact]
    public async Task SalesOrderLine_InBox_StoredInBase_KeepsWhatWasOrdered()
    {
        var w = NewWorld();
        var so = await _salesOrders.CreateAsync(T, new CreateSalesOrderRequest(w.Customer, w.Wh,
            DateOnly.FromDateTime(DateTime.UtcNow), null, null,
            new[] { new CreateSalesOrderLineRequest(1, w.Product, w.Owner, w.Box, 3, 240m, null) }), null);

        var line = Assert.Single(so.Lines);
        Assert.Equal(w.Ea, line.UomId);
        Assert.Equal(36m, line.OrderedQuantity);
        Assert.Equal(20m, line.UnitPrice);
        using var c = _db.Open();
        var (ordUom, ordQty) = c.QuerySingle<(Guid, decimal)>(
            "SELECT OrderUomId, OrderQuantity FROM outbound.SalesOrderLines WHERE Id = @id", new { id = line.Id });
        Assert.Equal(w.Box, ordUom);
        Assert.Equal(3m, ordQty);
    }

    [SqlFact]
    public async Task OmsFreeStock_IsBaseMinusDemand_ShownInEveryUnit()
    {
        var w = NewWorld();
        await _stock.For(T).UpsertOnHandAsync(new StockKey(w.Loc, w.Product, null, null, w.Owner, w.Ea), 30,
            new StockMovementContext(StockMovementType.Receive, null));
        await OpenBoxDemandAsync(w);

        var rows = await _db.Repos.Fulfillment(T).GetFreeStockAsync(w.Owner, new[] { w.Wh }, new[] { w.Product });
        Assert.Equal(18m, rows.Single(r => r.UomId == w.Ea).Quantity);       // 30 - 12
        Assert.Equal(1.5m, rows.Single(r => r.UomId == w.Box).Quantity);
    }

    [SqlFact]
    public async Task OmsLotFreeStock_CountsOnlyMatchingAllocatableLots()
    {
        var w = NewWorld();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), held = Guid.NewGuid();
        using (var c = _db.Open())
            c.Execute(@"INSERT inventory.Lots (Id, ProductId, LotNumber, ReceivedDate, Attr01, Attr02, Status) VALUES
                (@a, @Product, 'LA', CAST(SYSUTCDATETIME() AS date), 'BT-1', 'F1', 'Active'),
                (@b, @Product, 'LB', CAST(SYSUTCDATETIME() AS date), 'BT-2', 'F1', 'Active'),
                (@held, @Product, 'LH', CAST(SYSUTCDATETIME() AS date), 'BT-2', 'F1', 'Hold')",
                new { a, b, held, w.Product });
        var ctx = new StockMovementContext(StockMovementType.Receive, null);
        await _stock.For(T).UpsertOnHandAsync(new StockKey(w.Loc, w.Product, a, null, w.Owner, w.Ea), 30, ctx);
        await _stock.For(T).UpsertOnHandAsync(new StockKey(w.Loc, w.Product, b, null, w.Owner, w.Ea), 24, ctx);
        await _stock.For(T).UpsertOnHandAsync(new StockKey(w.Loc, w.Product, held, null, w.Owner, w.Ea), 50, ctx);
        var repo = _db.Repos.Fulfillment(T);

        var bt2 = LotCriteria.ToJson(new Dictionary<string, string> { ["Attr01"] = "BT-2" })!;
        var rows = await repo.GetLotFreeStockAsync(w.Owner, new[] { w.Wh }, w.Product, bt2);
        Assert.Equal(24m, rows.Single(r => r.UomId == w.Ea).Quantity);     // held lot not counted
        Assert.Equal(2m, rows.Single(r => r.UomId == w.Box).Quantity);

        var both = LotCriteria.ToJson(new Dictionary<string, string> { ["Attr01"] = "BT-1", ["Attr02"] = "F1" })!;
        Assert.Equal(30m, (await repo.GetLotFreeStockAsync(w.Owner, new[] { w.Wh }, w.Product, both)).Single(r => r.UomId == w.Ea).Quantity);

        var none = LotCriteria.ToJson(new Dictionary<string, string> { ["Attr01"] = "BT-9" })!;
        Assert.Empty(await repo.GetLotFreeStockAsync(w.Owner, new[] { w.Wh }, w.Product, none));
    }

    [SqlFact]
    public async Task EditingUnitUsedByOpenDocument_IsRefused_BaseUnitLocked()
    {
        var w = NewWorld();
        var repo = _keys.For(T);
        var detail = (await repo.GetByIdAsync(w.Key))!;
        Assert.Equal(1, detail.Header.SkuCount);
        Assert.Equal(2, detail.Levels.Count);

        // no open documents: BOX can become 10
        var levels = detail.Levels.ToList();
        levels[1].QtyPerBase = 10;
        await repo.SaveAsync(new PackKeySave(w.Key, detail.Header.Code, detail.Header.Name, w.Owner, "Active", null, levels), null);
        Assert.Equal(10m, (await repo.GetByIdAsync(w.Key))!.Levels[1].QtyPerBase);

        // an open fulfilment line in BOX blocks another change
        await OpenBoxDemandAsync(w);
        levels[1].QtyPerBase = 6;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.SaveAsync(new PackKeySave(w.Key, detail.Header.Code, detail.Header.Name, w.Owner, "Active", null, levels), null));
        Assert.Contains("BOX", ex.Message);

        // base unit cannot change while a SKU uses the key
        var swapped = new List<PackKeyLevelRow> { new() { LevelNo = 1, LevelType = "Piece", UomId = w.Box, QtyPerBase = 1 } };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.SaveAsync(new PackKeySave(w.Key, detail.Header.Code, detail.Header.Name, w.Owner, "Active", null, swapped), null));

        var units = await repo.GetProductUnitsAsync(new[] { w.Product });
        Assert.Equal(new[] { 1m, 10m }, units.Select(u => u.QtyPerBase));
    }

    [SqlFact]
    public async Task Barcodes_ManyPerProduct_OnePrimary_GloballyUnique()
    {
        var w = NewWorld();
        var other = NewWorld();
        var repo = _keys.For(T);
        var code = "885" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999);
        await repo.ReplaceBarcodesAsync(w.Product, new[]
        {
            new ProductBarcodeRow { Barcode = code, BarcodeType = "EAN-13" },
            new ProductBarcodeRow { Barcode = "CUST-" + code, BarcodeType = "Customer", Note = "owner code" },
        }, null);
        var list = await repo.GetBarcodesAsync(w.Product);
        Assert.Equal(2, list.Count);
        Assert.Equal(code, Assert.Single(list, b => b.IsPrimary).Barcode);   // first non-customer became primary

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceBarcodesAsync(other.Product,
            new[] { new ProductBarcodeRow { Barcode = code } }, null));
        Assert.Contains("PKP-", ex.Message);
    }

    private sealed class NoAllocation : WMS.BLL.Services.Outbound.IAllocationService
    {
        public Task<AllocationResult> AllocateAsync(Guid tenantId, Guid salesOrderId, string? strategyName, Guid currentUserId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AllocationResult> AllocateWithStrategyAsync(Guid tenantId, Guid salesOrderId, Guid? strategyId, Guid currentUserId, bool fullOnly, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ReleaseAllForSalesOrderAsync(Guid tenantId, Guid salesOrderId, string reason, Guid currentUserId,
            CancellationToken ct = default) => Task.FromResult(0);
    }
}
