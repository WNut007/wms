using System.Net;
using System.Text.Json;
using WMS.BLL.Services.Oms.Platforms;
using Xunit;

namespace WMS.UnitTests.Services.Oms.Platforms;

// Listing import + stock update request shapes for the three adapters.
public class PlatformStockAdapterTests
{
    private static PlatformAppConfig App(string code) =>
        new(Guid.NewGuid(), code, "Sandbox", "2001", "secret", null, "https://api.test", 6000, null);

    private static PlatformCallContext Ctx(string code, FakePlatformHttp http) => new(App(code), new HttpClient(http));

    private static readonly PlatformShopAuth Shop = new("555", "token", "cipher");

    [Fact]
    public async Task Shopee_ListItems_ExpandsModels_AndReadsSellerStock()
    {
        var http = new FakePlatformHttp()
            .On("get_item_list", """{"response":{"item":[{"item_id":10},{"item_id":11}],"has_next_page":true,"next_offset":50}}""")
            .On("get_item_base_info", """{"response":{"item_list":[ {"item_id":10,"item_name":"Mug","item_sku":"MUG","has_model":false,"price_info":[{"current_price":99}], "stock_info_v2":{"seller_stock":[{"location_id":"THZ","stock":7}]}}, {"item_id":11,"item_name":"Shirt","has_model":true}]}}""")
            .On("get_model_list", """{"response":{"tier_variation":[{"option_list":[{"option":"Red"},{"option":"Blue"}]}], "model":[{"model_id":201,"model_sku":"SH-R","tier_index":[0],"stock_info_v2":{"seller_stock":[{"stock":3}]}}, {"model_id":202,"model_sku":"SH-B","tier_index":[1]}]}}""");
        var page = await new ShopeeAdapter().ListItemsAsync(Ctx("SHOPEE", http), Shop, null, default);

        Assert.Equal("50", page.NextCursor);
        Assert.Equal(3, page.Items.Count);
        var mug = page.Items[0];
        Assert.Equal(("10", "", "MUG", 7m, "THZ"), (mug.ItemId, mug.VariationId, mug.SellerSku, mug.Stock, mug.LocationId));
        Assert.Equal(("201", "Red", 3m), (page.Items[1].VariationId, page.Items[1].VariationName, page.Items[1].Stock));
        Assert.Equal(("202", "Blue", (decimal?)null), (page.Items[2].VariationId, page.Items[2].VariationName, page.Items[2].Stock));
    }

    [Fact]
    public async Task Shopee_UpdateStock_OneCallPerItem_ModelZeroForPlainItem_FailureListMapped()
    {
        var http = new FakePlatformHttp().On("update_stock",
            """{"response":{"success_list":[{"model_id":201}],"failure_list":[{"model_id":202,"failed_reason":"model locked"}]}}""");
        var results = await new ShopeeAdapter().UpdateStockAsync(Ctx("SHOPEE", http), Shop, new[]
        {
            new PlatformStockUpdate("10", "", 5, null),
            new PlatformStockUpdate("11", "201", 4, "THZ"),
            new PlatformStockUpdate("11", "202", 0, null),
        }, default);

        Assert.Equal(2, http.Requests.Count);
        using var first = JsonDocument.Parse(http.Requests[0].Body!);
        var model = first.RootElement.GetProperty("stock_list")[0];
        Assert.Equal(0, model.GetProperty("model_id").GetInt64());
        Assert.Equal(5, model.GetProperty("seller_stock")[0].GetProperty("stock").GetInt32());
        using var second = JsonDocument.Parse(http.Requests[1].Body!);
        Assert.Equal("THZ", second.RootElement.GetProperty("stock_list")[0].GetProperty("seller_stock")[0].GetProperty("location_id").GetString());

        Assert.Equal(new[] { true, true, false }, results.Select(r => r.Ok));
        Assert.Equal("model locked", results[2].Message);
    }

