using WMS.BLL.Services.Oms.Platforms;
using Xunit;

namespace WMS.UnitTests.Services.Oms.Platforms;

public class PlatformAdapterTests
{
    private static PlatformAppConfig App(string code, string key = "2001", string secret = "secret", string? hook = null) =>
        new(Guid.NewGuid(), code, "Sandbox", key, secret, hook, "https://api.test", 6000, code == "TIKTOK" ? "svc1" : null);

    private static PlatformCallContext Ctx(PlatformAppConfig app, FakePlatformHttp http) => new(app, new HttpClient(http));

    // ---------------- webhooks ----------------

    [Fact]
    public void Shopee_Webhook_VerifiesUrlAndBody_ParsesOrderUpdate()
    {
        var a = new ShopeeAdapter();
        var app = App("SHOPEE", hook: "pushkey");
        const string url = "https://wms.example.com/hooks/oms/shopee/DEMO";
        const string body = "{\"shop_id\":555,\"code\":3,\"timestamp\":1700000000,\"data\":{\"ordersn\":\"2312ABC\",\"status\":\"READY_TO_SHIP\",\"update_time\":1700000100}}";
        var sig = PlatformSigning.ShopeePush("pushkey", url, body);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["authorization"] = sig };

        Assert.True(a.VerifyWebhook(app, url, headers, body));
        Assert.False(a.VerifyWebhook(app, url, headers, body.Replace("555", "556")));
        Assert.False(a.VerifyWebhook(app, url + "x", headers, body));

