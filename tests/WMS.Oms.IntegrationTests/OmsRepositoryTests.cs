using Dapper;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;
using Xunit;

namespace WMS.Oms.IntegrationTests;

[Collection("oms-db")]
public sealed class OmsRepositoryTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;

    public OmsRepositoryTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
    }

    private OffPlatformOrderRequest Request(Guid owner, string name) => new()
    {
        OwnerId = owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = name, RecipientPhone = "0812345678",
        PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "12/3 ถ.ห้วยแก้ว",
        PaymentMethod = "COD",
        Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductFor(owner).Id, ProductCode = _db.ProductFor(owner).Code, Quantity = 2, UnitPrice = 150 } },
    };

    private async Task<Guid> CreateAsync(Guid owner, string name)
    {
        var r = await _orders.CreateManualAsync(T, Request(owner, name), null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Field + ": " + p.Message)));
        return r.OrderId!.Value;
    }

    [SqlFact]
    public async Task Create_WritesHeaderLinesHistory_AndNumbersPerOwnerShop()
    {
        var id = await CreateAsync(_db.OwnerA, "คุณเอ");
        var d = await _db.Repos.Orders(T).GetDetailAsync(_db.OwnerA, id);

        Assert.NotNull(d);
        Assert.StartsWith("MN-", d!.Header.ExternalOrderId);
        Assert.Equal("Received", d.Header.Status);
        Assert.Equal(300m + 0m, d.Header.TotalAmount);
        Assert.Equal(300m, d.Header.CodAmount);
        Assert.Single(d.Lines);
        Assert.Equal("Received", Assert.Single(d.History).ToStatus);
    }

    [SqlFact]
    public async Task OtherOwnersOrders_AreInvisible()
    {
        var mine = await CreateAsync(_db.OwnerA, "เจ้า A");
        var theirs = await CreateAsync(_db.OwnerB, "เจ้า B");
        var repo = _db.Repos.Orders(T);

        Assert.Null(await repo.GetDetailAsync(_db.OwnerA, theirs));
        Assert.NotNull(await repo.GetDetailAsync(_db.OwnerB, theirs));

        var page = await repo.GetPageAsync(new ChannelOrderQuery(_db.OwnerA, PageSize: 200));
        Assert.Contains(page.Items, r => r.Id == mine);
        Assert.DoesNotContain(page.Items, r => r.Id == theirs);
        Assert.All(page.Items, r => Assert.Equal("Self-owned Inventory", r.OwnerName));

        // Hold on another Owner's order is refused, not applied.
        var d = await repo.GetDetailAsync(_db.OwnerB, theirs);
        await Assert.ThrowsAnyAsync<Exception>(() => _orders.HoldAsync(T, _db.OwnerA, theirs, d!.Header.Version, "x", null));
        Assert.Equal("Received", (await repo.GetDetailAsync(_db.OwnerB, theirs))!.Header.Status);
    }

    [SqlFact]
    public async Task HoldThenRelease_RecordsHistory_AndRejectsStaleVersion()
    {
        var id = await CreateAsync(_db.OwnerA, "คุณพัก");
        var repo = _db.Repos.Orders(T);
        var v = (await repo.GetDetailAsync(_db.OwnerA, id))!.Header.Version;

        await _orders.HoldAsync(T, _db.OwnerA, id, v, "ลูกค้าขอเลื่อน", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _orders.HoldAsync(T, _db.OwnerA, id, v, "ซ้ำ", null));

        var held = (await repo.GetDetailAsync(_db.OwnerA, id))!;
        Assert.Equal("OnHold", held.Header.Status);
        Assert.Contains(held.Holds, h => h.ReasonCode == "ManualHold" && h.Status == "Open");

        await _orders.ReleaseAsync(T, _db.OwnerA, id, held.Header.Version, null);
        var back = (await repo.GetDetailAsync(_db.OwnerA, id))!;
        Assert.Equal("Received", back.Header.Status);
        Assert.DoesNotContain(back.Holds, h => h.Status == "Open");
        Assert.Equal(new[] { "Received", "OnHold", "Received" }, back.History.OrderBy(h => h.Id).Select(h => h.ToStatus));
    }

    [SqlFact]
    public async Task KeysetPaging_WalksForwardAndBack_WithoutGapsOrRepeats()
    {
        using (var c = _db.Open())
        {
            var shop = await _db.Repos.Shops(T).EnsureOffPlatformShopAsync(_db.OwnerB, "IMPORT", null);
            // 35 orders: pairs share an OrderedAt (Id tie-break) and the times differ by
            // microseconds (a DATETIME cursor would round them and skip rows).
            await c.ExecuteAsync(@"
INSERT oms.ChannelOrders (OwnerId, ShopId, ChannelId, ExternalOrderId, OrderedAt, Status, RecipientName)
SELECT @owner, @shop, @channel, CONCAT('PG-', n), DATEADD(MICROSECOND, (n / 2) * 7, CONVERT(DATETIME2, '2026-11-01T03:00:00')), 'Received', N'เพจ'
FROM (SELECT TOP (35) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) x",
                new { owner = _db.OwnerB, shop = shop.Id, channel = shop.ChannelId });
        }
        var repo = _db.Repos.Orders(T);
        var q = new ChannelOrderQuery(_db.OwnerB, Search: "PG-", PageSize: 10);

        var seen = new List<Guid>();
        var pages = new List<ChannelOrderPage>();
        var page = await repo.GetPageAsync(q);
        pages.Add(page);
        seen.AddRange(page.Items.Select(i => i.Id));
        while (page.HasNext)
        {
            page = await repo.GetPageAsync(q with { After = page.Last });
            pages.Add(page);
            seen.AddRange(page.Items.Select(i => i.Id));
        }
        Assert.Equal(35, seen.Count);
        Assert.Equal(35, seen.Distinct().Count());
        Assert.Equal(4, pages.Count);

        var back = await repo.GetPageAsync(q with { Before = pages[2].First });
        Assert.Equal(pages[1].Items.Select(i => i.Id), back.Items.Select(i => i.Id));
    }

    [SqlFact]
    public async Task BulkJob_StartsApplyOnce_AndTruncatesLongValues()
    {
        var jobs = _db.Repos.BulkJobs(T);
        var job = new BulkJob { OwnerId = _db.OwnerA, JobType = "OrderImport", Mode = "Import", FileName = "a.xlsx", Status = "Uploaded" };
        await jobs.CreateAsync(job, null);
        Assert.True(await jobs.SetStatusAsync(job.Id, "Uploaded", "Validating", null));
        await jobs.SaveValidationAsync(job.Id, 2, 1, 0, 1,
            new[] { new BulkJobRow(3, "Error", "SKU", new string('x', 900), "UnknownSku", new string('ย', 900)) }, null);

        var saved = await jobs.GetAsync(job.Id);
        Assert.Equal("Validated", saved!.Status);
        var row = Assert.Single(await jobs.GetRowsAsync(job.Id, 10));
        Assert.Equal(400, row.RawValue!.Length);
        Assert.Equal(400, row.Message.Length);

        Assert.True(await jobs.StartApplyAsync(job.Id, "AllOrNothing", null));
        Assert.False(await jobs.StartApplyAsync(job.Id, "AllOrNothing", null));
        Assert.Equal("AllOrNothing", (await jobs.GetAsync(job.Id))!.OnError);
        Assert.Contains(await jobs.GetRecentAsync(_db.OwnerA, 10), j => j.Id == job.Id);
        Assert.DoesNotContain(await jobs.GetRecentAsync(_db.OwnerB, 10), j => j.Id == job.Id);
    }
}
