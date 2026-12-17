using System.Text;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.Stock;
using WMS.DAL.Repositories.Oms;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Marketplace connector flow against a real database, with a fake Shopee
// adapter in place of the platform: keys saved encrypted, shop connect,
// webhook inbox + dedup, polling, ingest (auto-map / unmapped hold), auto
// release to WMS, label job → parcel + label file, platform cancel, disconnect.
[Collection("oms-db")]
public sealed class PlatformSyncTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly FakeAdapter _fake = new();
    private readonly FakeLabels _labels;
    private readonly PlatformConnectService _connect;
    private readonly PlatformSyncService _sync;
    private readonly StockSyncService _stock;
    private DateTime _now = DateTime.UtcNow;

    public PlatformSyncTests(OmsDbFixture db)
    {
        _db = db;
        _labels = new FakeLabels(db);
        var orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var salesOrders = new SalesOrderService(new SalesOrderRepositoryFactory(db.TenantConnections), new NoAllocation(),
            new PickTaskRepositoryFactory(db.TenantConnections), NullLogger<SalesOrderService>.Instance);
        var release = new OrderReleaseService(db.Repos, salesOrders, orders, NullLogger<OrderReleaseService>.Instance);
        var contexts = new PlatformContextFactory(db.Repos, new FakeProtector(), new FakeHttp(), new PlatformAdapterRegistry(new IPlatformAdapter[] { _fake }));
        var ingestor = new PlatformOrderIngestor(db.Repos, orders, release, NullLogger<PlatformOrderIngestor>.Instance);
        _connect = new PlatformConnectService(db.Repos, contexts);
        _sync = new PlatformSyncService(db.Repos, contexts, ingestor, _labels, NullLogger<PlatformSyncService>.Instance, () => _now);
        _stock = new StockSyncService(db.Repos, contexts, ingestor, NullLogger<StockSyncService>.Instance, () => _now);
    }

    private sealed record World(Guid Owner, string Tag, string P1Code, Guid Shop, string ExternalShop);

    // Owner with one product + stock in one warehouse, and a connected Shopee shop.
    private async Task<World> NewWorldAsync()
    {
        await _connect.SaveAppAsync(T, new PlatformAppInput("SHOPEE", "Sandbox", "2001", "partner-secret", null, false, null, 6000, null), null);
        using var c = _db.Open();
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        c.Execute(@"DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
                    DECLARE @cat UNIQUEIDENTIFIER = (SELECT TOP 1 Id FROM master.ProductCategories WHERE Code = 'TEST');
                    DECLARE @p UNIQUEIDENTIFIER = NEWID(), @wh UNIQUEIDENTIFIER = NEWID(), @zone UNIQUEIDENTIFIER = NEWID(), @loc UNIQUEIDENTIFIER = NEWID();
                    INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'P-' + @tag, N'Owner ' + @tag, 'Customer3PL');
                    INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId) VALUES (@p, 'MUG-' + @tag, N'แก้ว', @cat, @ea, 'Active', @owner, (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA'));
                    INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, 'PW-' + @tag, N'คลัง', 1, SYSUTCDATETIME());
                    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedAt) VALUES (@zone, @wh, 'STO', N'Storage', 'Storage', SYSUTCDATETIME());
                    INSERT master.Locations (Id, WarehouseId, ZoneId, Code, CreatedAt) VALUES (@loc, @wh, @zone, 'A-01', SYSUTCDATETIME());
                    INSERT inventory.Stock (Id, LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, CreatedAt)
                        VALUES (NEWID(), @loc, @p, @owner, @ea, 100, 0, SYSUTCDATETIME());
                    INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
            new { owner, tag });

        var external = "S" + tag;
        _fake.Grant = new PlatformTokenGrant(external, "ร้าน " + tag, "access-" + tag, "refresh-" + tag, _now.AddHours(4), _now.AddDays(30), null);
        var shop = await _connect.CompleteConnectAsync(T, owner, "SHOPEE", new Dictionary<string, string> { ["code"] = "x", ["shop_id"] = external }, null);
        return new World(owner, tag, "MUG-" + tag, shop, external);
    }

    private PlatformOrder Order(World w, string id, PlatformOrderState state, params (string Sku, decimal Qty)[] lines)
    {
        var o = new PlatformOrder
        {
            OrderId = id, OrderNumber = id, RawStatus = state.ToString(), State = state,
            CreatedAt = _now.AddMinutes(-30), UpdatedAt = _now.AddMinutes(-1), PaidAt = _now.AddMinutes(-29),
            TotalAmount = 100, RecipientName = "ผู้รับ", RecipientPhone = "0812345678", AddressLine = "1 ถ.ทดสอบ",
            SubDistrict = "สุเทพ", District = "เมืองเชียงใหม่", Province = "เชียงใหม่", PostalCode = "50200",
            PackageIds = { "PKG-" + id },
        };
        var n = 0;
        foreach (var (sku, qty) in lines)
            o.Lines.Add(new PlatformOrderLine
            {
                ExternalLineId = $"{id}-{++n}", ItemId = "I-" + sku, VariationId = "V-" + sku, SellerSku = sku,
                ItemName = "สินค้า " + sku, Quantity = qty, UnitPrice = 50, PackageId = "PKG-" + id,
            });
        _fake.Orders[id] = o;
        return o;
    }

    private string Webhook(World w, string orderId, long ts) =>
        $"{{\"shop_id\":\"{w.ExternalShop}\",\"order\":\"{orderId}\",\"ts\":{ts}}}";

    [SqlFact]
    public async Task KeysAndTokens_AreStoredEncrypted()
    {
        var w = await NewWorldAsync();
        using var c = _db.Open();
        var secret = c.ExecuteScalar<byte[]>(
            "SELECT TOP 1 a.AppSecretEncrypted FROM integration.PlatformApps a JOIN master.Channels ch ON ch.Id = a.ChannelId WHERE ch.Code = 'SHOPEE' AND a.IsActive = 1");
        Assert.DoesNotContain("partner-secret", Encoding.UTF8.GetString(secret));
        var token = c.ExecuteScalar<byte[]>("SELECT AccessTokenEncrypted FROM integration.ShopCredentials WHERE ShopId = @s", new { s = w.Shop });
        Assert.DoesNotContain("access-" + w.Tag, Encoding.UTF8.GetString(token));
        var shops = await _connect.GetShopsAsync(T, w.Owner);
        Assert.Equal("Active", Assert.Single(shops).Status);
        // Another Owner can't see or take the shop.
        Assert.Empty(await _connect.GetShopsAsync(T, _db.OwnerB));
    }

    [SqlFact]
    public async Task Webhook_StoresOnce_ThenWorkerIngests_AutoMapsAndReleasesToWms()
    {
        var w = await NewWorldAsync();
        Order(w, "O1-" + w.Tag, PlatformOrderState.ToShip, (w.P1Code, 2));
        _fake.Events = new[] { new PlatformWebhookEvent(w.ExternalShop, "OrderUpdated", "O1-" + w.Tag, _now) };

        var body = Webhook(w, "O1-" + w.Tag, 1);
        var first = await _sync.ReceiveWebhookAsync(T, "SHOPEE", "https://x/hooks", new Dictionary<string, string>(), body);
        var again = await _sync.ReceiveWebhookAsync(T, "SHOPEE", "https://x/hooks", new Dictionary<string, string>(), body);
        Assert.Equal((WebhookOutcome.Accepted, 1), (first.Outcome, first.Stored));
        Assert.Equal(0, again.Stored);

        _fake.Verify = false;
        Assert.Equal(WebhookOutcome.BadSignature, (await _sync.ReceiveWebhookAsync(T, "SHOPEE", "https://x/hooks", new Dictionary<string, string>(), body)).Outcome);
        _fake.Verify = true;

        await _sync.RunAsync(T);
        using var c = _db.Open();
        var o = c.QuerySingle<(Guid Id, string Status)>(
            "SELECT Id, Status FROM oms.ChannelOrders WHERE ShopId = @s AND ExternalOrderId = @e", new { s = w.Shop, e = "O1-" + w.Tag });
        Assert.Equal("InFulfillment", o.Status);
        var soQty = c.ExecuteScalar<decimal>(
            @"SELECT SUM(sol.OrderedQuantity) FROM oms.FulfillmentOrders fo
              JOIN outbound.SalesOrderLines sol ON sol.SalesOrderId = fo.SalesOrderId WHERE fo.ChannelOrderId = @id", new { id = o.Id });
        Assert.Equal(2m, soQty);
        Assert.Equal("Mapped", c.ExecuteScalar<string>(
            "SELECT MappingStatus FROM oms.ChannelItems WHERE ShopId = @s AND SellerSku = @k", new { s = w.Shop, k = w.P1Code }));
    }

    [SqlFact]
    public async Task UnknownSku_HoldsOrderOnUnmappedSku()
    {
        var w = await NewWorldAsync();
        Order(w, "O2-" + w.Tag, PlatformOrderState.ToShip, (w.P1Code, 1), ("NOPE-" + w.Tag, 1));
        _fake.ListRefs = new[] { "O2-" + w.Tag };

        await _sync.RunAsync(T);   // first poll of the shop picks it up (3-day lookback)

        using var c = _db.Open();
        var o = c.QuerySingle<(Guid Id, string Status)>(
            "SELECT Id, Status FROM oms.ChannelOrders WHERE ShopId = @s AND ExternalOrderId = @e", new { s = w.Shop, e = "O2-" + w.Tag });
        Assert.Equal("OnHold", o.Status);
        Assert.Equal("UnmappedSku", c.ExecuteScalar<string>(
            "SELECT TOP 1 ReasonCode FROM oms.ChannelOrderHolds WHERE ChannelOrderId = @id AND Status = 'Open'", new { id = o.Id }));
    }

    [SqlFact]
    public async Task UnpaidOrder_IsSkipped_ThenCreatedOnceToShip()
    {
        var w = await NewWorldAsync();
        var id = "O3-" + w.Tag;
        Order(w, id, PlatformOrderState.Unpaid, (w.P1Code, 1));
        _fake.ListRefs = new[] { id };
        await _sync.RunAsync(T);
        using (var c = _db.Open())
            Assert.Equal(0, c.ExecuteScalar<int>("SELECT COUNT(*) FROM oms.ChannelOrders WHERE ExternalOrderId = @id", new { id }));

        var o = Order(w, id, PlatformOrderState.ToShip, (w.P1Code, 1));
        o.UpdatedAt = _now;
        await _sync.PollShopNowAsync(T, w.Owner, w.Shop);
        await _sync.RunAsync(T);
        using (var c = _db.Open())
            Assert.Equal(1, c.ExecuteScalar<int>("SELECT COUNT(*) FROM oms.ChannelOrders WHERE ExternalOrderId = @id", new { id }));
    }

    [SqlFact]
    public async Task ReleasedOrder_GetsPlatformLabel_AndParcel()
    {
        var w = await NewWorldAsync();
        var id = "O4-" + w.Tag;
        Order(w, id, PlatformOrderState.ToShip, (w.P1Code, 1));
        _fake.ListRefs = new[] { id };
        await _sync.RunAsync(T);   // ingest + release
        await _sync.RunAsync(T);   // label job enqueued + run

        var orderId = _db.Open().ExecuteScalar<Guid>("SELECT Id FROM oms.ChannelOrders WHERE ExternalOrderId = @id", new { id });
        var parcel = Assert.Single(await _db.Repos.Integration(T).GetParcelsForOrderAsync(w.Owner, orderId));
        Assert.Equal("TRK-" + id, parcel.TrackingNumber);
        Assert.Equal("Ready", parcel.LabelStatus);
        Assert.Equal("LabelReady", parcel.Status);
        Assert.NotNull(parcel.LabelFileId);
        Assert.Contains(parcel.Id, _labels.Saved);
        Assert.Equal(1, _fake.ArrangeCalls);

        // Running again doesn't book the courier twice.
        await _sync.RunAsync(T);
        Assert.Equal(1, _fake.ArrangeCalls);
    }

    [SqlFact]
    public async Task PlatformCancel_BeforeWms_CancelsOrder_StaleUpdateIgnored()
    {
        var w = await NewWorldAsync();
        var id = "O5-" + w.Tag;
        Order(w, id, PlatformOrderState.ToShip, (w.P1Code, 1), ("NOPE-" + w.Tag, 1));   // held, so not in WMS yet
        _fake.ListRefs = new[] { id };
        await _sync.RunAsync(T);

        var cancelled = Order(w, id, PlatformOrderState.Cancelled, (w.P1Code, 1), ("NOPE-" + w.Tag, 1));
        cancelled.UpdatedAt = _now.AddMinutes(1);
        await _sync.PollShopNowAsync(T, w.Owner, w.Shop);
        await _sync.RunAsync(T);
        using (var c = _db.Open())
            Assert.Equal("Cancelled", c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE ExternalOrderId = @id", new { id }));

        // An older ToShip snapshot arriving late doesn't bring it back.
        var stale = Order(w, id, PlatformOrderState.ToShip, (w.P1Code, 1), ("NOPE-" + w.Tag, 1));
        stale.UpdatedAt = _now.AddMinutes(-10);
        await _sync.PollShopNowAsync(T, w.Owner, w.Shop);
        await _sync.RunAsync(T);
        using (var c = _db.Open())
            Assert.Equal("Cancelled", c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE ExternalOrderId = @id", new { id }));
    }

    [SqlFact]
    public async Task Disconnect_WipesTokens_AndStopsPolling()
    {
        var w = await NewWorldAsync();
        await _connect.DisconnectAsync(T, w.Owner, w.Shop, null);
        using var c = _db.Open();
        Assert.Equal("Disconnected", c.ExecuteScalar<string>("SELECT Status FROM oms.Shops WHERE Id = @s", new { s = w.Shop }));
        Assert.Null(c.ExecuteScalar<byte[]?>("SELECT AccessTokenEncrypted FROM integration.ShopCredentials WHERE ShopId = @s", new { s = w.Shop }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _connect.SetPausedAsync(T, w.Owner, w.Shop, false, null));
    }

    // ---------------- stock push ----------------

    // New shops start with stock push off: the Owner turns it on once mappings are checked.
    private Task EnableStockAsync(World w) =>
        _db.Repos.StockSync(T).SaveShopSettingsAsync(w.Owner, new StockShopSettingsSave(w.Shop, true, "Shared", null), null);

    private PlatformStockUpdate? LastSent(World w) =>
        _fake.StockSent.LastOrDefault(u => u.ItemId == "I-" + w.P1Code);

    [SqlFact]
    public async Task Stock_ImportAutoMaps_PushesFreeMinusBufferAndOpenOrders_OnlyWhenChanged()
    {
        var w = await NewWorldAsync();
        _fake.Listed.Clear();
        _fake.Listed.Add(new PlatformListedItem("I-" + w.P1Code, "V-" + w.P1Code, w.P1Code, "แก้ว", null, 50, 7, "LOC-1"));
        Assert.Equal(1, await _stock.ImportItemsAsync(T, w.Owner, w.Shop));
        await _db.Repos.StockSync(T).SaveOwnerBufferAsync(w.Owner, new OwnerBufferSave(10, 0, 0, null), null);
        await EnableStockAsync(w);

        await _stock.RunAsync(T);
        var sent = LastSent(w);
        Assert.NotNull(sent);
        Assert.Equal(90, sent!.Quantity);              // 100 on hand - 10 buffer
        Assert.Equal("LOC-1", sent.LocationId);

        // Nothing changed: nothing is sent again.
        var before = _fake.StockSent.Count(u => u.ItemId == "I-" + w.P1Code);
        await _stock.RunAsync(T);
        Assert.Equal(before, _fake.StockSent.Count(u => u.ItemId == "I-" + w.P1Code));

        // An order for 2 arrives and goes to WMS (not allocated yet): 88 goes out.
        Order(w, "SO1-" + w.Tag, PlatformOrderState.ToShip, (w.P1Code, 2));
        _fake.ListRefs = new[] { "SO1-" + w.Tag };
        await _sync.RunAsync(T);
        await _stock.RunAsync(T);
        Assert.Equal(88, LastSent(w)!.Quantity);

        using var c = _db.Open();
        var log = c.Query<(decimal QtySent, string TriggerType, string Result)>(
            @"SELECT g.QtySent, g.TriggerType, g.Result FROM oms.StockSyncLog g
              JOIN oms.ChannelItems ci ON ci.Id = g.ChannelItemId WHERE ci.ShopId = @s ORDER BY g.Id", new { s = w.Shop }).ToList();
        Assert.Equal(new[] { 90m, 88m }, log.Select(l => l.QtySent));
        Assert.All(log, l => Assert.Equal("Ok", l.Result));
        Assert.Equal(7m, c.ExecuteScalar<decimal>(
            "SELECT l.PlatformReportedQty FROM oms.ChannelStockLevels l JOIN oms.ChannelItems ci ON ci.Id = l.ChannelItemId WHERE ci.ShopId = @s", new { s = w.Shop }));
    }

    [SqlFact]
    public async Task Stock_FailedPush_WaitsBeforeRetry_AndBlackoutHoldsThenPushesAfter()
    {
        var w = await NewWorldAsync();
        _fake.Listed.Clear();
        _fake.Listed.Add(new PlatformListedItem("I-" + w.P1Code, "V-" + w.P1Code, w.P1Code, "แก้ว", null, 50, null, null));
        await _stock.ImportItemsAsync(T, w.Owner, w.Shop);
        await EnableStockAsync(w);
        var item = "I-" + w.P1Code;
        int Sent() => _fake.StockSent.Count(u => u.ItemId == item);
        using var c = _db.Open();
        string Status() => c.ExecuteScalar<string>(
            "SELECT l.LastPushStatus FROM oms.ChannelStockLevels l JOIN oms.ChannelItems ci ON ci.Id = l.ChannelItemId WHERE ci.ShopId = @s", new { s = w.Shop });

        _fake.StockAnswer = u => u.ItemId == item ? new PlatformStockResult(u.ItemId, u.VariationId, false, "item_locked", "x") : null!;
        try
        {
            await _stock.RunAsync(T);
            Assert.Equal(1, Sent());
            Assert.Equal("BlockedByPlatform", Status());
            await _stock.RunAsync(T);
            Assert.Equal(1, Sent());                // refused items wait for the back-off, no retry every minute
        }
        finally { _fake.StockAnswer = null; }

        var channel = c.ExecuteScalar<Guid>("SELECT Id FROM master.Channels WHERE Code = 'SHOPEE'");
        var blackout = Guid.NewGuid();
        c.Execute(@"INSERT integration.PlatformBlackouts (Id, ChannelId, Region, ApiGroup, StartsAt, EndsAt, Title)
                    VALUES (@blackout, @channel, 'TH', 'Stock', @from, @to, N'11.11')",
            new { blackout, channel, from = _now.AddMinutes(-1), to = _now.AddMinutes(30) });
        try
        {
            _now = _now.AddMinutes(6);
            var during = await _stock.PushShopNowAsync(T, w.Owner, w.Shop);
            Assert.Equal("11.11", during.Blackout);
            Assert.Equal("Blackout", Status());

            _now = _now.AddMinutes(40);
            await _stock.RunAsync(T);
            Assert.Equal(2, Sent());
            Assert.Equal("Ok", Status());
            Assert.Equal("PostBlackout", c.ExecuteScalar<string>(
                @"SELECT TOP 1 g.TriggerType FROM oms.StockSyncLog g JOIN oms.ChannelItems ci ON ci.Id = g.ChannelItemId
                  WHERE ci.ShopId = @s ORDER BY g.Id DESC", new { s = w.Shop }));
        }
        finally
        {
            c.Execute("DELETE FROM integration.PlatformBlackouts WHERE Id = @blackout", new { blackout });
        }
    }

    // ---------------- fakes ----------------

    private sealed class FakeAdapter : IPlatformAdapter
    {
        public PlatformTokenGrant? Grant;
        public bool Verify = true;
        public IReadOnlyList<PlatformWebhookEvent> Events = Array.Empty<PlatformWebhookEvent>();
        public IReadOnlyList<string> ListRefs = Array.Empty<string>();
        public readonly Dictionary<string, PlatformOrder> Orders = new();
        public int ArrangeCalls;

        public string ChannelCode => "SHOPEE";
        public string DefaultApiBaseUrl(string environment) => "https://fake.test";
        public string BuildAuthorizeUrl(PlatformAppConfig app, string redirectUrl, string state) => "https://fake.test/auth?state=" + state;
        public Task<PlatformTokenGrant> ExchangeCodeAsync(PlatformCallContext ctx, IReadOnlyDictionary<string, string> query, CancellationToken ct) => Task.FromResult(Grant!);
        public Task<PlatformTokenGrant> RefreshAsync(PlatformCallContext ctx, string externalShopId, string refreshToken, string? shopCipher, CancellationToken ct) => Task.FromResult(Grant!);
        public Task<PlatformOrderRefPage> ListOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, DateTime fromUtc, DateTime toUtc, string? cursor, CancellationToken ct) =>
            Task.FromResult(new PlatformOrderRefPage(
                ListRefs.Where(id => Orders.TryGetValue(id, out var o) && Shop(o) == shop.ExternalShopId)
                    .Select(id => new PlatformOrderRef(id, Orders[id].UpdatedAt)).ToList(), null, false));
        public Task<IReadOnlyList<PlatformOrder>> GetOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<string> orderIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PlatformOrder>>(orderIds.Where(Orders.ContainsKey).Select(id => Orders[id]).ToList());
        public bool VerifyWebhook(PlatformAppConfig app, string requestUrl, IReadOnlyDictionary<string, string> headers, string body) => Verify;
        public IReadOnlyList<PlatformWebhookEvent> ParseWebhook(string body) => Events;
        public Task<PlatformShipment> ArrangeShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId, IReadOnlyList<string> orderLineIds, CancellationToken ct)
        {
            ArrangeCalls++;
            return Task.FromResult(new PlatformShipment(packageId ?? "PKG-" + orderId, "TRK-" + orderId, "Flash Express"));
        }
        public Task<PlatformLabel?> GetLabelAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, string? trackingNumber, CancellationToken ct) =>
            Task.FromResult<PlatformLabel?>(new PlatformLabel(Encoding.ASCII.GetBytes("%PDF-1.4 fake"), "application/pdf", $"label-{orderId}.pdf"));
        public Task ConfirmShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct) => Task.CompletedTask;
        public Task<PlatformTracking> GetTrackingAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct) =>
            Task.FromResult(new PlatformTracking(null, null, Array.Empty<PlatformTrackingEvent>()));

        public readonly List<PlatformListedItem> Listed = new();
        public readonly List<PlatformStockUpdate> StockSent = new();
        public Func<PlatformStockUpdate, PlatformStockResult>? StockAnswer;
        public Task<PlatformItemPage> ListItemsAsync(PlatformCallContext ctx, PlatformShopAuth shop, string? cursor, CancellationToken ct) =>
            Task.FromResult(new PlatformItemPage(Listed.ToList(), null));
        public Task<IReadOnlyList<PlatformStockResult>> UpdateStockAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<PlatformStockUpdate> updates, CancellationToken ct)
        {
            lock (StockSent) StockSent.AddRange(updates);
            return Task.FromResult<IReadOnlyList<PlatformStockResult>>(updates.Select(u => StockAnswer?.Invoke(u)
                ?? new PlatformStockResult(u.ItemId, u.VariationId, true, null, null)).ToList());
        }

        // Test orders carry their shop in the id suffix (tag == shop external id minus the S prefix).
        private static string Shop(PlatformOrder o) => "S" + o.OrderId[(o.OrderId.IndexOf('-') + 1)..];
    }

    // Metadata row only (documents.Files is FK'd from the parcel); no bytes on disk.
    private sealed class FakeLabels : ILabelFileStore
    {
        private readonly OmsDbFixture _db;
        public readonly List<Guid> Saved = new();
        public FakeLabels(OmsDbFixture db) => _db = db;
        public async Task<Guid> SaveAsync(Guid tenantId, Guid parcelId, PlatformLabel label, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            using var c = _db.Open();
            await c.ExecuteAsync(@"INSERT documents.Files (Id, EntityType, EntityId, FileName, ContentType, FileSize, Extension, Category, StorageProvider, StorageKey, CreatedAt)
                                   VALUES (@id, 'Parcel', @e, @n, @t, @size, '.pdf', 'Label', 'Local', @k, SYSUTCDATETIME())",
                new { id, e = parcelId.ToString(), n = label.FileName, t = label.ContentType, size = label.Content.Length, k = "test/" + id });
            lock (Saved) Saved.Add(parcelId);
            return id;
        }
    }

    private sealed class FakeProtector : ISecretProtector
    {
        public byte[] Protect(string plaintext) => Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes("v1:" + plaintext)));
        public string Unprotect(byte[] ciphertext) => Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.UTF8.GetString(ciphertext)))[3..];
    }

    private sealed class FakeHttp : IPlatformHttpClientProvider
    {
        public HttpClient Get() => new();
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