    [Fact]
    public async Task Lazada_ListItems_OneRowPerSku_AndUpdateSendsXmlPayload()
    {
        var http = new FakePlatformHttp()
            .On("/products/get", """{"code":"0","data":{"total_products":1,"products":[{"item_id":900,"attributes":{"name":"Mug"}, "skus":[{"SkuId":91,"SellerSku":"MUG","quantity":6,"price":120,"special_price":99,"saleProp":{"color_family":"White"}}]}]}}""")
            .On("/product/stock/sellable/update", """{"code":"0"}""");
        var a = new LazadaAdapter();
        var page = await a.ListItemsAsync(Ctx("LAZADA", http), Shop, null, default);
        var sku = Assert.Single(page.Items);
        Assert.Equal(("900", "91", "MUG", "White", 99m, 6m), (sku.ItemId, sku.VariationId, sku.SellerSku, sku.VariationName, sku.Price, sku.Stock));
        Assert.Null(page.NextCursor);

        var results = await a.UpdateStockAsync(Ctx("LAZADA", http), Shop, new[] { new PlatformStockUpdate("900", "91", 12, null) }, default);
        Assert.True(Assert.Single(results).Ok);
        var body = http.Requests.Last().Body!;
        Assert.Contains(Uri.EscapeDataString("<SellableQuantity>12</SellableQuantity>"), body.Replace("+", "%20"));
        Assert.Equal("<Request><Product><Skus><Sku><ItemId>9&amp;0</ItemId><SkuId>1</SkuId><SellableQuantity>0</SellableQuantity></Sku></Skus></Product></Request>",
            LazadaAdapter.StockPayload(new[] { new PlatformStockUpdate("9&0", "1", 0, null) }));
    }

    [Fact]
    public async Task Lazada_UpdateStock_PlatformErrorMarksBatchFailed()
    {
        var http = new FakePlatformHttp().On("/product/stock/sellable/update", """{"code":"InvalidSku","message":"sku not found"}""");
        var results = await new LazadaAdapter().UpdateStockAsync(Ctx("LAZADA", http), Shop,
            new[] { new PlatformStockUpdate("1", "2", 3, null), new PlatformStockUpdate("1", "3", 3, null) }, default);
        Assert.All(results, r => Assert.False(r.Ok));
        Assert.Equal("InvalidSku", results[0].ErrorCode);
    }

    [Fact]
    public async Task TikTok_ListItems_ReadsWarehouse_AndUpdateGroupsByProduct()
    {
        var http = new FakePlatformHttp()
            .On("/products/search", """{"code":0,"data":{"next_page_token":"p2","products":[{"id":"P1","title":"Mug", "skus":[{"id":"S1","seller_sku":"MUG","price":{"sale_price":"99"},"inventory":[{"warehouse_id":"W1","quantity":4}], "sales_attributes":[{"value_name":"White"}]}]}]}}""")
            .On("/inventory/update", """{"code":0,"data":{}}""");
        var a = new TikTokAdapter();
        var page = await a.ListItemsAsync(Ctx("TIKTOK", http), Shop, null, default);
        var sku = Assert.Single(page.Items);
        Assert.Equal(("P1", "S1", "MUG", "White", 99m, 4m, "W1"),
            (sku.ItemId, sku.VariationId, sku.SellerSku, sku.VariationName, sku.Price, sku.Stock, sku.LocationId));
        Assert.Equal("p2", page.NextCursor);

        var results = await a.UpdateStockAsync(Ctx("TIKTOK", http), Shop, new[]
        {
            new PlatformStockUpdate("P1", "S1", 8, "W1"),
            new PlatformStockUpdate("P1", "S2", 0, null),
        }, default);
        Assert.All(results, r => Assert.True(r.Ok));
        var update = http.Requests.Last();
        Assert.Contains("/product/202309/products/P1/inventory/update", update.Uri.AbsolutePath);
        using var doc = JsonDocument.Parse(update.Body!);
        var skus = doc.RootElement.GetProperty("skus");
        Assert.Equal(2, skus.GetArrayLength());
        Assert.Equal("W1", skus[0].GetProperty("inventory")[0].GetProperty("warehouse_id").GetString());
        Assert.False(skus[1].GetProperty("inventory")[0].TryGetProperty("warehouse_id", out _));
    }
}
