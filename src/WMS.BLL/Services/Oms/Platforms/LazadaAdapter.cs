using System.Globalization;
using System.Text.Json;

namespace WMS.BLL.Services.Oms.Platforms;

// Lazada Open Platform (Thailand). AppKey / AppSecret = app key / secret.
// Order items arrive one row per unit; lines are grouped by sku_id.
// Fulfilment uses the pack → print → ready-to-ship flow.
public sealed class LazadaAdapter : PlatformAdapterBase, IPlatformAdapter
{
    private const string AuthHost = "https://auth.lazada.com";

    public string ChannelCode => PlatformChannels.Lazada;

    public string DefaultApiBaseUrl(string environment) => "https://api.lazada.co.th/rest";

    public string BuildAuthorizeUrl(PlatformAppConfig app, string redirectUrl, string state) =>
        $"{AuthHost}/oauth/authorize?" + Query(new Dictionary<string, string>
        {
            ["response_type"] = "code", ["force_auth"] = "true", ["country"] = "th",
            ["redirect_uri"] = redirectUrl, ["client_id"] = app.AppKey, ["state"] = state,
        });

    public async Task<PlatformTokenGrant> ExchangeCodeAsync(PlatformCallContext ctx, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var code = query.GetValueOrDefault("code") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_code", "Lazada did not return an authorisation code.");
        var root = await CallAsync(ctx, HttpMethod.Post, AuthHost + "/rest", "/auth/token/create", new Dictionary<string, string> { ["code"] = code }, null, ct);
        return Grant(ctx, root, null);
    }

    public async Task<PlatformTokenGrant> RefreshAsync(PlatformCallContext ctx, string externalShopId, string refreshToken, string? shopCipher, CancellationToken ct)
    {
        var root = await CallAsync(ctx, HttpMethod.Post, AuthHost + "/rest", "/auth/token/refresh", new Dictionary<string, string> { ["refresh_token"] = refreshToken }, null, ct);
        return Grant(ctx, root, externalShopId);
    }

    private static PlatformTokenGrant Grant(PlatformCallContext ctx, JsonElement root, string? knownSellerId)
    {
        var now = ctx.Clock();
        var info = Arr(Prop(root, "country_user_info")).FirstOrDefault(c => string.Equals(Str(c, "country"), "th", StringComparison.OrdinalIgnoreCase));
        if (info.ValueKind == JsonValueKind.Undefined) info = Arr(Prop(root, "country_user_info")).FirstOrDefault();
        var sellerId = knownSellerId ?? (info.ValueKind == JsonValueKind.Undefined ? null : Str(info, "seller_id"))
            ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_seller", "Lazada returned no Thai seller for this account.");
        var refreshIn = Long(root, "refresh_expires_in");
        return new PlatformTokenGrant(
            sellerId, Clean(Str(root, "account")),
            Str(root, "access_token") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_token", "Lazada returned no access token."),
            Str(root, "refresh_token") ?? "",
            now.AddSeconds(Math.Max(Long(root, "expires_in"), 3600)),
            refreshIn > 0 ? now.AddSeconds(refreshIn) : null,
            null);
    }

