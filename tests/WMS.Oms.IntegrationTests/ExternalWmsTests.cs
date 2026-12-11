using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.External;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Outbound;
using WMS.BLL.Strategies.Allocation;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Outbound;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Hand-off to a customer's own warehouse system (OMS-only plan) against a real
// database: release without WMS sales orders, the pull API (take, progress,
// tracking), routing on reported stock, cancel answered by the external
// system, and the signed webhook push with retries.
[Collection("oms-db")]
public sealed class ExternalWmsTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly OrderReleaseService _omsOnly;
    private readonly OrderReleaseService _both;
    private readonly OrderCancelService _cancel;
    private readonly ExternalWmsApiService _api;
    private readonly ExternalWmsSettingsService _settings;
    private readonly FakeSender _sender = new();
    private readonly ExternalWmsPushService _push;

    public ExternalWmsTests(OmsDbFixture db)
    {
        _db = db;
        var tc = db.TenantConnections;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        var soRepos = new SalesOrderRepositoryFactory(tc);
        var stockRepos = new StockRepositoryFactory(tc);
        var pickRepos = new PickTaskRepositoryFactory(tc);
        var allocation = new AllocationService(soRepos, new OrderAllocationRepositoryFactory(tc), stockRepos,
            new AllocationStrategyResolver(new IAllocationStrategy[] { new FifoAllocationStrategy() }),
            NullLogger<AllocationService>.Instance);
        var salesOrders = new SalesOrderService(soRepos, allocation, pickRepos, NullLogger<SalesOrderService>.Instance);
        _omsOnly = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance,
            allocation: allocation, modules: new FixedModules(new TenantModules(Wms: false, Oms: true, Billing: false)));
        _both = new OrderReleaseService(db.Repos, salesOrders, _orders, NullLogger<OrderReleaseService>.Instance,
            allocation: allocation, modules: new FixedModules(TenantModules.All));
        var returnToStock = new SalesOrderReturnToStockService(soRepos, pickRepos, new PackTaskRepositoryFactory(tc),
            new ShipmentRepositoryFactory(tc), stockRepos, salesOrders, allocation, NullLogger<SalesOrderReturnToStockService>.Instance);
        _cancel = new OrderCancelService(db.Repos, salesOrders, returnToStock, _orders, NullLogger<OrderCancelService>.Instance);
        _api = new ExternalWmsApiService(db.Repos, _cancel, _orders, NullLogger<ExternalWmsApiService>.Instance);
        _settings = new ExternalWmsSettingsService(db.Repos, new FakeProtector(), Options.Create(new ExternalWmsOptions()));
        _push = new ExternalWmsPushService(db.Repos, _sender, new FakeProtector(), NullLogger<ExternalWmsPushService>.Instance);
    }

    private sealed record Setup(Guid Owner, string OwnerCode, Guid Warehouse, Guid Connection, string ApiKey, string? Secret);

    // Owner with one warehouse run by an external system (code EXT-xxxx) that reported `stock` free.
    private async Task<Setup> NewSetupAsync(decimal stock, string? webhookUrl = null)
    {
        var owner = Guid.NewGuid();
        var wh = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        using (var c = _db.Open())
        {
            c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, @code, N'Owner ' + @tag, 'Customer3PL');
                        INSERT master.ProductOwners (Id, ProductId, OwnerId, OwnerSku, IsPreferred, IsActive, EffectiveFrom, CreatedAt)
                        VALUES (NEWID(), @product, @owner, @code, 0, 1, '2026-01-01', SYSUTCDATETIME());
                        INSERT master.Warehouses (Id, Code, Name, IsActive, CreatedAt) VALUES (@wh, @whCode, N'คลังลูกค้า', 1, SYSUTCDATETIME());
                        INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority) VALUES (@owner, @wh, 1);",
                new { owner, code = "X-" + tag, tag, product = _db.ProductId, wh, whCode = "XW-" + tag });
        }
        var s = await _settings.CreateAsync(T, new ExternalWmsInput("ระบบคลัง " + tag, webhookUrl,
            new[] { new ExternalWarehouseInput(wh, "EXT-" + tag) }), null);
        var setup = new Setup(owner, "X-" + tag, wh, s.Id, s.ApiKey!, s.WebhookSecret);
        if (stock > 0) await ReportStockAsync(setup, stock);
        return setup;
    }

    private async Task<ExternalApiResult> ReportStockAsync(Setup s, decimal qty, string sku = "TEST-001", bool full = false) =>
        await _api.SaveStockAsync(T, s.Connection, new ExternalStockRequest("EXT-" + s.OwnerCode[2..], full,
            new[] { new ExternalStockItemDto(s.OwnerCode, sku, "EA", qty) }));

    private async Task<Guid> NewOrderAsync(Guid owner, decimal qty)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = owner, OrderedAt = DateTime.UtcNow.AddMinutes(-5), ShipByDeadline = DateTime.UtcNow.AddDays(1),
            RecipientName = "ผู้รับ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ",
            PaymentMethod = "COD",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductId, ProductCode = "TEST-001", Quantity = qty, UnitPrice = 100 } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Field + ": " + p.Message)));
        return r.OrderId!.Value;
    }

    private string Status(Guid orderId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<string>("SELECT Status FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId })!;
    }

    private int Version(Guid orderId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>("SELECT Version FROM oms.ChannelOrders WHERE Id = @orderId", new { orderId });
    }

    private static T Body<T>(ExternalApiResult r) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(r.Body, ExternalWmsContract.Json), ExternalWmsContract.Json)!;

    private sealed record OrderList(List<ExternalOrderDto> Orders);

    [SqlFact]
    public async Task OmsOnly_Release_HandsPartToExternalSystem_WithoutSalesOrder()
    {
        var s = await NewSetupAsync(5);
        var orderId = await NewOrderAsync(s.Owner, 2);

        var r = await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null);

        Assert.True(r.Released, r.Message ?? r.HoldReason);
        var fo = Assert.Single(await _omsOnly.GetFulfillmentAsync(T, s.Owner, orderId));
        Assert.Null(fo.SalesOrderId);
        Assert.Equal(s.Connection, fo.ExternalConnectionId);
        Assert.Equal("Pending", fo.Status);
        Assert.Equal("InFulfillment", Status(orderId));
        Assert.Contains(fo.FulfillmentNumber, r.SalesOrderNumbers);

        var list = Body<OrderList>(await _api.GetNewOrdersAsync(T, s.Connection, 100));
        var dto = Assert.Single(list.Orders, o => o.FulfillmentNumber == fo.FulfillmentNumber);
        Assert.Equal("EXT-" + s.OwnerCode[2..], dto.Warehouse.Code);
        Assert.Equal(s.OwnerCode, dto.Owner);
        Assert.Equal("TEST-001", Assert.Single(dto.Lines).Sku);
        Assert.Equal(2m, dto.Lines[0].Quantity);
        Assert.Equal("ผู้รับ", dto.Recipient.Name);
        Assert.Equal(200m, dto.Cod.Amount);
    }

    [SqlFact]
    public async Task Api_Take_Progress_Ship_MovesOrderToShipped_WithTracking()
    {
        var s = await NewSetupAsync(5);
        var orderId = await NewOrderAsync(s.Owner, 1);
        var number = (await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null)).SalesOrderNumbers.Single();

        Assert.Equal(200, (await _api.AckAsync(T, s.Connection, number, new ExternalAckRequest("WH-778"))).StatusCode);
        Assert.Equal(200, (await _api.AckAsync(T, s.Connection, number, null)).StatusCode);   // again: no change
        Assert.DoesNotContain(Body<OrderList>(await _api.GetNewOrdersAsync(T, s.Connection, 100)).Orders, o => o.FulfillmentNumber == number);

        Assert.Equal(200, (await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("picking", null, null, null))).StatusCode);
        var ship = await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("Shipped", "Flash", "TH123", null));
        Assert.Equal(200, ship.StatusCode);
        var back = await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("Packed", null, null, null));
        Assert.Equal(200, back.StatusCode);   // a step back is ignored

        var fo = Assert.Single(await _omsOnly.GetFulfillmentAsync(T, s.Owner, orderId));
        Assert.Equal("Shipped", fo.Status);
        Assert.Equal("TH123", fo.TrackingNumber);
        Assert.Equal("Flash", fo.CarrierName);
        Assert.Equal("WH-778", fo.ExternalReference);
        Assert.Equal("Shipped", Status(orderId));

        Assert.Equal(400, (await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("Lost", null, null, null))).StatusCode);
        var other = await NewSetupAsync(0);
        Assert.Equal(404, (await _api.AckAsync(T, other.Connection, number, null)).StatusCode);   // another connection cannot see it
    }

    [SqlFact]
    public async Task Routing_UsesReportedStock_MinusPartsNotTakenYet()
    {
        var s = await NewSetupAsync(5);
        var first = await NewOrderAsync(s.Owner, 3);
        var second = await NewOrderAsync(s.Owner, 3);

        Assert.True((await _omsOnly.ReleaseAsync(T, s.Owner, first, null, null)).Released);
        var held = await _omsOnly.ReleaseAsync(T, s.Owner, second, null, null);
        Assert.False(held.Released);
        Assert.Equal("InsufficientStock", held.HoldReason);

        // The external system takes the first order, then reports what is left (2), then receives more (8).
        var number = (await _omsOnly.GetFulfillmentAsync(T, s.Owner, first)).Single().FulfillmentNumber;
        await _api.AckAsync(T, s.Connection, number, null);
        await Task.Delay(20);
        await ReportStockAsync(s, 2);
        Assert.True((await _omsOnly.PreviewAsync(T, s.Owner, second)).CurrentPlan.IsHold);
        await ReportStockAsync(s, 8);
        var p = await _omsOnly.PreviewAsync(T, s.Owner, second);
        Assert.False(p.CurrentPlan.IsHold);

        var r = await _omsOnly.ResolveStockHoldAsync(T, s.Owner, second, p.Version, false, null);
        Assert.True(r.Released, r.Message);
    }

    [SqlFact]
    public async Task OmsOnly_WithoutConnectedWarehouse_CannotSend()
    {
        var s = await NewSetupAsync(5);
        await _settings.UpdateAsync(T, s.Connection, 0, new ExternalWmsInput("off", null,
            new[] { new ExternalWarehouseInput(s.Warehouse, "EXT-" + s.OwnerCode[2..]) }), isActive: false, false, null);
        var orderId = await NewOrderAsync(s.Owner, 1);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null));
        Assert.Equal(OrderReleaseService.NoWmsMessage, ex.Message);
        Assert.Null(await _api.AuthenticateAsync(T, s.ApiKey));   // switched off: the key stops working
    }

    [SqlFact]
    public async Task Cancel_PartNotTaken_StopsAtOnce_LateAckIsRefused()
    {
        var s = await NewSetupAsync(5);
        var orderId = await NewOrderAsync(s.Owner, 1);
        var number = (await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null)).SalesOrderNumbers.Single();

        await _orders.CancelAsync(T, s.Owner, orderId, Version(orderId), "ลูกค้าขอยกเลิก", null);
        var progress = await _cancel.ProcessAsync(T, s.Owner, orderId, null);

        Assert.Equal("Cancelled", progress.OrderStatus);
        var ack = await _api.AckAsync(T, s.Connection, number, null);
        Assert.Equal(409, ack.StatusCode);
    }

    [SqlFact]
    public async Task Cancel_PartTaken_WaitsForExternalAnswer_ThenCancelled()
    {
        var s = await NewSetupAsync(5, webhookUrl: "https://wms.example.com/hook");
        var orderId = await NewOrderAsync(s.Owner, 1);
        var number = (await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null)).SalesOrderNumbers.Single();
        await _api.AckAsync(T, s.Connection, number, null);

        await _orders.CancelAsync(T, s.Owner, orderId, Version(orderId), "ลูกค้าขอยกเลิก", null);
        var progress = await _cancel.ProcessAsync(T, s.Owner, orderId, null);
        Assert.Equal("CancelRequested", progress.OrderStatus);
        await _cancel.ProcessAsync(T, s.Owner, orderId, null);   // again: no second cancel event

        Assert.Contains(Body<OrderList>(await _api.GetCancelRequestsAsync(T, s.Connection, 100)).Orders, o => o.FulfillmentNumber == number);
        using (var c = _db.Open())
            Assert.Equal(1, c.ExecuteScalar<int>(@"SELECT COUNT(*) FROM oms.ExternalWmsOutbox x JOIN oms.FulfillmentOrders fo ON fo.Id = x.FulfillmentOrderId
                                                   WHERE fo.FulfillmentNumber = @number AND x.EventType = 'order.cancel_requested'", new { number }));
        var foId = (await _omsOnly.GetFulfillmentAsync(T, s.Owner, orderId)).Single().Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _cancel.ReturnToStockAsync(T, s.Owner, foId, null));
        Assert.Equal(409, (await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("Packed", null, null, null))).StatusCode);

        var answer = await _api.CancelResultAsync(T, s.Connection, number, new ExternalCancelResultRequest("returnedToStock"));
        Assert.Equal(200, answer.StatusCode);
        Assert.Equal("Cancelled", Status(orderId));
    }

    [SqlFact]
    public async Task Cancel_PartTaken_ReportedShipped_CarriesOn()
    {
        var s = await NewSetupAsync(5);
        var orderId = await NewOrderAsync(s.Owner, 1);
        var number = (await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null)).SalesOrderNumbers.Single();
        await _api.AckAsync(T, s.Connection, number, null);
        await _orders.CancelAsync(T, s.Owner, orderId, Version(orderId), "ลูกค้าขอยกเลิก", null);
        await _cancel.ProcessAsync(T, s.Owner, orderId, null);

        var r = await _api.SetStatusAsync(T, s.Connection, number, new ExternalStatusRequest("Shipped", "Kerry", "KE1", null));

        Assert.Equal(200, r.StatusCode);
        var fo = Assert.Single(await _omsOnly.GetFulfillmentAsync(T, s.Owner, orderId));
        Assert.Equal("AlreadyShipped", fo.WmsCancelResult);
        Assert.Equal("KE1", fo.TrackingNumber);
        Assert.Equal("Shipped", Status(orderId));
    }

    [SqlFact]
    public async Task Stock_RejectsUnknownItems_FullSnapshotZeroesTheRest()
    {
        var s = await NewSetupAsync(5);
        var bad = Body<JsonElement>(await _api.SaveStockAsync(T, s.Connection, new ExternalStockRequest("EXT-" + s.OwnerCode[2..], false,
            new[] { new ExternalStockItemDto(s.OwnerCode, "NO-SUCH-SKU", null, 1), new ExternalStockItemDto("NOBODY", "TEST-001", null, 1),
                    new ExternalStockItemDto(s.OwnerCode, "TEST-001", null, -1) })));
        Assert.Equal(3, bad.GetProperty("rejected").GetArrayLength());

        var full = Body<JsonElement>(await _api.SaveStockAsync(T, s.Connection,
            new ExternalStockRequest("EXT-" + s.OwnerCode[2..], true, Array.Empty<ExternalStockItemDto>())));
        Assert.Equal(1, full.GetProperty("zeroed").GetInt32());
        Assert.Equal(400, (await _api.SaveStockAsync(T, s.Connection, new ExternalStockRequest("NOPE", false, Array.Empty<ExternalStockItemDto>()))).StatusCode);
    }

    [SqlFact]
    public async Task Auth_KeyIsHashed_RotateRevokesOldKey()
    {
        var s = await NewSetupAsync(0);
        Assert.NotNull(await _api.AuthenticateAsync(T, s.ApiKey));
        Assert.Null(await _api.AuthenticateAsync(T, s.ApiKey + "x"));
        Assert.Null(await _api.AuthenticateAsync(T, "Bearer nope"));
        using (var c = _db.Open())
            Assert.Equal(0, c.ExecuteScalar<int>("SELECT COUNT(*) FROM oms.ExternalWmsConnections WHERE CAST(ApiKeyHash AS VARCHAR(100)) = @k", new { k = s.ApiKey }));

        var fresh = await _settings.RotateApiKeyAsync(T, s.Connection, null);
        Assert.Null(await _api.AuthenticateAsync(T, s.ApiKey));
        Assert.NotNull(await _api.AuthenticateAsync(T, fresh));
    }

    [SqlFact]
    public async Task Settings_WarehouseCanBelongToOneConnectionOnly_HttpsOnly()
    {
        var s = await NewSetupAsync(0);
        await Assert.ThrowsAsync<ArgumentException>(() => _settings.CreateAsync(T, new ExternalWmsInput("dup", null,
            new[] { new ExternalWarehouseInput(s.Warehouse, "OTHER") }), null));
        await Assert.ThrowsAsync<ArgumentException>(() => _settings.CreateAsync(T, new ExternalWmsInput("plain", "http://example.com/x",
            Array.Empty<ExternalWarehouseInput>()), null));
    }

    [SqlFact]
    public async Task Push_SignsWebhook_RetriesWithBackoff()
    {
        var s = await NewSetupAsync(5, webhookUrl: "https://wms.example.com/hook");
        var orderId = await NewOrderAsync(s.Owner, 1);
        var number = (await _omsOnly.ReleaseAsync(T, s.Owner, orderId, null, null)).SalesOrderNumbers.Single();

        _sender.Fail = true;
        await _push.PushDueAsync(T);
        using (var c = _db.Open())
        {
            var (attempts, next) = c.QuerySingle<(int, DateTime)>(@"SELECT x.Attempts, x.NextAttemptAt FROM oms.ExternalWmsOutbox x
                JOIN oms.FulfillmentOrders fo ON fo.Id = x.FulfillmentOrderId WHERE fo.FulfillmentNumber = @number", new { number });
            Assert.Equal(1, attempts);
            Assert.True(next > DateTime.UtcNow.AddSeconds(30));
            c.Execute(@"UPDATE x SET NextAttemptAt = SYSUTCDATETIME() FROM oms.ExternalWmsOutbox x
                JOIN oms.FulfillmentOrders fo ON fo.Id = x.FulfillmentOrderId WHERE fo.FulfillmentNumber = @number", new { number });
        }

        _sender.Fail = false;
        _sender.Sent.Clear();
        await _push.PushDueAsync(T);
        var sent = Assert.Single(_sender.Sent, x => x.Body.Contains(number));
        Assert.Equal("order.created", sent.Headers["X-Oms-Event"]);
        var sig = sent.Headers["X-Oms-Signature"];
        var t = long.Parse(sig.Split(',')[0][2..]);
        Assert.Equal(ExternalWmsContract.Sign(s.Secret!, t, sent.Body), sig);
        using var doc = JsonDocument.Parse(sent.Body);
        Assert.Equal(number, doc.RootElement.GetProperty("order").GetProperty("fulfillmentNumber").GetString());
    }

    [SqlFact]
    public async Task BothModules_ExternalWarehouse_GoesExternal_OurWarehouse_GetsSalesOrder()
    {
        var s = await NewSetupAsync(5);
        var orderId = await NewOrderAsync(s.Owner, 1);
        var r = await _both.ReleaseAsync(T, s.Owner, orderId, null, null);
        Assert.True(r.Released, r.Message ?? r.HoldReason);
        Assert.Empty(r.SalesOrderIds);
        Assert.NotNull(Assert.Single(await _both.GetFulfillmentAsync(T, s.Owner, orderId)).ExternalConnectionId);
    }

    private sealed class FixedModules(TenantModules m) : ITenantModuleReader
    {
        public Task<TenantModules> GetAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(m);
        public void Invalidate(Guid tenantId) { }
    }

    private sealed class FakeProtector : ISecretProtector
    {
        public byte[] Protect(string plaintext) => Encoding.UTF8.GetBytes("enc:" + plaintext);
        public string Unprotect(byte[] ciphertext) => Encoding.UTF8.GetString(ciphertext)[4..];
    }

    private sealed class FakeSender : IExternalWmsWebhookSender
    {
        public bool Fail { get; set; }
        public List<(string Url, IReadOnlyDictionary<string, string> Headers, string Body)> Sent { get; } = new();

        public Task<WebhookSendResult> SendAsync(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct = default)
        {
            if (Fail) return Task.FromResult(new WebhookSendResult(false, 503, "Service Unavailable"));
            Sent.Add((url, headers, body));
            return Task.FromResult(new WebhookSendResult(true, 200, null));
        }
    }
}
