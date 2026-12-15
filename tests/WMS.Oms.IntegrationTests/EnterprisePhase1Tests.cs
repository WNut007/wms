using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Inbound;
using WMS.BLL.Services.Inventory;
using WMS.BLL.Services.Outbound;
using WMS.BLL.Strategies.Allocation;
using WMS.Common.Auditing;
using WMS.Common.Inventory;
using WMS.DAL.Multitenancy;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// WMS enterprise Phase 1 against a real database: allocation locking, FEFO + stock
// status filtering, bin limits, IN-TRANSIT transfers and the audit trail.
[Collection("oms-db")]
public sealed class EnterprisePhase1Tests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly AllocationService _allocation;
    private readonly SalesOrderService _salesOrders;
    private readonly StockRepositoryFactory _stock;

    public EnterprisePhase1Tests(OmsDbFixture db)
    {
        _db = db;
        var tc = db.TenantConnections;
        var soRepos = new SalesOrderRepositoryFactory(tc);
        _stock = new StockRepositoryFactory(tc);
        _allocation = new AllocationService(soRepos, new OrderAllocationRepositoryFactory(tc), _stock,
            new AllocationStrategyResolver(new IAllocationStrategy[] { new FifoAllocationStrategy(), new FefoAllocationStrategy() }),
            NullLogger<AllocationService>.Instance,
            new InventoryPolicyRepositoryFactory(tc));
        _salesOrders = new SalesOrderService(soRepos, _allocation, new PickTaskRepositoryFactory(tc),
            NullLogger<SalesOrderService>.Instance);
    }

    private sealed record Wh(Guid Id, Guid Storage, Guid Quarantine, Guid Ea, Guid Owner, Guid Product, Guid Customer);

    // Fresh owner + product + warehouse (storage + quarantine bins) per test, so tests
    // sharing the fixture DB never see each other's stock.
    private Wh NewWarehouse()
    {
        using var c = _db.Open();
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var w = new Wh(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'"),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        c.Execute(@"
DECLARE @zs UNIQUEIDENTIFIER = NEWID(), @zq UNIQUEIDENTIFIER = NEWID();
INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@Owner, 'P1-' + @tag, N'Owner ' + @tag, 'Customer3PL');
INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId)
SELECT @Product, 'P1-' + @tag, N'สินค้า ' + @tag, (SELECT TOP 1 Id FROM master.ProductCategories), @Ea, 'Active', @Owner, (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA');
INSERT master.Customers (Id, Code, Name, CustomerType, Status) VALUES (@Customer, 'P1-' + @tag, N'ลูกค้า', 'B2B', 'Active');
INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@Id, 'P1-' + @tag, N'คลัง ' + @tag, 1, SYSUTCDATETIME());
INSERT master.Zones (Id, WarehouseId, Code, Name, Type) VALUES (@zs, @Id, 'STO', N'Storage', 'Storage'), (@zq, @Id, 'QC', N'QC', 'Quarantine');
INSERT master.Locations (Id, WarehouseId, ZoneId, Code) VALUES (@Storage, @Id, @zs, 'A-01'), (@Quarantine, @Id, @zq, 'QC-01');",
            new { w.Id, w.Storage, w.Quarantine, w.Ea, w.Owner, w.Product, w.Customer, tag });
        return w;
    }

    private Guid AddStock(Wh w, Guid location, decimal qty, Guid? lotId = null, int ageDays = 0)
    {
        using var c = _db.Open();
        var id = Guid.NewGuid();
        c.Execute(@"INSERT inventory.Stock (Id, LocationId, ProductId, LotId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                    VALUES (@id, @location, @Product, @lotId, @Owner, @Ea, @qty, 0, DATEADD(DAY, -@ageDays, SYSUTCDATETIME()));",
            new { id, location, w.Product, lotId, w.Owner, w.Ea, qty, ageDays });
        return id;
    }

    private Guid AddLot(Wh w, string number, DateTime? expiry, string status = "Active")
    {
        using var c = _db.Open();
        var id = Guid.NewGuid();
        c.Execute(@"INSERT inventory.Lots (Id, ProductId, LotNumber, ReceivedDate, ExpiryDate, Status)
                    VALUES (@id, @Product, @number, CAST(SYSUTCDATETIME() AS DATE), @expiry, @status);",
            new { id, w.Product, number, expiry, status });
        return id;
    }

    private async Task<Guid> NewOpenSoAsync(Wh w, decimal qty)
    {
        var so = await _salesOrders.CreateAsync(T, new CreateSalesOrderRequest(
            w.Customer, w.Id, DateOnly.FromDateTime(DateTime.UtcNow), null, null,
            new[] { new CreateSalesOrderLineRequest(1, w.Product, w.Owner, w.Ea, qty, null, null) }), null);
        await _salesOrders.SubmitAsync(T, so.Header.Id, null);
        return so.Header.Id;
    }

    private decimal Allocated(Guid stockId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<decimal>("SELECT QuantityAllocated FROM inventory.Stock WHERE Id = @stockId", new { stockId });
    }

    // ---------------------------------------------------------------- allocation locking

    [SqlFact]
    public async Task Allocate_TwoOrdersSameSku_AtTheSameTime_SecondGetsTheRemainder()
    {
        var w = NewWarehouse();
        var stock = AddStock(w, w.Storage, 10m);
        var so1 = await NewOpenSoAsync(w, 7m);
        var so2 = await NewOpenSoAsync(w, 7m);

        // Without the pool lock both read "10 available" and one fails on the CHECK.
        var results = await Task.WhenAll(
            Task.Run(() => _allocation.AllocateAsync(T, so1, null, Guid.Empty)),
            Task.Run(() => _allocation.AllocateAsync(T, so2, null, Guid.Empty)));

        Assert.Equal(10m, Allocated(stock));
        Assert.Single(results, r => r.IsFullyAllocated);
        Assert.Single(results, r => !r.IsFullyAllocated && r.ShortfallByLineId.Values.Single() == 4m);
    }

    [SqlFact]
    public async Task Allocate_SameOrderTwiceAtOnce_AllocatesOnce()
    {
        var w = NewWarehouse();
        var stock = AddStock(w, w.Storage, 20m);
        var so = await NewOpenSoAsync(w, 5m);

        await Task.WhenAll(
            Task.Run(() => _allocation.AllocateAsync(T, so, null, Guid.Empty)),
            Task.Run(() => _allocation.AllocateAsync(T, so, null, Guid.Empty)),
            Task.Run(() => _allocation.AllocateAsync(T, so, null, Guid.Empty)));

        Assert.Equal(5m, Allocated(stock));
    }

    // ---------------------------------------------------------------- FEFO + stock status

    [SqlFact]
    public async Task Allocate_FefoPolicy_TakesEarliestExpiry_SkipsHeldShortDatedAndQuarantine()
    {
        var w = NewWarehouse();
        var lotLate = AddLot(w, "L-LATE", DateTime.UtcNow.Date.AddDays(200));
        var lotEarly = AddLot(w, "L-EARLY", DateTime.UtcNow.Date.AddDays(90));
        var lotShort = AddLot(w, "L-SHORT", DateTime.UtcNow.Date.AddDays(10));   // < 30 days left
        var lotHold = AddLot(w, "L-HOLD", DateTime.UtcNow.Date.AddDays(60), status: "Hold");
        var sLate = AddStock(w, w.Storage, 5m, lotLate, ageDays: 30);            // oldest: FIFO would pick it
        var sEarly = AddStock(w, w.Storage, 5m, lotEarly, ageDays: 1);
        var sShort = AddStock(w, w.Storage, 5m, lotShort, ageDays: 40);
        var sHold = AddStock(w, w.Storage, 5m, lotHold, ageDays: 40);
        var sQc = AddStock(w, w.Quarantine, 5m, ageDays: 50);

        await new InventoryPolicyRepositoryFactory(_db.TenantConnections).For(T).UpsertAsync(new InventoryPolicyRow
        {
            OwnerId = w.Owner, AllocationStrategy = "FEFO", MinRemainingShelfLifeDays = 30, IsActive = true,
        }, null);

        var so = await NewOpenSoAsync(w, 7m);
        var r = await _allocation.AllocateAsync(T, so, null, Guid.Empty);

        Assert.True(r.IsFullyAllocated);
        Assert.Equal(5m, Allocated(sEarly));
        Assert.Equal(2m, Allocated(sLate));
        Assert.Equal(0m, Allocated(sShort));
        Assert.Equal(0m, Allocated(sHold));
        Assert.Equal(0m, Allocated(sQc));
    }

    // ---------------------------------------------------------------- bin limits

    [SqlFact]
    public async Task Receive_OverMaxQuantity_IsRejectedAndRolledBack()
    {
        var w = NewWarehouse();
        using (var c = _db.Open())
            c.Execute("UPDATE master.Locations SET MaxQuantity = 10 WHERE Id = @Storage", new { w.Storage });
        var receiving = new ReceivingService(_stock, new LotRepositoryFactory(_db.TenantConnections),
            new PalletRepositoryFactory(_db.TenantConnections), NullLogger<ReceivingService>.Instance);

        await receiving.ReceiveStockAsync(T, new ReceiveStockRequest(w.Storage, w.Product, w.Owner, w.Ea, 8m), null);
        var ex = await Assert.ThrowsAsync<LocationCapacityException>(() =>
            receiving.ReceiveStockAsync(T, new ReceiveStockRequest(w.Storage, w.Product, w.Owner, w.Ea, 5m), null));
        Assert.Contains("A-01", ex.Message);

        using var c2 = _db.Open();
        Assert.Equal(8m, c2.ExecuteScalar<decimal>(
            "SELECT SUM(QuantityOnHand) FROM inventory.Stock WHERE LocationId = @Storage", new { w.Storage }));
        Assert.Equal(1, c2.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM inventory.StockMovements m JOIN inventory.Stock s ON s.Id = m.StockId WHERE s.LocationId = @Storage",
            new { w.Storage }));
    }

    [SqlFact]
    public async Task Putaway_IntoSingleSkuOrBlockedBin_IsRejected()
    {
        var w = NewWarehouse();
        var other = NewWarehouse();
        var source = AddStock(w, w.Quarantine, 5m);
        using (var c = _db.Open())
        {
            // A-01 already holds another product and allows only one SKU.
            c.Execute(@"INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @Storage, @OtherProduct, @Owner, @Ea, 1, 0, SYSUTCDATETIME());
                        UPDATE master.Locations SET AllowMultipleItems = 0 WHERE Id = @Storage;",
                new { w.Storage, OtherProduct = other.Product, w.Owner, w.Ea });
        }
        var putaway = new PutawayService(_stock, NullLogger<PutawayService>.Instance);
        var ex = await Assert.ThrowsAsync<LocationCapacityException>(() =>
            putaway.PutawayStockAsync(T, new PutawayRequest(new StockKey(w.Quarantine, w.Product, null, null, w.Owner, w.Ea), w.Storage, 5m), null));
        Assert.Contains("only one product", ex.Message);

        using (var c = _db.Open())
            c.Execute("UPDATE master.Locations SET AllowMultipleItems = 1, Status = 'Blocked' WHERE Id = @Storage", new { w.Storage });
        ex = await Assert.ThrowsAsync<LocationCapacityException>(() =>
            putaway.PutawayStockAsync(T, new PutawayRequest(new StockKey(w.Quarantine, w.Product, null, null, w.Owner, w.Ea), w.Storage, 5m), null));
        Assert.Contains("Blocked", ex.Message);
        Assert.Equal(5m, _db.Open().ExecuteScalar<decimal>("SELECT QuantityOnHand FROM inventory.Stock WHERE Id = @source", new { source }));
    }

    // ---------------------------------------------------------------- IN-TRANSIT

    [SqlFact]
    public async Task Transfer_GoesThroughInTransit_ShortReceiptIsWrittenOff()
    {
        var from = NewWarehouse();
        var to = NewWarehouse();
        AddStock(from, from.Storage, 10m);
        Guid requester = Guid.NewGuid(), approver = Guid.NewGuid();
        using (var c = _db.Open())
        {
            c.Execute(@"INSERT security.Users (Id, Email, PasswordHash, FullName, IsActive, CreatedAt) VALUES
                (@requester, @e1, 'x', N'ผู้ขอ', 1, SYSUTCDATETIME()), (@approver, @e2, 'x', N'ผู้อนุมัติ', 1, SYSUTCDATETIME());",
                new { requester, approver, e1 = requester + "@t.local", e2 = approver + "@t.local" });
        }
        var svc = new TransferOrderService(new TransferOrderRepositoryFactory(_db.TenantConnections), _stock,
            NullLogger<TransferOrderService>.Instance);
        var t = await svc.CreateAsync(T, new CreateTransferOrderRequest(from.Id, to.Id, "Rebalance", null, new[]
        {
            new CreateTransferOrderLineRequest(1, from.Product, from.Owner, from.Ea, null, null, from.Storage, to.Storage, 6m, null),
        }), requester);
        await svc.SubmitAsync(T, t.Header.Id, requester);
        await svc.ApproveAsync(T, t.Header.Id, approver);
        var lineId = t.Lines.Single().Id;
        await svc.DispatchAsync(T, t.Header.Id, new[] { new DispatchLineRequest(lineId, 6m) }, requester);

        using var c2 = _db.Open();
        var transitLoc = c2.ExecuteScalar<Guid>(
            "SELECT Id FROM master.Locations WHERE WarehouseId = @Id AND Code = 'IN-TRANSIT'", new { to.Id });
        decimal OnHand(Guid loc) => c2.ExecuteScalar<decimal?>(
            "SELECT SUM(QuantityOnHand) FROM inventory.Stock WHERE LocationId = @loc AND ProductId = @Product",
            new { loc, from.Product }) ?? 0m;
        Assert.Equal(4m, OnHand(from.Storage));
        Assert.Equal(6m, OnHand(transitLoc));

        // In-transit stock is not allocatable at the destination.
        Assert.Empty(await _stock.For(T).GetAllocationCandidatesAsync(to.Id, from.Product, from.Owner, from.Ea));

        await svc.ReceiveAsync(T, t.Header.Id, new[] { new ReceiveLineRequest(lineId, 5m) }, approver);
        Assert.Equal(5m, OnHand(to.Storage));
        Assert.Equal(0m, OnHand(transitLoc));
        Assert.Equal(1m, c2.ExecuteScalar<decimal>(
            "SELECT QtyWrittenOff FROM inventory.TransferOrderLines WHERE Id = @lineId", new { lineId }));
    }

    // ---------------------------------------------------------------- audit trail

    private sealed class FixedActor : IAuditContextProvider
    {
        public AuditActor? Current => AuditScope.Actor is { } a
            ? (AuditScope.Reason is { } r ? a with { Reason = r } : a)
            : null;
    }

    [SqlFact]
    public async Task Audit_RecordsOldAndNew_WithWhoAndWhy_AndIsAppendOnly()
    {
        var w = NewWarehouse();
        // Real TenantConnectionFactory (pushes SESSION_CONTEXT on open). It resolves the
        // tenant from master.Tenants, which we fake inside the test DB.
        using (var c = _db.Open())
        {
            c.Execute(@"IF OBJECT_ID('master.Tenants') IS NULL
                        CREATE TABLE master.Tenants (Id UNIQUEIDENTIFIER PRIMARY KEY, DatabaseName SYSNAME, Status VARCHAR(20));
                        IF NOT EXISTS (SELECT 1 FROM master.Tenants WHERE Id = @T)
                        INSERT master.Tenants VALUES (@T, DB_NAME(), 'Active');", new { T });
        }
        var template = new SqlConnectionStringBuilder(_db.ConnectionString) { InitialCatalog = "{0}" }.ConnectionString
            .Replace("%7B0%7D", "{0}");
        var factory = new TenantConnectionFactory(_db.ConnectionString!, template,
            new MemoryCache(new MemoryCacheOptions()), new FixedActor());

        var userId = Guid.NewGuid();
        using (AuditScope.Begin(new AuditActor(userId, "สมชาย", "Web", "corr-1", "10.0.0.5", "PACK-01")))
        using (AuditScope.WithReason("ปรับข้อมูลตามใบแจ้ง"))
        using (var conn = factory.CreateConnection(T))
        {
            await conn.ExecuteAsync("UPDATE master.Locations SET MaxQuantity = 50 WHERE Id = @Storage", new { w.Storage });
        }

        using var c2 = _db.Open();
        var row = c2.QuerySingle<(string Changes, string UserName, Guid? UserId, string Source, string CorrelationId,
            string ClientIp, string DeviceId, string Reason, string Label, Guid? WarehouseId)>(@"
SELECT TOP 1 Changes, UserName, UserId, Source, CorrelationId, ClientIp, DeviceId, Reason, Label, WarehouseId
FROM audit.ChangeLog WHERE EntityType = 'master.Locations' AND EntityId = CONVERT(NVARCHAR(64), @Storage) AND [Action] = 'U'
ORDER BY Id DESC;", new { w.Storage });
        Assert.Contains("\"f\":\"MaxQuantity\"", row.Changes);
        Assert.Contains("\"n\":\"50", row.Changes);
        Assert.Equal("สมชาย", row.UserName);
        Assert.Equal(userId, row.UserId);
        Assert.Equal("corr-1", row.CorrelationId);
        Assert.Equal("10.0.0.5", row.ClientIp);
        Assert.Equal("PACK-01", row.DeviceId);
        Assert.Equal("ปรับข้อมูลตามใบแจ้ง", row.Reason);
        Assert.Equal("A-01", row.Label);
        Assert.Equal(w.Id, row.WarehouseId);

        var ex = Assert.ThrowsAny<SqlException>(() => c2.Execute("DELETE FROM audit.ChangeLog WHERE EntityType = 'master.Locations'"));
        Assert.Contains("append-only", ex.Message);

        // Search repository: by label prefix and by entity.
        var repo = new WMS.DAL.Repositories.Audit.ChangeLogRepositoryFactory(_db.TenantConnections).For(T);
        var hits = await repo.SearchAsync(new WMS.DAL.Repositories.Audit.ChangeLogFilter(
            EntityType: "master.Locations", EntityId: w.Storage.ToString().ToUpperInvariant(), Field: "MaxQuantity"));
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal("master.Locations", h.EntityType));
    }

    // ---------------------------------------------------------------- lot attributes

    [SqlFact]
    public async Task LotRules_FoodTemplate_RequiresExpiry()
    {
        var w = NewWarehouse();
        var tc = _db.TenantConnections;
        using (var c = _db.Open())
        {
            c.Execute(@"INSERT master.InventoryPolicies (OwnerId, ProductId, LotAttributeTemplateId)
                        SELECT NULL, @Product, Id FROM master.LotAttributeTemplates WHERE Code = 'FOOD';", new { w.Product });
        }
        var rules = new LotAttributeRulesService(new InventoryPolicyRepositoryFactory(tc),
            new LotAttributeRepositoryFactory(tc), new LotRepositoryFactory(tc));
        var receiving = new ReceivingService(_stock, new LotRepositoryFactory(tc), new PalletRepositoryFactory(tc),
            NullLogger<ReceivingService>.Instance, rules);

        await Assert.ThrowsAsync<LotAttributeValidationException>(() => receiving.ReceiveStockAsync(T,
            new ReceiveStockRequest(w.Storage, w.Product, w.Owner, w.Ea, 1m,
                Lot: new LotInfo("L1", DateOnly.FromDateTime(DateTime.UtcNow))), null));

        await receiving.ReceiveStockAsync(T, new ReceiveStockRequest(w.Storage, w.Product, w.Owner, w.Ea, 1m,
            Lot: new LotInfo("L1", DateOnly.FromDateTime(DateTime.UtcNow), new DateOnly(2027, 6, 30),
                new LotAttributeValues(SupplierLotNumber: "SUP-9", Attr01: "Batch A"))), null);

        using var c2 = _db.Open();
        var lot = c2.QuerySingle<(DateTime Expiry, string Sup, string A1)>(
            "SELECT ExpiryDate, SupplierLotNumber, Attr01 FROM inventory.Lots WHERE ProductId = @Product AND LotNumber = 'L1'",
            new { w.Product });
        Assert.Equal(new DateTime(2027, 6, 30), lot.Expiry);
        Assert.Equal("SUP-9", lot.Sup);
        Assert.Equal("Batch A", lot.A1);
    }
}