    public async Task<PlatformOrderRefPage> ListOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, DateTime fromUtc, DateTime toUtc, string? cursor, CancellationToken ct)
    {
        const int limit = 100;
        var offset = int.TryParse(cursor, out var o) ? o : 0;
        var data = await ShopGetAsync(ctx, shop, "/orders/get", new Dictionary<string, string>
        {
            ["update_after"] = Iso(fromUtc), ["update_before"] = Iso(toUtc),
            ["sort_by"] = "updated_at", ["sort_direction"] = "ASC",
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture), ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
        }, ct);
        var orders = Arr(Prop(data, "orders"))
            .Select(x => new PlatformOrderRef(Str(x, "order_id") ?? "", ParseIso(Str(x, "updated_at"))))
            .Where(r => r.OrderId.Length > 0).ToList();
        var more = orders.Count == limit;
        return new PlatformOrderRefPage(orders, more ? (offset + limit).ToString(CultureInfo.InvariantCulture) : null, more);
    }

    public async Task<IReadOnlyList<PlatformOrder>> GetOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<string> orderIds, CancellationToken ct)
    {
        var result = new List<PlatformOrder>();
        foreach (var chunk in orderIds.Chunk(50))
        {
            var headers = new Dictionary<string, JsonElement>();
            foreach (var id in chunk)
                headers[id] = await ShopGetAsync(ctx, shop, "/order/get", new Dictionary<string, string> { ["order_id"] = id }, ct);
            var items = await ShopGetAsync(ctx, shop, "/orders/items/get",
                new Dictionary<string, string> { ["order_ids"] = "[" + string.Join(",", chunk) + "]" }, ct);
            var itemsByOrder = Arr(items).ToDictionary(x => Str(x, "order_id") ?? "", x => Prop(x, "order_items"));
            foreach (var id in chunk)
                result.Add(MapOrder(headers[id], itemsByOrder.GetValueOrDefault(id)));
        }
        return result;
    }

    internal static PlatformOrder MapOrder(JsonElement h, JsonElement? items)
    {
        var statuses = Arr(Prop(h, "statuses")).Select(s => s.GetString() ?? "").ToList();
        var addr = Prop(h, "address_shipping");
        var order = new PlatformOrder
        {
            OrderId = Str(h, "order_id") ?? "",
            OrderNumber = Str(h, "order_number") ?? Str(h, "order_id"),
            RawStatus = string.Join(",", statuses.Distinct()),
            State = MapState(statuses),
            CreatedAt = ParseIso(Str(h, "created_at")) ?? DateTime.UtcNow,
            UpdatedAt = ParseIso(Str(h, "updated_at")) ?? DateTime.UtcNow,
            IsCod = string.Equals(Str(h, "payment_method"), "COD", StringComparison.OrdinalIgnoreCase),
            ShippingFeeBuyer = Dec(h, "shipping_fee"),
            SellerDiscount = Dec(h, "voucher_seller"),
            PlatformDiscount = Dec(h, "voucher_platform"),
            BuyerNote = Clean(Str(h, "remarks")),
            ExternalBuyerId = Str(h, "buyer_id"),
        };
        if (addr is { } a)
        {
            // Thailand: address3 = province, address4 = district, address5 = sub-district.
            order.RecipientName = Clean($"{Str(a, "first_name")} {Str(a, "last_name")}");
            order.RecipientPhone = Clean(Str(a, "phone"));
            order.AddressLine = Clean(string.Join(" ", new[] { Str(a, "address1"), Str(a, "address2") }.Where(s => !string.IsNullOrWhiteSpace(s))));
            order.Province = Clean(Str(a, "address3")) ?? Clean(Str(a, "city"));
            order.District = Clean(Str(a, "address4"));
            order.SubDistrict = Clean(Str(a, "address5"));
            order.PostalCode = Clean(Str(a, "post_code"));
        }

        var units = Arr(items).ToList();
        foreach (var g in units.Where(u => !IsCancelled(Str(u, "status"))).GroupBy(u => Str(u, "sku_id") ?? Str(u, "shop_sku") ?? Str(u, "sku") ?? ""))
        {
            var first = g.First();
            order.Lines.Add(new PlatformOrderLine
            {
                ExternalLineId = string.Join(",", g.Select(u => Str(u, "order_item_id"))),
                ItemId = Str(first, "product_id") ?? "",
                VariationId = Str(first, "sku_id") ?? "",
                SellerSku = Clean(Str(first, "sku")),
                ItemName = Str(first, "name") ?? "",
                VariationName = Clean(Str(first, "variation")),
                Quantity = g.Count(),
                UnitPrice = Dec(first, "item_price"),
                OriginalPrice = Dec(first, "item_price"),
                LineDiscount = g.Sum(u => Dec(u, "voucher_seller")),
                PlatformDiscount = g.Sum(u => Dec(u, "voucher_platform")),
                PackageId = Clean(Str(first, "package_id")),
            });
            if (order.CarrierName is null) order.CarrierName = Clean(Str(first, "shipment_provider"));
        }
        foreach (var pkg in units.Select(u => Clean(Str(u, "package_id"))).Where(p => p is not null).Distinct())
            order.PackageIds.Add(pkg!);
        order.ItemsSubtotal = order.Lines.Sum(l => l.UnitPrice * l.Quantity);
        order.TotalAmount = Dec(h, "price") + order.ShippingFeeBuyer - order.SellerDiscount - order.PlatformDiscount;
        order.Extra["payment_method"] = Str(h, "payment_method");
        order.Extra["order_item_ids"] = string.Join(",", units.Select(u => Str(u, "order_item_id")));
        return order;
    }

    private static bool IsCancelled(string? status) => status is "canceled" or "cancelled";

    internal static PlatformOrderState MapState(IReadOnlyCollection<string> statuses)
    {
        if (statuses.Count == 0) return PlatformOrderState.Other;
        if (statuses.All(IsCancelled)) return PlatformOrderState.Cancelled;
        var live = statuses.Where(s => !IsCancelled(s)).ToList();
        if (live.Any(s => s == "unpaid")) return PlatformOrderState.Unpaid;
        if (live.Any(s => s is "pending" or "topack" or "packed" or "ready_to_ship" or "toship" or "repacked" or "ready_to_ship_pending"))
            return PlatformOrderState.ToShip;
        if (live.All(s => s is "delivered" or "confirmed")) return PlatformOrderState.Delivered;
        if (live.Any(s => s is "shipped" or "shipped_back" or "in_transit")) return PlatformOrderState.Shipped;
        if (live.Any(s => s is "returned" or "shipped_back_success")) return PlatformOrderState.Returned;
        return PlatformOrderState.Other;
    }

    public bool VerifyWebhook(PlatformAppConfig app, string requestUrl, IReadOnlyDictionary<string, string> headers, string body) =>
        PlatformSigning.FixedTimeEquals(PlatformSigning.AppKeyBodyPush(app.AppSecret, app.AppKey, body), Header(headers, "Authorization"));

    public IReadOnlyList<PlatformWebhookEvent> ParseWebhook(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var seller = Str(root, "seller_id") ?? "";
        var data = Prop(root, "data");
        var ts = FromUnixSeconds(Long(root, "timestamp"));
        if (data is null || seller.Length == 0) return Array.Empty<PlatformWebhookEvent>();
        var type = Long(root, "message_type") == 0 ? "OrderUpdated" : "Other";
        return new[] { new PlatformWebhookEvent(seller, type, Str(data.Value, "trade_order_id"), FromUnixSeconds(Long(data.Value, "status_update_time")) ?? ts) };
    }

    public async Task<PlatformShipment> ArrangeShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId,
        IReadOnlyList<string> orderLineIds, CancellationToken ct)
    {
        var itemIds = orderLineIds.SelectMany(i => i.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(i => long.Parse(i, CultureInfo.InvariantCulture)).ToArray();
        var packReq = JsonSerializer.Serialize(new
        {
            pack_order_list = new[] { new { order_item_list = itemIds, order_id = long.Parse(orderId, CultureInfo.InvariantCulture) } },
            delivery_type = "dropship",
            shipping_allocate_type = "TFS",
        });
        var data = await ShopPostAsync(ctx, shop, "/order/fulfill/pack", new Dictionary<string, string> { ["packReq"] = packReq }, ct);
        var pkg = Arr(Prop(data, "pack_order_list")).SelectMany(p => Arr(Prop(p, "order_item_list"))).FirstOrDefault();
        if (pkg.ValueKind == JsonValueKind.Undefined)
            throw new PlatformApiException(PlatformFailureKind.Transient, "no_package", "Lazada pack returned no package yet.");
        return new PlatformShipment(Str(pkg, "package_id") ?? packageId ?? orderId, Clean(Str(pkg, "tracking_number")), Clean(Str(pkg, "shipment_provider")));
    }

    public async Task<PlatformLabel?> GetLabelAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId,
        string? trackingNumber, CancellationToken ct)
    {
        var req = JsonSerializer.Serialize(new { doc_type = "PDF", packages = new[] { new { package_id = packageId } } });
        var data = await ShopGetAsync(ctx, shop, "/order/package/document/get", new Dictionary<string, string> { ["getDocumentReq"] = req }, ct);
        var url = Clean(Str(data, "pdf_url")) ?? Clean(Path(data, "data") is { } d ? Str(d, "pdf_url") : null);
        if (url is null) return null;
        return await DownloadAsync(ctx, url, $"label-{orderId}.pdf", "order/package/document/download", ct);
    }

    public async Task ConfirmShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct)
    {
        var req = JsonSerializer.Serialize(new { packages = new[] { new { package_id = packageId } } });
        await ShopPostAsync(ctx, shop, "/order/package/rts", new Dictionary<string, string> { ["readyToShipReq"] = req }, ct);
    }

    public async Task<PlatformTracking> GetTrackingAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct)
    {
        var data = await ShopGetAsync(ctx, shop, "/logistic/order/trace", new Dictionary<string, string> { ["order_id"] = orderId }, ct);
        var pkg = Arr(Prop(data, "packages")).FirstOrDefault(p => Str(p, "package_id") == packageId);
        if (pkg.ValueKind == JsonValueKind.Undefined) pkg = Arr(Prop(data, "packages")).FirstOrDefault();
        if (pkg.ValueKind == JsonValueKind.Undefined) return new PlatformTracking(null, null, Array.Empty<PlatformTrackingEvent>());
        var events = Arr(Prop(pkg, "logistic_detail_info_list"))
            .Select(e => new PlatformTrackingEvent(Str(e, "detail_type") ?? "UPDATE", Clean(Str(e, "description")) ?? Clean(Str(e, "title")),
                null, FromUnixMillis(Long(e, "event_time")) ?? DateTime.UtcNow))
            .ToList();
        var last = events.OrderBy(e => e.OccurredAt).LastOrDefault()?.Code;
        var parcel = last switch
        {
            "delivered" => "Delivered",
            "picked_up" or "in_transit" or "shipped" => "InTransit",
            "returned" or "return_to_seller" => "ReturnedToSender",
            "lost" or "lost_by_3pl" => "Lost",
            _ => null,
        };
        return new PlatformTracking(Clean(Str(pkg, "tracking_number")), parcel, events);
    }

    // ---- catalogue + stock ----

    // Cursor = offset into /products/get (live products). One row per SKU.
    public async Task<PlatformItemPage> ListItemsAsync(PlatformCallContext ctx, PlatformShopAuth shop, string? cursor, CancellationToken ct)
    {
        const int pageSize = 50;
        var offset = int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var data = await ShopGetAsync(ctx, shop, "/products/get", new Dictionary<string, string>
        {
            ["filter"] = "live",
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["limit"] = pageSize.ToString(CultureInfo.InvariantCulture),
        }, ct);
        var products = Arr(Prop(data, "products")).ToList();
        var items = products.SelectMany(MapProduct).ToList();
        var total = Long(data, "total_products");
        var next = offset + products.Count;
        return new PlatformItemPage(items, products.Count == pageSize && (total == 0 || next < total)
            ? next.ToString(CultureInfo.InvariantCulture) : null);
    }

    internal static IEnumerable<PlatformListedItem> MapProduct(JsonElement p)
    {
        var itemId = Str(p, "item_id") ?? "";
        var name = Prop(p, "attributes") is { } a ? Str(a, "name") ?? itemId : itemId;
        foreach (var s in Arr(Prop(p, "skus")))
        {
            var variation = Prop(s, "saleProp") is { ValueKind: JsonValueKind.Object } sp
                ? string.Join(" / ", sp.EnumerateObject().Select(x => x.Value.ToString()).Where(v => v.Length > 0))
                : null;
            var special = Dec(s, "special_price");
            yield return new PlatformListedItem(itemId, Str(s, "SkuId") ?? Str(s, "sku_id") ?? "", Clean(Str(s, "SellerSku")), name,
                string.IsNullOrEmpty(variation) ? null : variation,
                special > 0 ? special : Dec(s, "price"),
                Prop(s, "quantity") is null ? null : Dec(s, "quantity"), null);
        }
    }

    // sellable/update sets what buyers can buy (Lazada keeps its own reserved
    // count on top). Up to 50 SKUs per call; the payload is XML.
    public async Task<IReadOnlyList<PlatformStockResult>> UpdateStockAsync(PlatformCallContext ctx, PlatformShopAuth shop,
        IReadOnlyList<PlatformStockUpdate> updates, CancellationToken ct)
    {
        var results = new List<PlatformStockResult>();
        foreach (var chunk in updates.Chunk(50))
        {
            try
            {
                await ShopPostAsync(ctx, shop, "/product/stock/sellable/update",
                    new Dictionary<string, string> { ["payload"] = StockPayload(chunk) }, ct);
                results.AddRange(chunk.Select(u => new PlatformStockResult(u.ItemId, u.VariationId, true, null, null)));
            }
            catch (PlatformApiException ex) when (ex.Kind == PlatformFailureKind.Permanent)
            {
                results.AddRange(chunk.Select(u => new PlatformStockResult(u.ItemId, u.VariationId, false, ex.ErrorCode, ex.Message)));
            }
        }
        return results;
    }

    internal static string StockPayload(IEnumerable<PlatformStockUpdate> updates)
    {
        var sb = new System.Text.StringBuilder("<Request><Product><Skus>");
        foreach (var u in updates)
            sb.Append("<Sku><ItemId>").Append(System.Security.SecurityElement.Escape(u.ItemId)).Append("</ItemId>")
              .Append("<SkuId>").Append(System.Security.SecurityElement.Escape(u.VariationId)).Append("</SkuId>")
              .Append("<SellableQuantity>").Append(u.Quantity.ToString(CultureInfo.InvariantCulture)).Append("</SellableQuantity></Sku>");
        return sb.Append("</Skus></Product></Request>").ToString();
    }

    // ---- transport ----

    private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    private static Task<JsonElement> ShopGetAsync(PlatformCallContext ctx, PlatformShopAuth shop, string path, Dictionary<string, string> p, CancellationToken ct) =>
        DataOf(CallAsync(ctx, HttpMethod.Get, ctx.App.ApiBaseUrl, path, p, shop.AccessToken, ct));

    private static Task<JsonElement> ShopPostAsync(PlatformCallContext ctx, PlatformShopAuth shop, string path, Dictionary<string, string> p, CancellationToken ct) =>
        DataOf(CallAsync(ctx, HttpMethod.Post, ctx.App.ApiBaseUrl, path, p, shop.AccessToken, ct));

    private static async Task<JsonElement> DataOf(Task<JsonElement> call)
    {
        var root = await call;
        return Prop(root, "data")?.Clone() ?? root;
    }

    internal static async Task<JsonElement> CallAsync(PlatformCallContext ctx, HttpMethod method, string baseUrl, string path,
        Dictionary<string, string> parameters, string? accessToken, CancellationToken ct)
    {
        var p = new Dictionary<string, string>(parameters)
        {
            ["app_key"] = ctx.App.AppKey,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["sign_method"] = "sha256",
        };
        if (accessToken is not null) p["access_token"] = accessToken;
        p["sign"] = PlatformSigning.Lazada(ctx.App.AppSecret, path, p);

        var url = TrimBase(baseUrl) + path;
        using var req = method == HttpMethod.Get
            ? new HttpRequestMessage(HttpMethod.Get, url + "?" + Query(p))
            : new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(p) };
        var (doc, _) = await SendJsonAsync(ctx, req, path.TrimStart('/'), ct);
        using (doc)
        {
            var root = doc.RootElement;
            var code = Str(root, "code");
            if (code is not null && code != "0")
            {
                var kind = code switch
                {
                    "IllegalAccessToken" or "MissingAccessToken" or "AccessTokenExpired" or "InvalidRefreshToken" => PlatformFailureKind.Auth,
                    "ApiCallLimit" or "AppCallLimit" or "ServiceTimeout" or "ServiceUnavailable" or "SellerCallLimit" => PlatformFailureKind.Transient,
                    _ when code.StartsWith("ISP", StringComparison.Ordinal) => PlatformFailureKind.Transient,
                    _ => PlatformFailureKind.Permanent,
                };
                throw new PlatformApiException(kind, code, $"{path}: {Str(root, "message") ?? code}");
            }
            return root.Clone();
        }
    }

    internal static async Task<PlatformLabel?> DownloadAsync(PlatformCallContext ctx, string url, string fileName, string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new PlatformApiException(PlatformFailureKind.Permanent, "bad_doc_url", "Label URL is not https.");
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        var (bytes, _, type) = await SendRawAsync(ctx, req, endpoint, ct);
        return bytes.Length == 0 ? null : new PlatformLabel(bytes, type ?? "application/pdf", fileName);
    }
}
