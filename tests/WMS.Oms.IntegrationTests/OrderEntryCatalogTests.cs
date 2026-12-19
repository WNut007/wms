using Dapper;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Order entry speed paths on a real database: the whole-catalogue call, the batch
// lookups used when saving, and lines saved in one statement with their weight.
[Collection("oms-db")]
public sealed class OrderEntryCatalogTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;

    public OrderEntryCatalogTests(OmsDbFixture db) => _db = db;

    // A carton conversion (12 EA, 3.6 kg) so weights exist for both units. Idempotent.
    private Guid EnsureCarton()
    {
        using var c = _db.Open();
        return c.ExecuteScalar<Guid>(@"
            DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
            IF NOT EXISTS (SELECT 1 FROM master.UnitsOfMeasure WHERE Code = 'TCTN')
                INSERT master.UnitsOfMeasure (Id, Code, Name, Type, IsBase, IsActive, CreatedAt)
                SELECT NEWID(), 'TCTN', N'ลังทดสอบ', Type, 0, 1, SYSUTCDATETIME() FROM master.UnitsOfMeasure WHERE Code = 'EA';
            DECLARE @ctn UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'TCTN');
            -- TEST-001 gets its own Pack Key: EA (0.3 kg) + TCTN of 12 (3.6 kg)
            IF NOT EXISTS (SELECT 1 FROM master.PackKeys WHERE Code = 'PK-TEST-001')
            BEGIN
                DECLARE @pk UNIQUEIDENTIFIER = NEWID();
                INSERT master.PackKeys (Id, Code, Name, BaseUomId) VALUES (@pk, 'PK-TEST-001', N'TEST-001', @ea);
                INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, WeightKg) VALUES
                    (@pk, 1, 'Piece', @ea, 1, 0.3), (@pk, 2, 'Carton', @ctn, 12, 3.6);
                UPDATE master.Products SET PackKeyId = @pk WHERE Id = @p;
            END
            SELECT @ctn;", new { p = _db.ProductId });
    }

    [SqlFact]
    public async Task Catalog_ReturnsOwnersProductsWithUnitsAndWeights()
    {
        var ctn = EnsureCarton();
        var cat = await _db.Repos.Catalog(T).GetOwnerCatalogAsync(_db.OwnerA, 5000);

        Assert.True(cat.Complete);
        var p = Assert.Single(cat.Products, x => x.ProductId == _db.ProductId);
        Assert.Equal("A-SKU-1", p.OwnerSku);
        var units = cat.Uoms.Where(u => u.ProductId == _db.ProductId).ToList();
        Assert.Equal(0.3m, units.Single(u => u.IsBase).WeightKg);          // 3.6 / 12 per EA
        Assert.Equal(3.6m, units.Single(u => u.UomId == ctn).WeightKg);
    }

    [SqlFact]
    public async Task BatchLookups_MatchCodeOrOwnerSku_ForThisOwnerOnly()
    {
        var hits = await _db.Repos.Catalog(T).FindOwnerProductsAsync(_db.OwnerA, new[] { "TEST-001", "A-SKU-1", "B-SKU-1", "NOPE" });
        Assert.Equal(new[] { "A-SKU-1", "TEST-001" }, hits.Select(h => h.Key).OrderBy(k => k).ToArray());
        Assert.All(hits, h => Assert.Equal(_db.ProductId, h.ProductId));
    }

    [SqlFact]
    public async Task Save_ManyLines_OneInsert_WithWeights()
    {
        var ctn = EnsureCarton();
        var svc = new ChannelOrderService(_db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var r = new OffPlatformOrderRequest
        {
            OwnerId = _db.OwnerA, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = "คุณน้ำหนัก", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ห้วยแก้ว", PaymentMethod = "Prepaid",
        };
        for (var i = 0; i < 60; i++)
            r.Lines.Add(new OffPlatformOrderLineRequest { ProductCode = i % 2 == 0 ? "TEST-001" : "A-SKU-1", UomId = i % 3 == 0 ? ctn : null, Quantity = 2, UnitPrice = 10 });

        var res = await svc.CreateManualAsync(T, r, null);
        Assert.True(res.Ok, string.Join("; ", res.Problems.Select(p => p.Message)));

        using var c = _db.Open();
        var rows = (await c.QueryAsync<(int LineNumber, decimal? WeightKg, string ExternalVariationId)>(
            "SELECT LineNumber, WeightKg, ExternalVariationId FROM oms.ChannelOrderLines WHERE ChannelOrderId = @id ORDER BY LineNumber",
            new { id = res.OrderId })).ToList();
        Assert.Equal(Enumerable.Range(1, 60), rows.Select(x => x.LineNumber));
        Assert.Equal(7.2m, rows[0].WeightKg);   // 2 cartons × 3.6
        Assert.Equal(0.6m, rows[1].WeightKg);   // 2 EA × 0.3
    }
}
