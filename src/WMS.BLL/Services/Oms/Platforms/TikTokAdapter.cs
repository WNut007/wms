using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WMS.BLL.Services.Oms.Platforms;

// TikTok Shop Partner API, version 202309. AppKey / AppSecret = app key /
// secret; ServiceId (PlatformApps.ExtraJson) is used on the authorise link.
// Every shop call carries shop_cipher, kept in ShopCredentials.ExtraJson.
public sealed class TikTokAdapter : PlatformAdapterBase, IPlatformAdapter
{
    private const string AuthHost = "https://auth.tiktok-shops.com";
    private const string AuthorizeHost = "https://services.tiktokshop.com";

    public string ChannelCode => PlatformChannels.TikTok;

    public string DefaultApiBaseUrl(string environment) => "https://open-api.tiktokglobalshop.com";

    public string BuildAuthorizeUrl(PlatformAppConfig app, string redirectUrl, string state)
    {
        if (string.IsNullOrWhiteSpace(app.ServiceId))
            throw new InvalidOperationException("TikTok Shop app needs its Service ID before shops can be connected.");
        // The redirect URL is fixed in the TikTok app settings; only state travels on the link.
        return $"{AuthorizeHost}/open/authorize?" + Query(new Dictionary<string, string> { ["service_id"] = app.ServiceId!, ["state"] = state });
    }

    public async Task<PlatformTokenGrant> ExchangeCodeAsync(PlatformCallContext ctx, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var code = query.GetValueOrDefault("code") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_code", "TikTok did not return an authorisation code.");
        var data = await TokenAsync(ctx, new Dictionary<string, string> { ["auth_code"] = code, ["grant_type"] = "authorized_code" }, "/api/v2/token/get", ct);
        var token = Str(data, "access_token") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_token", "TikTok returned no access token.");

        // Which shop(s) the seller authorised; Thailand shop first.
        var shops = await CallAsync(ctx, HttpMethod.Get, "/authorization/202309/shops", new Dictionary<string, string>(), null, token, ct);
        var list = Arr(Prop(shops, "shops")).ToList();
        var shop = list.FirstOrDefault(s => string.Equals(Str(s, "region"), "TH", StringComparison.OrdinalIgnoreCase));
        if (shop.ValueKind == JsonValueKind.Undefined) shop = list.FirstOrDefault();
        if (shop.ValueKind == JsonValueKind.Undefined)
            throw new PlatformApiException(PlatformFailureKind.Permanent, "no_shop", "TikTok returned no shop for this authorisation.");
        return Grant(data, Str(shop, "id")!, Clean(Str(shop, "name")) ?? Clean(Str(data, "seller_name")), Str(shop, "cipher"));
    }

    public async Task<PlatformTokenGrant> RefreshAsync(PlatformCallContext ctx, string externalShopId, string refreshToken, string? shopCipher, CancellationToken ct)
    {
        var data = await TokenAsync(ctx, new Dictionary<string, string> { ["refresh_token"] = refreshToken, ["grant_type"] = "refresh_token" }, "/api/v2/token/refresh", ct);
        return Grant(data, externalShopId, null, shopCipher);
    }

    private static PlatformTokenGrant Grant(JsonElement data, string shopId, string? name, string? cipher) =>
        new(shopId, name,
            Str(data, "access_token")!,
            Str(data, "refresh_token") ?? "",
            FromUnixSeconds(Long(data, "access_token_expire_in")) ?? DateTime.UtcNow.AddDays(7),
            FromUnixSeconds(Long(data, "refresh_token_expire_in")),
            cipher);

    private static async Task<JsonElement> TokenAsync(PlatformCallContext ctx, Dictionary<string, string> p, string path, CancellationToken ct)
    {
        p["app_key"] = ctx.App.AppKey;
        p["app_secret"] = ctx.App.AppSecret;
        using var req = new HttpRequestMessage(HttpMethod.Get, AuthHost + path + "?" + Query(p));
        var (doc, _) = await SendJsonAsync(ctx, req, path.TrimStart('/'), ct);
        using (doc) return Data(doc.RootElement, path);
    }

