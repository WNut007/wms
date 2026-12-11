using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Billing;
using WMS.BLL.Services.Oms.Carriers;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Billing;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// 3PL billing on a real database: facts collected once (receipt, WMS shipment, parcel, storage count),
// a cancelled receipt dropped, priced by the owner's rate card, manual charge + minimum, confirm, invoice
// with VAT / withholding, void invoice → run confirmed again; other owners see nothing.
[Collection("oms-db")]
public sealed class BillingTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _release;
    private readonly CarrierShippingService _carriers;
    private readonly BillingService _billing;

    public BillingTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(db.TenantConnections), new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections), NullLogger<SalesOrderService>.Instance);
        _release = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance);
        _carriers = new CarrierShippingService(db.Repos, Array.Empty<ICarrierAdapter>(), new NoProtector(), new NoLabels(),
            NullLogger<CarrierShippingService>.Instance);
        _billing = new BillingService(db.BillingRepos);
    }

    private sealed record World(Guid Owner, string Tag, Guid Warehouse, Guid Location);

    private async Task<World> NewWorldAsync()
    {
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        Guid wh = Guid.NewGuid(), loc = Guid.NewGuid();
        c.Execute(@"DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
                    DECLARE @zone UNIQUEIDENTIFIER = NEWID();
                    INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'BL-' + @tag, N'Owner ' + @tag, 'Customer3PL');
                    INSERT master.ProductOwners (Id, ProductId, OwnerId, IsPreferred, IsActive, EffectiveFrom, CreatedAt)
                        VALUES (NEWID(), @product, @owner, 0, 1, '2026-01-01', SYSUTCDATETIME());
                    INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, 'BW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'B-01', SYSUTCDATETIME());
                    INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @loc, @product, @owner, @ea, 100, 0, SYSUTCDATETIME());
                    INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
            new { owner, tag, product = _db.ProductId, wh, loc });
        var ship = _db.Repos.Shipping(T);
        var own = (await ship.GetCarriersAsync()).Single(x => x.Code == "OWN");
        await ship.SaveAccountAsync(new CarrierAccountSave(null, own.Id, owner, "BA-" + tag, "บัญชี " + tag, true, "Owner", true, true, null, false), null);
        return new World(owner, tag, wh, loc);
    }

    private Guid Receipt(World w, decimal qty, string number)
    {
        var id = Guid.NewGuid();
        _db.Open().Execute(
            @"DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
              INSERT inbound.ReceivingHeaders (Id, ReceivingNumber, WarehouseId, ReceivedAt, Status) VALUES (@id, @number, @wh, SYSUTCDATETIME(), 'Posted');
              INSERT inbound.ReceivingLines (ReceivingHeaderId, LineNumber, ProductId, UomId, OwnerId, LocationId, ReceivedQuantity)
              VALUES (@id, 1, @p, @ea, @owner, @loc, @qty), (@id, 2, @p, @ea, @owner, @loc, 1);",
            new { id, number, wh = w.Warehouse, p = _db.ProductId, owner = w.Owner, loc = w.Location, qty });
        return id;
    }

    // A released, label-booked COD order whose WMS sales order is picked and shipped.
    private async Task<Guid> ShippedOrderAsync(World w, decimal qty)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = w.Owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), RecipientName = "ผู้รับ " + w.Tag, RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductId, ProductCode = "TEST-001", Quantity = qty, UnitPrice = 100 } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Message)));
        Assert.True((await _release.ReleaseAsync(T, w.Owner, r.OrderId!.Value, null, null)).Released);
        await _carriers.RunAsync(T);
        _db.Open().Execute(
            @"UPDATE l SET PickedQuantity = l.OrderedQuantity FROM outbound.SalesOrderLines l
              JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = l.SalesOrderId WHERE fo.ChannelOrderId = @id;
              INSERT outbound.Shipments (ShipmentNumber, SalesOrderId, Status, ShippedAt)
              SELECT 'SH-' + LEFT(CONVERT(VARCHAR(36), NEWID()), 8), fo.SalesOrderId, 'Shipped', SYSUTCDATETIME()
              FROM oms.FulfillmentOrders fo WHERE fo.ChannelOrderId = @id;
              UPDATE oms.FulfillmentOrders SET Status = 'Shipped', ShippedAt = SYSUTCDATETIME() WHERE ChannelOrderId = @id;
              UPDATE oms.ChannelOrders SET Status = 'Shipped' WHERE Id = @id;", new { id = r.OrderId });
        return r.OrderId!.Value;
    }

    private IReadOnlyDictionary<string, int> Activities(World w) =>
        _db.Open().Query<(string Type, int N)>(
            "SELECT ActivityType, COUNT(*) FROM billing.BillableActivities WHERE OwnerId = @owner GROUP BY ActivityType", new { owner = w.Owner })
            .ToDictionary(x => x.Type, x => x.N);

    private async Task<Guid> CardAsync(World w, decimal? minimum = null)
    {
        var today = BillingService.TodayBangkok(TimeProvider.System);
        var id = await _billing.SaveRateCardAsync(T, w.Owner,
            new RateCardHeaderInput(null, "std", "เรทมาตรฐาน", new DateTime(today.Year, today.Month, 1).AddMonths(-1), null, minimum, 0), null);
        await _billing.SaveRateLineAsync(T, w.Owner, id, "Receiving", "PerEach", 1m, null, null, null, null, null, null);
        await _billing.SaveRateLineAsync(T, w.Owner, id, "PickOrder", "PerOrderTiered", null, "PiecesPerOrder", null, null, null, "1-2=20\n3+=35", null);
        await _billing.SaveRateLineAsync(T, w.Owner, id, "Pack", "PerParcel", 5m, null, null, null, null, null, null);
        await _billing.SaveRateLineAsync(T, w.Owner, id, "Shipping", "PassThrough", null, null, null, 10m, null, null, null);
        await _billing.SaveRateLineAsync(T, w.Owner, id, "Storage", "PerDay", 2m, null, "Location", null, null, null, null);
        await _billing.SaveSurchargeAsync(T, w.Owner, id,
            new SurchargeInput("cod", "ค่าธรรมเนียม COD", "Shipping", "CodAmount", "Actual", "PerParcel", 0.01m, null, null, "Percent", 2m), null);
        Assert.True(await _db.BillingRepos.Billing(T).SetRateCardStatusAsync(w.Owner, id, "Draft", "Active", null));
        return id;
    }

    // Billing is shared: the tenant's plan decides which module feeds it. OMS → order work, WMS → warehouse work.
    [SqlFact]
    public async Task Collect_FollowsPlan_OmsFeedsOrders_WmsFeedsWarehouse()
    {
        var w = await NewWorldAsync();
        Receipt(w, 4, "GRP-" + w.Tag);
        await ShippedOrderAsync(w, 2);

        var omsOnly = new BillingService(_db.BillingRepos, new FixedModules(new WMS.Common.Multitenancy.TenantModules(false, true, true)));
        Assert.Equal(BillingSources.Orders, await omsOnly.GetSourcesAsync(T));
        await omsOnly.CollectAsync(T);
        var acts = Activities(w);
        Assert.Equal(1, acts["OrderHandling"]);
        Assert.Equal(1, acts["Shipping"]);
        Assert.False(acts.ContainsKey("Receiving") || acts.ContainsKey("PickOrder") || acts.ContainsKey("Storage"));

        var wmsOnly = new BillingService(_db.BillingRepos, new FixedModules(new WMS.Common.Multitenancy.TenantModules(true, false, true)));
        Assert.Equal(BillingSources.Warehouse, await wmsOnly.GetSourcesAsync(T));
        await wmsOnly.CollectAsync(T);
        acts = Activities(w);
        Assert.Equal((1, 1, 1, 1), (acts["Receiving"], acts["PickOrder"], acts["Pack"], acts["Storage"]));
        Assert.Equal(1, acts["OrderHandling"]);   // nothing doubled
    }

    private sealed class FixedModules(WMS.Common.Multitenancy.TenantModules m) : WMS.Common.Multitenancy.ITenantModuleReader
    {
        public Task<WMS.Common.Multitenancy.TenantModules> GetAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(m);
        public void Invalidate(Guid tenantId) { }
    }

    [SqlFact]
    public async Task CollectPriceConfirmInvoice_EndToEnd()
    {
        var w = await NewWorldAsync();
        var repo = _db.BillingRepos.Billing(T);
        Receipt(w, 10, "GR-" + w.Tag);
        var cancelled = Receipt(w, 50, "GRX-" + w.Tag);
        await ShippedOrderAsync(w, 3);   // COD 300

        await _billing.CollectAsync(T);
        var acts = Activities(w);
        Assert.Equal(2, acts["Receiving"]);
        Assert.Equal((1, 1, 1, 1, 1), (acts["PickOrder"], acts["PickPiece"], acts["Pack"], acts["Shipping"], acts["Storage"]));
        Assert.Equal(1, acts["OrderHandling"]);   // OMS feed: one per fulfillment order that left
        await _billing.CollectAsync(T);                       // idempotent
        Assert.Equal(acts, Activities(w));

        // Cancelled receipt drops out; parcel cost arriving later is picked up.
        _db.Open().Execute(
            @"UPDATE inbound.ReceivingHeaders SET Status = 'Cancelled', CancelledAt = SYSUTCDATETIME() WHERE Id = @cancelled;
              UPDATE p SET ShippingCost = 40, WeightKg = 1.2 FROM shipping.Parcels p
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId WHERE fo.OwnerId = @owner;",
            new { cancelled, owner = w.Owner });
        await _billing.CollectAsync(T);
        Assert.Equal(1, Activities(w)["Receiving"]);

        await CardAsync(w, minimum: 200);
        var today = BillingService.TodayBangkok(TimeProvider.System);
        var (runId, outcome) = await _billing.CalculateMonthAsync(T, w.Owner, today.Year, today.Month, null);
        // Receiving 11 × 1 + PickOrder 3 pcs → 35 + Pack 1 × 5 + Shipping 40 × 1.1 = 44 + COD 2% of 300 = 6 + Storage 1 × 2 = 103
        // → minimum 200 tops up 97.
        Assert.Equal(200m, outcome.Total);
        var run = (await repo.GetRunAsync(w.Owner, runId, 100))!;
        Assert.Equal("Calculated", run.Run.Status);
        Assert.Equal(97m, run.Charges.Single(c => c.ChargeType == "MinimumTopUp").Amount);
        Assert.Equal(1, run.Types.Single(t => t.ActivityType == "PickPiece").Unpriced);   // not on the card
        Assert.Equal(1, run.Types.Single(t => t.ActivityType == "OrderHandling").Unpriced);
        Assert.All(run.Types.Where(t => t.ActivityType is not ("PickPiece" or "OrderHandling")), t => Assert.Equal(0, t.Unpriced));

        // Manual charge: total moves, top-up shrinks.
        await _billing.AddManualChargeAsync(T, w.Owner, runId, "ค่าแรงนับสต็อก", 2, 30, null);
        run = (await repo.GetRunAsync(w.Owner, runId, 100))!;
        Assert.Equal(200m, run.Run.Total);
        Assert.Equal(37m, run.Charges.Single(c => c.ChargeType == "MinimumTopUp").Amount);

        // Same month again → same run, same result.
        Assert.Equal(runId, (await _billing.CalculateMonthAsync(T, w.Owner, today.Year, today.Month, null)).RunId);
        Assert.Single(await repo.GetRunsAsync(w.Owner));

        Assert.True(await repo.ConfirmRunAsync(w.Owner, runId, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.RecalculateAsync(T, w.Owner, runId, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.AddManualChargeAsync(T, w.Owner, runId, "x", 1, 1, null));

        var inv = await _billing.CreateInvoiceAsync(T, w.Owner, runId, new InvoiceInput(today, today.AddDays(30), 7, 3), null);
        var doc = (await repo.GetInvoiceAsync(w.Owner, inv))!;
        Assert.Equal((200m, 14m, 6m, 214m, 208m), (doc.Invoice.SubTotal, doc.Invoice.VatAmount, doc.Invoice.WhtAmount,
            doc.Invoice.GrandTotal, doc.Invoice.NetPayable));
        Assert.Equal(200m, doc.Lines.Sum(l => l.Amount));
        Assert.StartsWith("INV-", doc.Invoice.InvoiceNumber);
        Assert.Equal("Invoiced", (await repo.GetRunAsync(w.Owner, runId, 0))!.Run.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _billing.CreateInvoiceAsync(T, w.Owner, runId, new InvoiceInput(today, null, 7, 0), null));
        Assert.False(await repo.VoidRunAsync(w.Owner, runId, null));      // live invoice

        // Void the draft invoice → run confirmed again, charges unlinked; issue the next one.
        Assert.True(await repo.VoidInvoiceAsync(w.Owner, inv, null));
        Assert.Equal("Confirmed", (await repo.GetRunAsync(w.Owner, runId, 0))!.Run.Status);
        Assert.Equal(0, _db.Open().ExecuteScalar<int>(
            "SELECT COUNT(*) FROM billing.ChargeLines WHERE BillingRunId = @runId AND InvoiceLineId IS NOT NULL", new { runId }));
        var inv2 = await _billing.CreateInvoiceAsync(T, w.Owner, runId, new InvoiceInput(today, null, 7, 0), null);
        Assert.NotEqual(doc.Invoice.InvoiceNumber, (await repo.GetInvoiceAsync(w.Owner, inv2))!.Invoice.InvoiceNumber);
        Assert.True(await repo.SetInvoiceStatusAsync(w.Owner, inv2, "Draft", "Issued", null));
        Assert.False(await repo.VoidInvoiceAsync(w.Owner, inv2, null));    // issued: needs a credit note
        Assert.True(await repo.SetInvoiceStatusAsync(w.Owner, inv2, "Issued", "Paid", null));

        // Credit notes: only on issued/paid invoices, per line up to the line amount, in total up to the subtotal.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.CreateCreditNoteAsync(T, w.Owner, inv, 10, null, "voided invoice", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 10, null, "x", null));
        var line = (await repo.GetInvoiceAsync(w.Owner, inv2))!.Lines.OrderBy(l => l.Amount).First();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _billing.CreateCreditNoteAsync(T, w.Owner, inv2, line.Amount + 0.01m, line.LineNumber, "too much on a line", null));
        var (cn1, cn1No) = await _billing.CreateCreditNoteAsync(T, w.Owner, inv2, line.Amount, line.LineNumber, "line refund", null);
        Assert.StartsWith("CN-", cn1No);
        var note1 = (await repo.GetCreditNoteAsync(w.Owner, cn1))!;
        Assert.Equal((line.Amount, Math.Round(line.Amount * 0.07m, 2, MidpointRounding.AwayFromZero), "Issued"),
            (note1.Amount, note1.VatAmount, note1.Status));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 0.01m, line.LineNumber, "line already fully credited", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 200m - line.Amount + 0.01m, null, "over the invoice", null));
        var (cn2, cn2No) = await _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 200m - line.Amount, null, "rest of the bill", null);
        Assert.NotEqual(cn1No, cn2No);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 1, null, "nothing left", null));
        Assert.Null(await repo.GetCreditNoteAsync(Guid.NewGuid(), cn2));
        await _billing.VoidCreditNoteAsync(T, w.Owner, cn2, "typed wrong", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.VoidCreditNoteAsync(T, w.Owner, cn2, "again", null));
        await _billing.CreateCreditNoteAsync(T, w.Owner, inv2, 1, null, "room again after void", null);
        Assert.Equal(3, (await repo.GetCreditNotesAsync(w.Owner, inv2)).Count);
    }

    [SqlFact]
    public async Task VoidRun_ReleasesActivities_OtherOwnerSeesNothing()
    {
        var w = await NewWorldAsync();
        var other = await NewWorldAsync();
        var repo = _db.BillingRepos.Billing(T);
        Receipt(w, 4, "GR-" + w.Tag);
        await CardAsync(w);
        var today = BillingService.TodayBangkok(TimeProvider.System);
        var (runId, outcome) = await _billing.CalculateMonthAsync(T, w.Owner, today.Year, today.Month, null);
        Assert.Equal(5m + 2m, outcome.Total);   // receiving 5 pieces + storage 1 location

        Assert.Null(await repo.GetRunAsync(other.Owner, runId, 10));
        Assert.Null(await repo.CalculateAsync(other.Owner, runId, null, BillingCalculator.Price));
        Assert.False(await repo.ConfirmRunAsync(other.Owner, runId, null));
        var (otherRun, otherOutcome) = await _billing.CalculateMonthAsync(T, other.Owner, today.Year, today.Month, null);
        Assert.Equal(0m, otherOutcome.Total);   // no card, and none of w's activities
        Assert.Equal(1, (await repo.GetRunAsync(other.Owner, otherRun, 10))!.Run.ActivityCount);   // its own storage count

        Assert.True(await repo.VoidRunAsync(w.Owner, runId, null));
        Assert.Equal(0, _db.Open().ExecuteScalar<int>(
            "SELECT COUNT(*) FROM billing.BillableActivities WHERE OwnerId = @owner AND BillingRunId IS NOT NULL", new { owner = w.Owner }));
        var (again, _) = await _billing.CalculateMonthAsync(T, w.Owner, today.Year, today.Month, null);
        Assert.NotEqual(runId, again);    // a new run for the same month after a void
        Assert.Equal(7m, (await repo.GetRunAsync(w.Owner, again, 10))!.Run.Total);

        // Rate card guards.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.SaveRateLineAsync(T, w.Owner, Guid.NewGuid(), "Pack", "PerParcel", 5,
            null, null, null, null, null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.SaveRateLineAsync(T, w.Owner, Guid.NewGuid(), "Pack", "PerDay", 5,
            null, null, null, null, null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _billing.SaveRateCardAsync(T, w.Owner,
            new RateCardHeaderInput(null, "STD", "dup", today, null, null, 0), null));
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
        public Task<int> ReleaseAllForSalesOrderAsync(Guid tenantId, Guid salesOrderId, string reason, Guid currentUserId, CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