        var ev = Assert.Single(a.ParseWebhook(body));
        Assert.Equal("555", ev.ExternalShopId);
        Assert.Equal("OrderUpdated", ev.MessageType);
        Assert.Equal("2312ABC", ev.ExternalRef);
    }

    [Fact]
    public void Lazada_Webhook_AppKeyPlusBody()
    {
        var a = new LazadaAdapter();
        var app = App("LAZADA", key: "123456");
        const string body = "{\"seller_id\":\"99\",\"message_type\":0,\"timestamp\":1700000000,\"data\":{\"trade_order_id\":\"777\",\"order_status\":\"pending\",\"status_update_time\":1700000050}}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { ["Authorization"] = PlatformSigning.AppKeyBodyPush("secret", "123456", body) };
        Assert.True(a.VerifyWebhook(app, "", headers, body));
        Assert.False(a.VerifyWebhook(app, "", headers, body + " "));
        var ev = Assert.Single(a.ParseWebhook(body));
        Assert.Equal(("99", "OrderUpdated", "777"), (ev.ExternalShopId, ev.MessageType, ev.ExternalRef));
    }

    [Fact]
    public void TikTok_Webhook_AppKeyPlusBody_Type1IsOrderUpdate()
    {
        var a = new TikTokAdapter();
        var app = App("TIKTOK", key: "abc");
        const string body = "{\"type\":1,\"shop_id\":\"7000\",\"timestamp\":1700000000,\"data\":{\"order_id\":\"576\",\"order_status\":\"AWAITING_SHIPMENT\",\"update_time\":1700000010}}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { ["Authorization"] = PlatformSigning.AppKeyBodyPush("secret", "abc", body) };
        Assert.True(a.VerifyWebhook(app, "", headers, body));
        Assert.False(a.VerifyWebhook(app with { AppSecret = "other" }, "", headers, body));
        var ev = Assert.Single(a.ParseWebhook(body));
        Assert.Equal(("7000", "OrderUpdated", "576"), (ev.ExternalShopId, ev.MessageType, ev.ExternalRef));
    }

    // ---------------- orders ----------------

    [Fact]
    public async Task Shopee_GetOrders_SignsRequest_MapsThaiAddressAndLines()
    {
        var http = new FakePlatformHttp().On("/api/v2/order/get_order_detail", """
            {"error":"","message":"","response":{"order_list":[{
              "order_sn":"2312ABC","order_status":"READY_TO_SHIP","create_time":1700000000,"update_time":1700000100,
              "pay_time":1700000050,"ship_by_date":1700200000,"cod":true,"currency":"THB","total_amount":350.5,
              "estimated_shipping_fee":40,"shipping_carrier":"Flash Express","message_to_seller":"",
              "buyer_user_id":42,"buyer_username":"bob",
              "recipient_address":{"name":"สมชาย","phone":"66812345678","state":"กรุงเทพมหานคร","city":"เขตบางรัก",
                 "district":"แขวงสีลม","zipcode":"10500","full_address":"1/2 ถนนสีลม"},
              "item_list":[{"item_id":10,"model_id":20,"item_sku":"P","model_sku":"SKU-A","item_name":"เสื้อ","model_name":"แดง L",
                 "model_quantity_purchased":2,"model_discounted_price":150,"model_original_price":199}],
              "package_list":[{"package_number":"PKG1"}]}]}}
            """);
        var a = new ShopeeAdapter();
        var app = App("SHOPEE", key: "2001", secret: "pk");
        var orders = await a.GetOrdersAsync(Ctx(app, http), new PlatformShopAuth("555", "tok", null), new[] { "2312ABC" }, default);

        var o = Assert.Single(orders);
        Assert.Equal(PlatformOrderState.ToShip, o.State);
        Assert.True(o.IsCod);
        Assert.Equal(350.5m, o.TotalAmount);
        Assert.Equal(("กรุงเทพมหานคร", "เขตบางรัก", "แขวงสีลม", "10500"), (o.Province, o.District, o.SubDistrict, o.PostalCode));
        var l = Assert.Single(o.Lines);
        Assert.Equal(("SKU-A", "20", 2m, 150m, "PKG1"), (l.SellerSku, l.VariationId, l.Quantity, l.UnitPrice, l.PackageId));
        Assert.Equal(300m, o.ItemsSubtotal);

        var q = FakePlatformHttp.QueryOf(Assert.Single(http.Requests).Uri);
        Assert.Equal("2001", q["partner_id"]);
        Assert.Equal("555", q["shop_id"]);
        Assert.Equal(PlatformSigning.Shopee("pk", "2001", "/api/v2/order/get_order_detail", long.Parse(q["timestamp"]), "tok", "555"), q["sign"]);
    }

    [Theory]
    [InlineData("UNPAID", PlatformOrderState.Unpaid)]
    [InlineData("READY_TO_SHIP", PlatformOrderState.ToShip)]
    [InlineData("SHIPPED", PlatformOrderState.Shipped)]
    [InlineData("COMPLETED", PlatformOrderState.Delivered)]
    [InlineData("IN_CANCEL", PlatformOrderState.CancelRequested)]
    [InlineData("CANCELLED", PlatformOrderState.Cancelled)]
    [InlineData("SOMETHING_NEW", PlatformOrderState.Other)]
    public void Shopee_MapState(string raw, PlatformOrderState expected) => Assert.Equal(expected, ShopeeAdapter.MapState(raw));

    [Fact]
    public void Shopee_ApiError_IsReportedAsPlatformException()
    {
        var http = new FakePlatformHttp().On("/api/v2/order/get_order_list",
            "{\"error\":\"error_auth\",\"message\":\"Invalid access_token.\"}", System.Net.HttpStatusCode.Forbidden);
        var ex = Assert.ThrowsAsync<PlatformApiException>(() => new ShopeeAdapter().ListOrdersAsync(
            Ctx(App("SHOPEE"), http), new PlatformShopAuth("1", "t", null), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, null, default)).Result;
        Assert.Equal(PlatformFailureKind.Auth, ex.Kind);
    }

    [Fact]
    public async Task Lazada_GetOrders_GroupsUnitsBySku_SkipsCancelledUnits()
    {
        var http = new FakePlatformHttp()
            .On("/orders/items/get", """
                {"code":"0","data":[{"order_id":"777","order_items":[
                  {"order_item_id":1,"product_id":5,"sku_id":"S1","sku":"SKU-A","name":"แก้ว","item_price":100,"status":"pending","package_id":"P9","shipment_provider":"LEX TH"},
                  {"order_item_id":2,"product_id":5,"sku_id":"S1","sku":"SKU-A","name":"แก้ว","item_price":100,"status":"pending","package_id":"P9"},
                  {"order_item_id":3,"product_id":6,"sku_id":"S2","sku":"SKU-B","name":"จาน","item_price":50,"status":"canceled"}]}]}
                """)
            .On("/order/get", """
                {"code":"0","data":{"order_id":777,"order_number":777,"statuses":["pending","canceled"],"created_at":"2026-12-01 10:00:00 +0700",
                 "updated_at":"2026-12-01 11:00:00 +0700","payment_method":"COD","shipping_fee":30,"price":"200.00",
                 "address_shipping":{"first_name":"สมหญิง","last_name":"ใจดี","phone":"0811111111","address1":"9 ซอย 1",
                   "address3":"เชียงใหม่","address4":"เมืองเชียงใหม่","address5":"สุเทพ","post_code":"50200"}}}
                """);
        var app = App("LAZADA", key: "123", secret: "s");
        var o = Assert.Single(await new LazadaAdapter().GetOrdersAsync(Ctx(app, http), new PlatformShopAuth("99", "tok", null), new[] { "777" }, default));

        Assert.Equal(PlatformOrderState.ToShip, o.State);
        Assert.True(o.IsCod);
        Assert.Equal(("เชียงใหม่", "เมืองเชียงใหม่", "สุเทพ"), (o.Province, o.District, o.SubDistrict));
        var l = Assert.Single(o.Lines);
        Assert.Equal(("SKU-A", 2m, "1,2", "P9"), (l.SellerSku, l.Quantity, l.ExternalLineId, l.PackageId));
        Assert.Equal("LEX TH", o.CarrierName);

        foreach (var (_, uri, _) in http.Requests)
        {
            var q = FakePlatformHttp.QueryOf(uri);
            Assert.Equal(PlatformSigning.Lazada("s", uri.AbsolutePath, q), q["sign"]);
        }
    }

    [Fact]
    public void Lazada_MapState_AllCancelledIsCancelled_MixedDeliveredIsDelivered()
    {
        Assert.Equal(PlatformOrderState.Cancelled, LazadaAdapter.MapState(new[] { "canceled", "canceled" }));
        Assert.Equal(PlatformOrderState.Delivered, LazadaAdapter.MapState(new[] { "delivered", "canceled" }));
        Assert.Equal(PlatformOrderState.Unpaid, LazadaAdapter.MapState(new[] { "unpaid" }));
        Assert.Equal(PlatformOrderState.Other, LazadaAdapter.MapState(Array.Empty<string>()));
    }

    [Fact]
    public async Task TikTok_GetOrders_UsesCipherAndToken_MapsDistrictLevels()
    {
        var http = new FakePlatformHttp().On("/order/202309/orders", """
            {"code":0,"message":"Success","data":{"orders":[{"id":"576","status":"AWAITING_SHIPMENT","create_time":1700000000,
              "update_time":1700000100,"is_cod":false,"shipping_provider":"J&T Express",
              "payment":{"currency":"THB","sub_total":"240","shipping_fee":"0","seller_discount":"10","platform_discount":"5","total_amount":"225"},
              "recipient_address":{"name":"Ann","phone_number":"(+66)81****678","address_detail":"55/1 หมู่ 2","postal_code":"40000",
                 "district_info":[{"address_level":"L0","address_name":"Thailand"},{"address_level":"L1","address_name":"ขอนแก่น"},
                                  {"address_level":"L2","address_name":"เมืองขอนแก่น"},{"address_level":"L3","address_name":"ในเมือง"}]},
              "line_items":[{"id":"a1","product_id":"p","sku_id":"k1","seller_sku":"SKU-T","product_name":"หมวก","sale_price":"120","original_price":"150","package_id":"PK"},
                            {"id":"a2","product_id":"p","sku_id":"k1","seller_sku":"SKU-T","product_name":"หมวก","sale_price":"120","original_price":"150","package_id":"PK"}],
              "packages":[{"id":"PK"}]}]}}
            """);
        var app = App("TIKTOK", key: "appk", secret: "s");
        var o = Assert.Single(await new TikTokAdapter().GetOrdersAsync(Ctx(app, http), new PlatformShopAuth("7000", "tok", "CIPHER"), new[] { "576" }, default));

        Assert.Equal(PlatformOrderState.ToShip, o.State);
        Assert.Equal(225m, o.TotalAmount);
        Assert.Equal(("ขอนแก่น", "เมืองขอนแก่น", "ในเมือง"), (o.Province, o.District, o.SubDistrict));
        var l = Assert.Single(o.Lines);
        Assert.Equal(("SKU-T", 2m, "PK"), (l.SellerSku, l.Quantity, l.PackageId));

        var q = FakePlatformHttp.QueryOf(Assert.Single(http.Requests).Uri);
        Assert.Equal("CIPHER", q["shop_cipher"]);
        Assert.Equal(PlatformSigning.TikTok("s", "/order/202309/orders", q, null), q["sign"]);
    }

    [Fact]
    public async Task TikTok_WithoutCipher_IsAuthFailure()
    {
        var ex = await Assert.ThrowsAsync<PlatformApiException>(() => new TikTokAdapter().GetOrdersAsync(
            Ctx(App("TIKTOK"), new FakePlatformHttp()), new PlatformShopAuth("1", "t", null), new[] { "1" }, default));
        Assert.Equal(PlatformFailureKind.Auth, ex.Kind);
    }

    [Fact]
    public void AuthorizeUrls_CarryStateAndRedirect()
    {
        const string redirect = "https://wms.example.com/Oms/Shops/Callback/shopee";
        var shopee = new ShopeeAdapter().BuildAuthorizeUrl(App("SHOPEE", secret: "pk"), redirect, "ST4TE");
        Assert.Contains("partner_id=2001", shopee);
        Assert.Contains("ST4TE", Uri.UnescapeDataString(shopee));
        var lazada = new LazadaAdapter().BuildAuthorizeUrl(App("LAZADA", key: "123"), redirect, "ST4TE");
        Assert.Contains("client_id=123", lazada);
        Assert.Contains("state=ST4TE", lazada);
        var tiktok = new TikTokAdapter().BuildAuthorizeUrl(App("TIKTOK"), redirect, "ST4TE");
        Assert.Contains("service_id=svc1", tiktok);
        Assert.Contains("state=ST4TE", tiktok);
    }
}
