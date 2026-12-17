using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Carriers;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Off-platform order sent by a carrier without an API: released to WMS → parcel with our
// own label + COD row → operator keys tracking + delivered → COD collected → carrier
// statement imported → remitted / disputed / not found.
[Collection("oms-db")]
public sealed class CarrierCodTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;
    private readonly CarrierShippingService _carriers;

    public CarrierCodTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(db.TenantConnections), new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections), NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance);
        _carriers = new CarrierShippingService(db.Repos, Array.Empty<ICarrierAdapter>(), new NoProtector(), new NoLabels(),
            NullLogger<CarrierShippingService>.Instance);
    }

    private sealed record World(Guid Owner, string Tag, Guid Account);

    private async Task<World> NewWorldAsync()
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        var rp = _db.ReserveProduct(owner);
        c.Execute(@"DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
                    DECLARE @wh UNIQUEIDENTIFIER = NEWID(), @zone UNIQUEIDENTIFIER = NEWID(), @loc UNIQUEIDENTIFIER = NEWID();
                    INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'C-' + @tag, N'Owner ' + @tag, 'Customer3PL');" + OmsDbFixture.OwnerProductSql + @"

                    INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, 'CW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'A-01', SYSUTCDATETIME());
                    INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @loc, @product, @owner, @ea, 100, 0, SYSUTCDATETIME());
                    INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
            new { owner, tag, product = rp.Id, pcode = rp.Code });
        var ship = _db.Repos.Shipping(T);
        var own = (await ship.GetCarriersAsync()).Single(x => x.Code == "OWN");
        var account = await ship.SaveAccountAsync(new CarrierAccountSave(null, own.Id, owner, "ACC-" + tag, "บัญชี " + tag,
            true, "Operator", true, true, null, false), null);
        return new World(owner, tag, account);
    }

    // COD order released to WMS, then the carrier run books the parcel.
    private async Task<(Guid Order, ParcelRow Parcel)> ShipCodOrderAsync(World w, decimal price)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = w.Owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = "ผู้รับ " + w.Tag, RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductFor(w.Owner).Id, ProductCode = _db.ProductFor(w.Owner).Code, Quantity = 1, UnitPrice = price } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Field + ": " + p.Message)));
        var orderId = r.OrderId!.Value;
        var rel = await _release.ReleaseAsync(T, w.Owner, orderId, null, null);
        Assert.True(rel.Released, rel.Message ?? rel.HoldReason);

        await _carriers.RunAsync(T);
        var parcel = Assert.Single(await _db.Repos.Integration(T).GetParcelsForOrderAsync(w.Owner, orderId));
        return (orderId, parcel);
    }

    private string CodStatus(Guid parcelId) =>
        _db.Open().ExecuteScalar<string>("SELECT Status FROM shipping.CodCollections WHERE ParcelId = @parcelId", new { parcelId })!;

    [SqlFact]
    public async Task NoApiCarrier_ParcelReadyWithOwnLabel_CodPending()
    {
        var w = await NewWorldAsync();
        var (_, p) = await ShipCodOrderAsync(w, 250);
        Assert.Equal("Carrier", p.LabelSource);
        Assert.Equal("Ready", p.LabelStatus);
        Assert.Equal("LabelReady", p.Status);
        Assert.Null(p.TrackingNumber);
        Assert.Equal("Pending", CodStatus(p.Id));

        var cod = Assert.Single(await _db.Repos.Shipping(T).GetCodAsync(new CodFilter(w.Owner, null, null)));
        Assert.Equal(250m, cod.AmountDue);
        Assert.Equal("Operator", cod.RemitTo);

        // Another run doesn't make a second parcel.
        await _carriers.RunAsync(T);
        Assert.Single(await _db.Repos.Integration(T).GetParcelsForOrderAsync(w.Owner, cod.ChannelOrderId));
    }

    [SqlFact]
    public async Task Delivered_ThenStatement_RemitsOrDisputes()
    {
        var w = await NewWorldAsync();
        var ship = _db.Repos.Shipping(T);
        var (_, p1) = await ShipCodOrderAsync(w, 300);
        var (_, p2) = await ShipCodOrderAsync(w, 120);
        var (_, p3) = await ShipCodOrderAsync(w, 80);

        Assert.True(await ship.UpdateCarrierParcelAsync(w.Owner, p1.Id, "TH1" + w.Tag, "Delivered"));
        Assert.True(await ship.UpdateCarrierParcelAsync(w.Owner, p2.Id, "TH2" + w.Tag, "Delivered"));
        Assert.True(await ship.UpdateCarrierParcelAsync(w.Owner, p3.Id, "TH3" + w.Tag, "ReturnedToSender"));
        Assert.False(await ship.UpdateCarrierParcelAsync(_db.OwnerB, p1.Id, "X", null));   // other Owner
        await ship.SyncCarrierParcelsAsync();
        Assert.Equal("Collected", CodStatus(p1.Id));
        Assert.Equal("NotCollected", CodStatus(p3.Id));
        Assert.False(await ship.UpdateCarrierParcelAsync(w.Owner, p1.Id, null, "Lost"));    // already delivered

        var lines = await ship.ImportRemittanceAsync(w.Account, "R-" + w.Tag, DateTime.UtcNow.Date, new[]
        {
            new RemittanceLineInput("TH1" + w.Tag, 300),
            new RemittanceLineInput("TH2" + w.Tag, 100),
            new RemittanceLineInput("NOPE" + w.Tag, 50),
        }, null);
        Assert.Equal("Matched", lines.Single(l => l.TrackingNumber == "TH1" + w.Tag).MatchStatus);
        Assert.Equal("AmountDiffers", lines.Single(l => l.TrackingNumber == "TH2" + w.Tag).MatchStatus);
        Assert.Equal("NotFound", lines.Single(l => l.TrackingNumber == "NOPE" + w.Tag).MatchStatus);
        Assert.Equal("Remitted", CodStatus(p1.Id));
        Assert.Equal("Disputed", CodStatus(p2.Id));
        Assert.True(await ship.RemittanceExistsAsync(w.Account, "R-" + w.Tag));

        var sum = await ship.GetCodSummaryAsync(w.Owner);
        Assert.Equal((1, 300m, 1, 1), (sum.Remitted, sum.RemittedAmount, sum.Disputed, sum.NotCollected));
        var hist = Assert.Single(await ship.GetRemittancesAsync(w.Owner, 10));
        Assert.Equal((3, 1, "PartiallyMatched"), (hist.Lines, hist.Matched, hist.Status));

        // A later statement listing the same parcel again: already remitted, nothing changes.
        var again = await ship.ImportRemittanceAsync(w.Account, "R2-" + w.Tag, DateTime.UtcNow.Date,
            new[] { new RemittanceLineInput("TH1" + w.Tag, 300) }, null);
        Assert.Equal("AlreadyRemitted", Assert.Single(again).MatchStatus);
    }

    [SqlFact]
    public async Task OwnerPayout_ClaimsRemittedCod_ApprovePaidVoid()
    {
        var w = await NewWorldAsync();
        var ship = _db.Repos.Shipping(T);
        var payouts = new CodPayoutService(_db.Repos);
        var day = DateTime.UtcNow.AddHours(7).Date;
        var (_, p1) = await ShipCodOrderAsync(w, 300);
        var (_, p2) = await ShipCodOrderAsync(w, 200);
        var (_, p3) = await ShipCodOrderAsync(w, 50);
        foreach (var (p, n) in new[] { (p1, 1), (p2, 2), (p3, 3) })
            Assert.True(await ship.UpdateCarrierParcelAsync(w.Owner, p.Id, $"P{n}{w.Tag}", "Delivered"));
        await ship.SyncCarrierParcelsAsync();
        await ship.ImportRemittanceAsync(w.Account, "PA-" + w.Tag, day.AddDays(-3), new[] { new RemittanceLineInput("P1" + w.Tag, 300) }, null);
        await ship.ImportRemittanceAsync(w.Account, "PB-" + w.Tag, day, new[]
        {
            new RemittanceLineInput("P2" + w.Tag, 200),
            new RemittanceLineInput("P3" + w.Tag, 40),   // disputed: waits
        }, null);

        var early = await ship.GetPayoutCandidateAsync(w.Owner, day.AddDays(-1));
        Assert.Equal((1, 300m, 1), (early.Items, early.Amount, early.Disputed));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            payouts.CreateAsync(T, w.Owner, day.AddDays(-1), 300.01m, "fee", null, null));            // deductions > COD
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            payouts.CreateAsync(T, w.Owner, day.AddDays(-1), 10, null, null, null));                  // deduction needs a note
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            payouts.CreateAsync(T, w.Owner, day.AddDays(2), 0, null, null, null));                    // future cut-off
        var (first, firstNo) = await payouts.CreateAsync(T, w.Owner, day.AddDays(-1), 9, "ค่าธรรมเนียม 3%", null, null);
        Assert.StartsWith("CODP-", firstNo);
        var pay1 = (await ship.GetPayoutAsync(w.Owner, first))!;
        Assert.Equal((1, 300m, 9m, 291m, "Draft", day.AddDays(-3)), (pay1.ItemCount, pay1.GrossCod, pay1.Deductions, pay1.NetAmount, pay1.Status, pay1.PeriodFrom));
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.CreateAsync(T, w.Owner, day.AddDays(-1), 0, null, null, null)); // already claimed
        Assert.Null(await ship.GetPayoutAsync(_db.OwnerB, first));

        // Second payout up to today takes only P2; void releases it and a new payout claims it again.
        var (second, _) = await payouts.CreateAsync(T, w.Owner, day, 0, null, null, null);
        var line = Assert.Single(await ship.GetPayoutLinesAsync(w.Owner, second, 1, 50));
        Assert.Equal((200m, "P2" + w.Tag), (line.Amount, line.TrackingNumber));
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.VoidAsync(T, w.Owner, second, "", null));
        await payouts.VoidAsync(T, w.Owner, second, "wrong cut-off", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.VoidAsync(T, w.Owner, second, "again", null));
        Assert.Empty(await ship.GetPayoutLinesAsync(w.Owner, second, 1, 0));
        var (third, _) = await payouts.CreateAsync(T, w.Owner, day, 0, null, null, null);
        Assert.Equal(200m, (await ship.GetPayoutAsync(w.Owner, third))!.NetAmount);

        // Draft → Approved → Paid; paid needs approval first and a reference; paid can't be voided.
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.MarkPaidAsync(T, w.Owner, first, day, "TX1", null));
        await payouts.ApproveAsync(T, w.Owner, first, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.ApproveAsync(T, w.Owner, first, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.MarkPaidAsync(T, w.Owner, first, day, " ", null));
        await payouts.MarkPaidAsync(T, w.Owner, first, day, "TX1", null);
        Assert.Equal(("Paid", "TX1"), ((await ship.GetPayoutAsync(w.Owner, first))!.Status, (await ship.GetPayoutAsync(w.Owner, first))!.PaymentRef));
        await Assert.ThrowsAsync<InvalidOperationException>(() => payouts.VoidAsync(T, w.Owner, first, "too late", null));
        Assert.Equal(3, (await ship.GetPayoutsAsync(w.Owner, 10)).Count);
        Assert.Equal(0, (await ship.GetPayoutCandidateAsync(w.Owner, day)).Items);
    }

    [SqlFact]
    public async Task NoCodAccount_OrderWaits_NoParcel()
    {
        var w = await NewWorldAsync();
        using (var c = _db.Open())
            c.Execute("UPDATE shipping.CarrierAccounts SET CodEnabled = 0, CodRemitTo = 'None' WHERE Id = @id", new { id = w.Account });
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = w.Owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = "ผู้รับ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductFor(w.Owner).Id, ProductCode = _db.ProductFor(w.Owner).Code, Quantity = 1, UnitPrice = 99 } },
        }, null);
        Assert.True((await _release.ReleaseAsync(T, w.Owner, r.OrderId!.Value, null, null)).Released);
        await _carriers.RunAsync(T);
        Assert.Empty(await _db.Repos.Integration(T).GetParcelsForOrderAsync(w.Owner, r.OrderId!.Value));
        var job = _db.Open().QuerySingle<(string Status, string? LastError)>(
            @"SELECT j.Status, j.LastError FROM integration.OutboundJobs j JOIN oms.FulfillmentOrders fo ON fo.Id = j.EntityId
              WHERE fo.ChannelOrderId = @id AND j.JobType = 'RequestCarrierLabel'", new { id = r.OrderId });
        Assert.Equal("RetryScheduled", job.Status);
        Assert.Contains("COD", job.LastError);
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
