using Dapper;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Drafts;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Order entry grid on a real database: lines saved one by one into a draft, server paging with
// newest-first and search, insert / duplicate / move keep the line numbers right, delete and its
// undo, bulk unit change by code, and confirm = one order per delivery point. Other owners see nothing.
[Collection("oms-db")]
public sealed class OrderDraftTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly OrderDraftService _drafts;
    private readonly ChannelOrderService _orders;

    public OrderDraftTests(OmsDbFixture db)
    {
        _db = db;
        var cache = new MemoryCache(new MemoryCacheOptions());
        _orders = new ChannelOrderService(db.Repos, cache);
        _drafts = new OrderDraftService(db.Repos, _orders, cache);
    }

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

    private static OffPlatformOrderRequest Header(Guid owner) => new()
    {
        OwnerId = owner, OrderedAt = DateTime.UtcNow, RecipientName = "ลูกค้าหลัก", RecipientPhone = "0812345678",
        PostalCode = "50200", AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "Prepaid",
    };

    private DraftLineInput Line(decimal qty, Guid? uom = null, Guid? point = null) =>
        new(_db.ProductId, "TEST-001", uom, qty, 10, 0, point);

    [SqlFact]
    public async Task Lines_PageInsertDuplicateMoveDeleteUndo()
    {
        var owner = _db.OwnerA;
        var ctn = EnsureCarton();
        var id = await _drafts.StartAsync(T, owner, "{\"recipientName\":\"x\"}", null);

        var ids = new List<long>();
        for (var i = 1; i <= 5; i++)
            ids.Add((await _drafts.AddLineAsync(T, owner, id, Line(i), null, null)).Rows.Single().Id);

        // newest first: 5,4,3,... with real numbers; in order: 1..5
        var repo = _db.Repos.OrderDrafts(T);
        var page = await repo.GetLinesPageAsync(owner, id, null, true, 0, 2);
        Assert.Equal(new[] { 5, 4 }, page.Rows.Select(r => r.LineNo));
        Assert.Equal(5, page.Totals.Lines);
        Assert.Equal(15, page.Totals.Quantity);
        Assert.Equal(150, page.Totals.Amount);
        page = await repo.GetLinesPageAsync(owner, id, null, false, 2, 2);
        Assert.Equal(new[] { 3m, 4m }, page.Rows.Select(r => r.Quantity));

        // insert before line #2 → it becomes #2, the old #2 is #3
        var ins = await _drafts.AddLineAsync(T, owner, id, Line(9), ids[1], null);
        Assert.Equal(2, ins.Rows.Single().LineNo);
        // duplicate #1 → copy is #2
        var dup = await _drafts.DuplicateAsync(T, owner, id, new[] { ids[0] }, null);
        Assert.Equal(2, dup.Rows.Single().LineNo);
        var order = (await _drafts.GetPageAsync(T, owner, id, null, false, 1, 50)).Rows.Select(r => r.Quantity).ToArray();
        Assert.Equal(new[] { 1m, 1m, 9m, 2m, 3m, 4m, 5m }, order);

        // move line qty 5 to before qty 9; then to the end
        await _drafts.MoveAsync(T, owner, id, ids[4], ins.Rows.Single().Id, null);
        order = (await _drafts.GetPageAsync(T, owner, id, null, false, 1, 50)).Rows.Select(r => r.Quantity).ToArray();
        Assert.Equal(new[] { 1m, 1m, 5m, 9m, 2m, 3m, 4m }, order);

        // delete two, undo: same order back
        await _drafts.SetDeletedAsync(T, owner, id, new[] { ids[1], ids[3] }, true, null);
        order = (await _drafts.GetPageAsync(T, owner, id, null, false, 1, 50)).Rows.Select(r => r.Quantity).ToArray();
        Assert.Equal(new[] { 1m, 1m, 5m, 9m, 3m }, order);
        await _drafts.SetDeletedAsync(T, owner, id, new[] { ids[1], ids[3] }, false, null);
        order = (await _drafts.GetPageAsync(T, owner, id, null, false, 1, 50)).Rows.Select(r => r.Quantity).ToArray();
        Assert.Equal(new[] { 1m, 1m, 5m, 9m, 2m, 3m, 4m }, order);

        // bulk unit change by code: weight follows the unit; undo writes the old values back
        var edit = await _drafts.EditAsync(T, owner, id, new[] { ids[0], ids[2] }, new DraftLinePatch(UomCode: "TCTN"), null);
        Assert.All(edit.Change.Rows, r => { Assert.Equal(ctn, r.UomId); Assert.Equal(3.6m, r.WeightKg); });
        Assert.Equal(2, edit.Before.Count);
        await _drafts.RestoreValuesAsync(T, owner, id, edit.Before, null);
        var back = (await _drafts.GetPageAsync(T, owner, id, "TEST", false, 1, 50)).Rows.Single(r => r.Id == ids[2]);
        Assert.Equal("EA", back.UomCode);

        // search with no hit = empty page, totals still the whole draft
        var none = await _drafts.GetPageAsync(T, owner, id, "zzz-no", false, 1, 50);
        Assert.Empty(none.Rows);
        Assert.Equal(0, none.Filtered);
        Assert.Equal(7, none.Totals.Lines);

        // another owner cannot read or write this draft
        Assert.Empty((await _drafts.GetPageAsync(T, _db.OwnerB, id, null, false, 1, 50)).Rows);
        var bLine = new DraftLineInput(_db.ProductFor(_db.OwnerB).Id, _db.ProductFor(_db.OwnerB).Code, null, 1, 10, 0, null);
        await Assert.ThrowsAsync<DraftClosedException>(() => _drafts.AddLineAsync(T, _db.OwnerB, id, bLine, null, null));
    }

    [SqlFact]
    public async Task Submit_SplitsByDeliveryPoint_AndClosesDraft()
    {
        var owner = _db.OwnerA;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var north = await _drafts.SaveDeliveryPointAsync(T, owner, new DeliveryPointInput(null, "ภาคเหนือ", "สาขา " + tag, null,
            "ผู้รับสาขา", "0811111111", "50200", _db.SubDistrictId, "9 ถ.สาขา", true, 0), null);
        var id = await _drafts.StartAsync(T, owner, null, null);
        await _drafts.AddLineAsync(T, owner, id, Line(2), null, null);
        await _drafts.AddLineAsync(T, owner, id, Line(3, point: north), null, null);
        await _drafts.AddLineAsync(T, owner, id, Line(4), null, null);

        // a header without address fails on the order that has no delivery point; nothing created
        var bad = Header(owner);
        bad.AddressLine = "";
        var fail = await _drafts.SubmitAsync(T, owner, id, bad, null);
        Assert.False(fail.Ok);
        Assert.Empty(fail.Orders);
        Assert.Contains(fail.Problems, p => p.Field == "AddressLine");

        var h = Header(owner);
        h.SubDistrictId = _db.SubDistrictId;
        var ok = await _drafts.SubmitAsync(T, owner, id, h, null);
        Assert.True(ok.Ok, string.Join(", ", ok.Problems.Select(p => p.Message)));
        Assert.Equal(2, ok.Orders.Count);
        Assert.Equal(2, ok.Orders[0].Lines);
        Assert.Equal("สาขา " + tag, ok.Orders[1].DeliveryPoint);

        var branch = await _orders.GetDetailAsync(T, owner, ok.Orders[1].Id);
        Assert.Equal("ผู้รับสาขา", branch!.Header.RecipientName);
        Assert.Equal(3, Assert.Single(branch.Lines).Quantity);

        var draft = await _db.Repos.OrderDrafts(T).GetDraftAsync(owner, id);
        Assert.Equal("Submitted", draft!.Status);
        await Assert.ThrowsAsync<DraftClosedException>(() => _drafts.SubmitAsync(T, owner, id, h, null));
    }
}