    public async Task<PlatformOrderRefPage> ListOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, DateTime fromUtc, DateTime toUtc, string? cursor, CancellationToken ct)
    {
        var q = new Dictionary<string, string> { ["page_size"] = "50", ["sort_field"] = "update_time", ["sort_order"] = "ASC" };
        if (!string.IsNullOrEmpty(cursor)) q["page_token"] = cursor;
        var body = JsonSerializer.Serialize(new { update_time_ge = Unix(fromUtc), update_time_lt = Unix(toUtc) });
        var data = await CallAsync(ctx, HttpMethod.Post, "/order/202309/orders/search", q, body, shop, ct);
        var refs = Arr(Prop(data, "orders"))
            .Select(o => new PlatformOrderRef(Str(o, "id") ?? "", FromUnixSeconds(Long(o, "update_time"))))
            .Where(r => r.OrderId.Length > 0).ToList();
        var next = Clean(Str(data, "next_page_token"));
        return new PlatformOrderRefPage(refs, next, next is not null);
    }

    public async Task<IReadOnlyList<PlatformOrder>> GetOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<string> orderIds, CancellationToken ct)
    {
        var result = new List<PlatformOrder>();
        foreach (var chunk in orderIds.Chunk(50))
        {
            var data = await CallAsync(ctx, HttpMethod.Get, "/order/202309/orders",
                new Dictionary<string, string> { ["ids"] = string.Join(",", chunk) }, null, shop, ct);
            result.AddRange(Arr(Prop(data, "orders")).Select(MapOrder));
        }
        return result;
    }

    internal static PlatformOrder MapOrder(JsonElement o)
    {
        var status = Str(o, "status") ?? "";
        var pay = Prop(o, "payment");
        var addr = Prop(o, "recipient_address");
        var order = new PlatformOrder
        {
            OrderId = Str(o, "id") ?? "",
            OrderNumber = Str(o, "id"),
            RawStatus = status,
            State = MapState(status),
            CreatedAt = FromUnixSeconds(Long(o, "create_time")) ?? DateTime.UtcNow,
            UpdatedAt = FromUnixSeconds(Long(o, "update_time")) ?? DateTime.UtcNow,
            PaidAt = FromUnixSeconds(Long(o, "paid_time")),
            ShipBy = FromUnixSeconds(Long(o, "rts_sla_time")) ?? FromUnixSeconds(Long(o, "shipping_due_time")),
            IsCod = Bool(o, "is_cod"),
            CarrierName = Clean(Str(o, "shipping_provider")),
            BuyerNote = Clean(Str(o, "buyer_message")),
            CancelReason = Clean(Str(o, "cancel_reason")),
            ExternalBuyerId = Str(o, "user_id"),
        };
        if (pay is { } p)
        {
            order.Currency = Str(p, "currency") ?? "THB";
            order.ItemsSubtotal = Dec(p, "sub_total");
            order.ShippingFeeBuyer = Dec(p, "shipping_fee");
            order.SellerDiscount = Dec(p, "seller_discount");
            order.PlatformDiscount = Dec(p, "platform_discount");
            order.TotalAmount = Dec(p, "total_amount");
        }
        if (addr is { } a)
        {
            order.RecipientName = Clean(Str(a, "name"));
            order.RecipientPhone = Clean(Str(a, "phone_number"));
            order.AddressLine = Clean(Str(a, "address_detail")) ?? Clean(Str(a, "address_line1"));
            order.PostalCode = Clean(Str(a, "postal_code"));
            foreach (var level in Arr(Prop(a, "district_info")))
            {
                var name = Clean(Str(level, "address_name"));
                switch (Str(level, "address_level"))
                {
                    case "L1": order.Province = name; break;
                    case "L2": order.District = name; break;
                    case "L3": order.SubDistrict = name; break;
                }
            }
        }

        // line_items are one row per unit: group by SKU.
        foreach (var g in Arr(Prop(o, "line_items")).Where(l => Str(l, "display_status") != "CANCELLED").GroupBy(l => Str(l, "sku_id") ?? ""))
        {
            var first = g.First();
            order.Lines.Add(new PlatformOrderLine
            {
                ExternalLineId = string.Join(",", g.Select(l => Str(l, "id"))),
                ItemId = Str(first, "product_id") ?? "",
                VariationId = Str(first, "sku_id") ?? "",
                SellerSku = Clean(Str(first, "seller_sku")),
                ItemName = Str(first, "product_name") ?? "",
                VariationName = Clean(Str(first, "sku_name")),
                Quantity = g.Count(),
                UnitPrice = Dec(first, "sale_price"),
                OriginalPrice = Dec(first, "original_price"),
                LineDiscount = g.Sum(l => Dec(l, "seller_discount")),
                PlatformDiscount = g.Sum(l => Dec(l, "platform_discount")),
                PackageId = Clean(Str(first, "package_id")),
                IsGift = Bool(first, "is_gift"),
            });
        }
        foreach (var pkg in Arr(Prop(o, "packages")))
            if (Str(pkg, "id") is { Length: > 0 } id) order.PackageIds.Add(id);
        order.Extra["delivery_option"] = Str(o, "delivery_option_name");
        order.Extra["fulfillment_type"] = Str(o, "fulfillment_type");
        return order;
    }

    internal static PlatformOrderState MapState(string status) => status switch
    {
        "UNPAID" or "ON_HOLD" => PlatformOrderState.Unpaid,     // ON_HOLD = TikTok's cancellation grace window
        "AWAITING_SHIPMENT" or "PARTIALLY_SHIPPING" => PlatformOrderState.ToShip,
        "AWAITING_COLLECTION" => PlatformOrderState.ToShip,
        "IN_TRANSIT" => PlatformOrderState.Shipped,
        "DELIVERED" or "COMPLETED" => PlatformOrderState.Delivered,
        "CANCELLED" => PlatformOrderState.Cancelled,
        _ => PlatformOrderState.Other,
    };

    public bool VerifyWebhook(PlatformAppConfig app, string requestUrl, IReadOnlyDictionary<string, string> headers, string body) =>
        PlatformSigning.FixedTimeEquals(PlatformSigning.AppKeyBodyPush(app.AppSecret, app.AppKey, body), Header(headers, "Authorization"));

    public IReadOnlyList<PlatformWebhookEvent> ParseWebhook(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var shopId = Str(root, "shop_id") ?? "";
        var data = Prop(root, "data");
        var ts = FromUnixSeconds(Long(root, "timestamp"));
        if (data is null || shopId.Length == 0) return Array.Empty<PlatformWebhookEvent>();
        var type = Long(root, "type") switch
        {
            1 => "OrderUpdated",       // order status change
            11 => "OrderUpdated",      // cancellation status change
            _ => "Other",
        };
        return new[] { new PlatformWebhookEvent(shopId, type, Str(data.Value, "order_id"), FromUnixSeconds(Long(data.Value, "update_time")) ?? ts) };
    }

    public async Task<PlatformShipment> ArrangeShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId,
        IReadOnlyList<string> orderLineIds, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(packageId))
            throw new PlatformApiException(PlatformFailureKind.Transient, "no_package", "TikTok order has no package yet.");
        var detail = await CallAsync(ctx, HttpMethod.Get, $"/fulfillment/202309/packages/{packageId}", new Dictionary<string, string>(), null, shop, ct);
        if (Clean(Str(detail, "tracking_number")) is not { } tracking)
        {
            await CallAsync(ctx, HttpMethod.Post, $"/fulfillment/202309/packages/{packageId}/ship", new Dictionary<string, string>(),
                JsonSerializer.Serialize(new { handover_method = "PICKUP" }), shop, ct);
            detail = await CallAsync(ctx, HttpMethod.Get, $"/fulfillment/202309/packages/{packageId}", new Dictionary<string, string>(), null, shop, ct);
            tracking = Clean(Str(detail, "tracking_number"))!;
        }
        return new PlatformShipment(packageId, tracking, Clean(Str(detail, "shipping_provider_name")));
    }

    public async Task<PlatformLabel?> GetLabelAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId,
        string? trackingNumber, CancellationToken ct)
    {
        var data = await CallAsync(ctx, HttpMethod.Get, $"/fulfillment/202309/packages/{packageId}/shipping_documents",
            new Dictionary<string, string> { ["document_type"] = "SHIPPING_LABEL", ["document_size"] = "A6" }, null, shop, ct);
        var url = Clean(Str(data, "doc_url"));
        return url is null ? null : await LazadaAdapter.DownloadAsync(ctx, url, $"label-{orderId}.pdf", "fulfillment/shipping_documents/download", ct);
    }

    // The ship call already books the courier.
    public Task ConfirmShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct) =>
        Task.CompletedTask;

    public async Task<PlatformTracking> GetTrackingAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct)
    {
        var data = await CallAsync(ctx, HttpMethod.Get, $"/fulfillment/202309/orders/{orderId}/tracking", new Dictionary<string, string>(), null, shop, ct);
        var events = Arr(Prop(data, "tracking"))
            .Select(t => new PlatformTrackingEvent("UPDATE", Clean(Str(t, "description")), null, FromUnixMillis(Long(t, "update_time_millis")) ?? DateTime.UtcNow))
            .ToList();
        return new PlatformTracking(null, null, events);
    }

    // ---- catalogue + stock ----

    // Cursor = page_token of products/search (active products). One row per SKU.
    public async Task<PlatformItemPage> ListItemsAsync(PlatformCallContext ctx, PlatformShopAuth shop, string? cursor, CancellationToken ct)
    {
        var q = new Dictionary<string, string> { ["page_size"] = "50" };
        if (!string.IsNullOrEmpty(cursor)) q["page_token"] = cursor;
        var data = await CallAsync(ctx, HttpMethod.Post, "/product/202309/products/search", q,
            JsonSerializer.Serialize(new { status = "ACTIVATE" }), shop, ct);
        var items = Arr(Prop(data, "products")).SelectMany(MapProduct).ToList();
        return new PlatformItemPage(items, Clean(Str(data, "next_page_token")));
    }

    internal static IEnumerable<PlatformListedItem> MapProduct(JsonElement p)
    {
        var itemId = Str(p, "id") ?? "";
        var name = Str(p, "title") ?? itemId;
        foreach (var s in Arr(Prop(p, "skus")))
        {
            var inv = Arr(Prop(s, "inventory")).ToList();
            var attrs = Arr(Prop(s, "sales_attributes")).Select(a => Str(a, "value_name")).Where(v => !string.IsNullOrEmpty(v)).ToList();
            yield return new PlatformListedItem(itemId, Str(s, "id") ?? "", Clean(Str(s, "seller_sku")), name,
                attrs.Count > 0 ? string.Join(" / ", attrs) : null,
                Prop(s, "price") is { } pr ? Dec(pr, "sale_price") : null,
                inv.Count == 0 ? null : inv.Sum(i => Dec(i, "quantity")),
                inv.Count == 1 ? Clean(Str(inv[0], "warehouse_id")) : null);
        }
    }

    // One call per product with all its SKUs. warehouse_id is the seller
    // warehouse the listing reported; TikTok uses the default one when it is left out.
    public async Task<IReadOnlyList<PlatformStockResult>> UpdateStockAsync(PlatformCallContext ctx, PlatformShopAuth shop,
        IReadOnlyList<PlatformStockUpdate> updates, CancellationToken ct)
    {
        var results = new List<PlatformStockResult>();
        foreach (var product in updates.GroupBy(u => u.ItemId))
        {
            var body = JsonSerializer.Serialize(new
            {
                skus = product.Select(u => new
                {
                    id = u.VariationId,
                    inventory = new[] { InventoryEntry(u) },
                }).ToArray(),
            });
            try
            {
                await CallAsync(ctx, HttpMethod.Post, $"/product/202309/products/{Uri.EscapeDataString(product.Key)}/inventory/update",
                    new Dictionary<string, string>(), body, shop, ct);
                results.AddRange(product.Select(u => new PlatformStockResult(u.ItemId, u.VariationId, true, null, null)));
            }
            catch (PlatformApiException ex) when (ex.Kind == PlatformFailureKind.Permanent)
            {
                results.AddRange(product.Select(u => new PlatformStockResult(u.ItemId, u.VariationId, false, ex.ErrorCode, ex.Message)));
            }
        }
        return results;
    }

    private static object InventoryEntry(PlatformStockUpdate u) => string.IsNullOrEmpty(u.LocationId)
        ? new { quantity = u.Quantity }
        : new { warehouse_id = u.LocationId, quantity = u.Quantity };

    // ---- transport ----

    private static long Unix(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static Task<JsonElement> CallAsync(PlatformCallContext ctx, HttpMethod method, string path, Dictionary<string, string> query,
        string? body, PlatformShopAuth shop, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(shop.ShopCipher))
            throw new PlatformApiException(PlatformFailureKind.Auth, "no_cipher", "TikTok shop cipher missing; reconnect the shop.");
        query["shop_cipher"] = shop.ShopCipher!;
        return CallAsync(ctx, method, path, query, body, shop.AccessToken, ct);
    }

    internal static async Task<JsonElement> CallAsync(PlatformCallContext ctx, HttpMethod method, string path, Dictionary<string, string> query,
        string? body, string accessToken, CancellationToken ct)
    {
        var q = new Dictionary<string, string>(query)
        {
            ["app_key"] = ctx.App.AppKey,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        };
        q["sign"] = PlatformSigning.TikTok(ctx.App.AppSecret, path, q, body);
        using var req = new HttpRequestMessage(method, $"{TrimBase(ctx.App.ApiBaseUrl)}{path}?{Query(q)}");
        req.Headers.TryAddWithoutValidation("x-tts-access-token", accessToken);
        if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var (doc, _) = await SendJsonAsync(ctx, req, path.TrimStart('/'), ct);
        using (doc) return Data(doc.RootElement, path);
    }

    private static JsonElement Data(JsonElement root, string path)
    {
        var code = Long(root, "code");
        if (code != 0)
        {
            var kind = code switch
            {
                105001 or 105002 or 105005 or 36004004 => PlatformFailureKind.Auth,   // invalid / expired token
                429 or 36009004 or 11000001 => PlatformFailureKind.Transient,          // rate limit / internal error
                _ when code >= 50000 && code < 60000 => PlatformFailureKind.Transient,
                _ => PlatformFailureKind.Permanent,
            };
            throw new PlatformApiException(kind, code.ToString(CultureInfo.InvariantCulture), $"{path}: {Str(root, "message") ?? code.ToString(CultureInfo.InvariantCulture)}");
        }
        return Prop(root, "data")?.Clone() ?? root.Clone();
    }
}
