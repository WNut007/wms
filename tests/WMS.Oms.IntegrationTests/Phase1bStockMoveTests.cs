using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Inbound;
using WMS.BLL.Services.Inventory;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Phase 1b against a real database: moves by balance record, whole-LPN moves, lot split,
// ID-count bin limit, LPN hold vs allocation, receive making LPNs, and bulk audit events.
[Collection("oms-db")]
public sealed class Phase1bStockMoveTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly StockRepositoryFactory _stock;
    private readonly PalletRepositoryFactory _lpns;
    private readonly StockMoveService _moves;

    public Phase1bStockMoveTests(OmsDbFixture db)
    {
        _db = db;
        _stock = new StockRepositoryFactory(db.TenantConnections);
        _lpns = new PalletRepositoryFactory(db.TenantConnections);
        _moves = new StockMoveService(_stock, _lpns);
    }

    private sealed record Wh(Guid Id, Guid A, Guid B, Guid Ea, Guid Owner, Guid Product, string Tag);

    private Wh NewWarehouse()
    {
        using var c = _db.Open();
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var w = new Wh(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            c.ExecuteScalar<Guid>("SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'"),
            Guid.NewGuid(), Guid.NewGuid(), tag);
        c.Execute(@"
DECLARE @z UNIQUEIDENTIFIER = NEWID();
INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@Owner, 'MB-' + @Tag, N'Owner ' + @Tag, 'Customer3PL');
INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId)
SELECT @Product, 'MB-' + @Tag, N'สินค้า ' + @Tag, (SELECT TOP 1 Id FROM master.ProductCategories), @Ea, 'Active', @Owner, (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA');
INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@Id, 'MB-' + @Tag, N'คลัง ' + @Tag, 1, SYSUTCDATETIME());
INSERT master.Zones (Id, WarehouseId, Code, Name, Type) VALUES (@z, @Id, 'STO', N'Storage', 'Storage');
INSERT master.Locations (Id, WarehouseId, ZoneId, Code) VALUES (@A, @Id, @z, 'A-01'), (@B, @Id, @z, 'B-01');", w);
        return w;
    }

    private Guid Lpn(Wh w, Guid location, string type = "Pallet", Guid? parent = null) =>
        _lpns.For(T).CreateAsync(new LpnCreateRequest(type, w.Owner, w.Id, location, parent), null).Result.Id;

    private Guid AddStock(Wh w, Guid location, decimal qty, Guid? lot = null, Guid? pallet = null, decimal allocated = 0)
    {
        using var c = _db.Open();
        var id = Guid.NewGuid();
        c.Execute(@"INSERT inventory.Stock (Id, LocationId, ProductId, LotId, PalletId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                    VALUES (@id, @location, @Product, @lot, @pallet, @Owner, @Ea, @qty, @allocated, SYSUTCDATETIME());",
            new { id, location, w.Product, lot, pallet, w.Owner, w.Ea, qty, allocated });
        return id;
    }

    private (decimal Qty, Guid Loc, Guid? Pallet) Row(Guid stockId)
    {
        using var c = _db.Open();
        return c.QuerySingle<(decimal, Guid, Guid?)>(
            "SELECT QuantityOnHand, LocationId, PalletId FROM inventory.Stock WHERE Id = @stockId", new { stockId });
    }

    [SqlFact]
    public async Task Move_PartOfRecord_Loose_ToOtherBin()
    {
        var w = NewWarehouse();
        var src = AddStock(w, w.A, 10m);

        var r = await _moves.MoveAsync(T, new MoveBalanceRequest(src, 4m, w.B, LpnPalletMode.Loose), "ย้ายบางส่วน", null);

        Assert.Equal(6m, Row(src).Qty);
        Assert.Equal((4m, w.B, (Guid?)null), Row(r.StockId));
        Assert.True(r.StockNo > 0);
        using var c = _db.Open();
        var deltas = c.Query<decimal>(@"SELECT QuantityDelta FROM inventory.StockMovements
            WHERE StockId IN (@src, @dst) AND MovementType = 'Move' ORDER BY QuantityDelta", new { src, dst = r.StockId }).ToList();
        Assert.Equal(new[] { -4m, 4m }, deltas);
    }

    [SqlFact]
    public async Task Move_PartOfLpn_KeepingTheId_InAnotherBin_IsRefused()
    {
        var w = NewWarehouse();
        var plt = Lpn(w, w.A);
        var src = AddStock(w, w.A, 10m, pallet: plt);

        await Assert.ThrowsAsync<StockMoveException>(() =>
            _moves.MoveAsync(T, new MoveBalanceRequest(src, 4m, w.B, LpnPalletMode.Keep), null, null));
        Assert.Equal(10m, Row(src).Qty);
    }

    [SqlFact]
    public async Task Move_MoreThanFree_IsRefused()
    {
        var w = NewWarehouse();
        var src = AddStock(w, w.A, 10m, allocated: 7m);

        var ex = await Assert.ThrowsAsync<StockMoveException>(() =>
            _moves.MoveAsync(T, new MoveBalanceRequest(src, 4m, w.B, LpnPalletMode.Loose), null, null));
        Assert.Contains("3", ex.Message);
    }

    [SqlFact]
    public async Task MoveLpn_TakesNestedCartons_AndKeepsStockIds()
    {
        var w = NewWarehouse();
        var plt = Lpn(w, w.A);
        var ctn = Lpn(w, w.A, "Carton", plt);
        var s1 = AddStock(w, w.A, 5m, pallet: plt);
        var s2 = AddStock(w, w.A, 3m, pallet: ctn);

        var moved = await _moves.MoveLpnAsync(T, plt, w.B, "ย้ายทั้งพาเลท", null);

        Assert.Equal(2, moved);
        Assert.Equal(w.B, Row(s1).Loc);
        Assert.Equal(w.B, Row(s2).Loc);
        using var c = _db.Open();
        Assert.Equal(2, c.ExecuteScalar<int>("SELECT COUNT(*) FROM inventory.Pallets WHERE Id IN (@plt, @ctn) AND LocationId = @B",
            new { plt, ctn, w.B }));
    }

    [SqlFact]
    public async Task SplitLot_8of100_NewChildLot_OnHold_SameBinAndLpn()
    {
        var w = NewWarehouse();
        var plt = Lpn(w, w.A);
        Guid lot = Guid.NewGuid();
        using (var c = _db.Open())
            c.Execute(@"INSERT inventory.Lots (Id, ProductId, LotNumber, ReceivedDate, ExpiryDate, SupplierLotNumber, Attr01, Status)
                        VALUES (@lot, @Product, 'LOT-' + @Tag, '2026-12-01', '2027-06-30', 'SUP-1', N'Batch A', 'Active');",
                new { lot, w.Product, w.Tag });
        var src = AddStock(w, w.A, 100m, lot, plt);

        var r = await _moves.SplitLotAsync(T, src, 8m, null, LotStatuses.Hold, "กล่องบุบ 8 ชิ้น", null);

        Assert.Equal("LOT-" + w.Tag + "-S01", r.NewLotNumber);
        Assert.Equal(92m, Row(src).Qty);
        Assert.Equal((8m, w.A, (Guid?)plt), Row(r.StockId));
        using var c2 = _db.Open();
        var child = c2.QuerySingle<(Guid? Parent, string Status, DateTime Expiry, string Sup, string A1)>(
            "SELECT ParentLotId, Status, ExpiryDate, SupplierLotNumber, Attr01 FROM inventory.Lots WHERE Id = @NewLotId", r);
        Assert.Equal(lot, child.Parent);
        Assert.Equal("Hold", child.Status);
        Assert.Equal(new DateTime(2027, 6, 30), child.Expiry);
        Assert.Equal("SUP-1", child.Sup);
        Assert.Equal("Batch A", child.A1);
        Assert.Equal(2, c2.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM inventory.StockMovements WHERE StockId IN (@src, @StockId) AND MovementType = 'LotSplit'",
            new { src, r.StockId }));

        // Second split of the same lot gets -S02.
        var r2 = await _moves.SplitLotAsync(T, src, 1m, null, LotStatuses.Hold, "อีก 1", null);
        Assert.Equal("LOT-" + w.Tag + "-S02", r2.NewLotNumber);
    }

    [SqlFact]
    public async Task Bin_MaxLpnCount_1_RefusesASecondLpn()
    {
        var w = NewWarehouse();
        using (var c = _db.Open()) c.Execute("UPDATE master.Locations SET MaxLpnCount = 1 WHERE Id = @B", new { w.B });
        var p1 = Lpn(w, w.A); var p2 = Lpn(w, w.A);
        AddStock(w, w.A, 5m, pallet: p1);
        AddStock(w, w.A, 5m, pallet: p2);

        await _moves.MoveLpnAsync(T, p1, w.B, null, null);
        var ex = await Assert.ThrowsAsync<LocationCapacityException>(() => _moves.MoveLpnAsync(T, p2, w.B, null, null));
        Assert.NotNull(ex.Message);
    }

    [SqlFact]
    public async Task LpnOnHold_IsNotAllocatable()
    {
        var w = NewWarehouse();
        var plt = Lpn(w, w.A);
        var held = AddStock(w, w.A, 5m, pallet: plt);
        var free = AddStock(w, w.B, 5m);

        await _moves.SetLpnStatusAsync(T, plt, LpnStatuses.Hold, "รอ QC", null);
        var candidates = await _stock.For(T).GetAllocationCandidatesAsync(w.Id, w.Product, w.Owner, w.Ea);

        Assert.DoesNotContain(candidates, s => s.Id == held);
        Assert.Contains(candidates, s => s.Id == free);
    }

    [SqlFact]
    public async Task Receive_WithoutNumber_MakesCartonId()
    {
        var w = NewWarehouse();
        var tc = _db.TenantConnections;
        var receiving = new ReceivingService(_stock, new LotRepositoryFactory(tc), _lpns, NullLogger<ReceivingService>.Instance);

        var stock = await receiving.ReceiveStockAsync(T,
            new ReceiveStockRequest(w.A, w.Product, w.Owner, w.Ea, 12m, Pallet: new PalletInfo(null, LpnTypes.Carton)), null);

        using var c = _db.Open();
        var lpn = c.QuerySingle<(string Number, string Type, Guid? Loc, Guid? Owner)>(
            "SELECT PalletNumber, LpnType, LocationId, OwnerId FROM inventory.Pallets WHERE Id = @PalletId", stock);
        Assert.StartsWith("CTN-", lpn.Number);
        Assert.Equal("Carton", lpn.Type);
        Assert.Equal(w.A, lpn.Loc);
        Assert.Equal(w.Owner, lpn.Owner);
    }

    [SqlFact]
    public void Audit_BulkStatement_IsOneEvent()
    {
        var w = NewWarehouse();
        using var c = _db.Open();
        c.Execute(@"INSERT inventory.Pallets (Id, PalletNumber, Status, OwnerId)
                    SELECT NEWID(), CONCAT('BULK-', @Tag, '-', n), 'Active', @Owner
                    FROM (SELECT TOP 150 ROW_NUMBER() OVER (ORDER BY (SELECT 1)) n FROM sys.all_objects) x;", w);
        var before = c.ExecuteScalar<long>("SELECT ISNULL(MAX(Id), 0) FROM audit.ChangeLog");
        c.Execute("UPDATE inventory.Pallets SET Status = 'Hold' WHERE PalletNumber LIKE 'BULK-' + @Tag + '-%'", w);

        var rows = c.Query<(string Action, string BulkAction, int RowsAffected, string Changes, string Keys)>(@"
SELECT [Action], BulkAction, RowsAffected, Changes, Keys FROM audit.ChangeLog
WHERE Id > @before AND EntityType = 'inventory.Pallets'", new { before }).ToList();
        var e = Assert.Single(rows);
        Assert.Equal(("B", "U", 150), (e.Action, e.BulkAction, e.RowsAffected));
        Assert.Contains("\"f\":\"Status\",\"n\":\"Hold\",\"changedRows\":150", e.Changes);
        Assert.DoesNotContain("\"f\":\"OwnerId\"", e.Changes);
        Assert.Equal(150, c.ExecuteScalar<int>("SELECT COUNT(*) FROM OPENJSON(@keys)", new { keys = e.Keys }));
    }
}
