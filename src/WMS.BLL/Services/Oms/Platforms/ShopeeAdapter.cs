using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace WMS.BLL.Services.Oms.Platforms;

// Shopee Open Platform v2. AppKey = partner_id, AppSecret = partner key.
// Endpoints and field names follow the v2 docs as of 2026-12; check them
// against the sandbox before going live (docs/oms/README.md).
public sealed class ShopeeAdapter : PlatformAdapterBase, IPlatformAdapter
{
    private const string OptionalFields =
        "buyer_user_id,buyer_username,estimated_shipping_fee,recipient_address,actual_shipping_fee,note,item_list," +
        "pay_time,shipping_carrier,payment_method,total_amount,package_list,cancel_reason,message_to_seller,cod";

    public string ChannelCode => PlatformChannels.Shopee;

    public string DefaultApiBaseUrl(string environment) => environment == "Sandbox"
        ? "https://partner.test-stable.shopeemobile.com"
        : "https://partner.shopeemobile.com";

    public string BuildAuthorizeUrl(PlatformAppConfig app, string redirectUrl, string state)
    {
        const string path = "/api/v2/shop/auth_partner";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sign = PlatformSigning.Shopee(app.AppSecret, app.AppKey, path, ts);
        // Shopee does not echo a state parameter: it rides inside the redirect URL.
        var redirect = redirectUrl + (redirectUrl.Contains('?') ? "&" : "?") + "state=" + Uri.EscapeDataString(state);
        return $"{TrimBase(app.ApiBaseUrl)}{path}?" + Query(new Dictionary<string, string>
        {
            ["partner_id"] = app.AppKey, ["timestamp"] = ts.ToString(CultureInfo.InvariantCulture),
            ["sign"] = sign, ["redirect"] = redirect,
        });
    }

    public async Task<PlatformTokenGrant> ExchangeCodeAsync(PlatformCallContext ctx, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var code = query.GetValueOrDefault("code") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_code", "Shopee did not return an authorisation code.");
        var shopId = query.GetValueOrDefault("shop_id") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_shop",
            "Shopee did not return a shop id (main-account authorisation is not supported yet).");
        var data = await PublicPostAsync(ctx, "/api/v2/auth/token/get", new { code, shop_id = long.Parse(shopId, CultureInfo.InvariantCulture), partner_id = long.Parse(ctx.App.AppKey, CultureInfo.InvariantCulture) }, ct);
        return Grant(ctx, shopId, data);
    }

    public async Task<PlatformTokenGrant> RefreshAsync(PlatformCallContext ctx, string externalShopId, string refreshToken, string? shopCipher, CancellationToken ct)
    {
        var data = await PublicPostAsync(ctx, "/api/v2/auth/access_token/get", new
        {
            refresh_token = refreshToken,
            shop_id = long.Parse(externalShopId, CultureInfo.InvariantCulture),
            partner_id = long.Parse(ctx.App.AppKey, CultureInfo.InvariantCulture),
        }, ct);
        return Grant(ctx, externalShopId, data);
    }

    private static PlatformTokenGrant Grant(PlatformCallContext ctx, string shopId, JsonElement data)
    {
        var now = ctx.Clock();
        var expireIn = Long(data, "expire_in");
        return new PlatformTokenGrant(
            shopId, null,
            Str(data, "access_token") ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_token", "Shopee returned no access token."),
            Str(data, "refresh_token") ?? "",
            now.AddSeconds(expireIn > 0 ? expireIn : 4 * 3600),
            now.AddDays(30),   // Shopee refresh tokens last 30 days
            null);
    }

    public async Task<PlatformOrderRefPage> ListOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, DateTime fromUtc, DateTime toUtc, string? cursor, CancellationToken ct)
    {
        var resp = await ShopGetAsync(ctx, shop, "/api/v2/order/get_order_list", new Dictionary<string, string>
        {
            ["time_range_field"] = "update_time",
            ["time_from"] = ToUnix(fromUtc), ["time_to"] = ToUnix(toUtc),
            ["page_size"] = "100", ["cursor"] = cursor ?? "",
        }, ct);
        var refs = Arr(Prop(resp, "order_list")).Select(o => new PlatformOrderRef(Str(o, "order_sn") ?? "", null))
            .Where(r => r.OrderId.Length > 0).ToList();
        var more = Bool(resp, "more");
        return new PlatformOrderRefPage(refs, more ? Str(resp, "next_cursor") : null, more);
    }

    public async Task<IReadOnlyList<PlatformOrder>> GetOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<string> orderIds, CancellationToken ct)
    {
        var result = new List<PlatformOrder>();
        foreach (var chunk in orderIds.Chunk(50))
        {
            var resp = await ShopGetAsync(ctx, shop, "/api/v2/order/get_order_detail", new Dictionary<string, string>
            {
                ["order_sn_list"] = string.Join(",", chunk),
                ["response_optional_fields"] = OptionalFields,
            }, ct);
            result.AddRange(Arr(Prop(resp, "order_list")).Select(MapOrder));
        }
        return result;
    }

    internal static PlatformOrder MapOrder(JsonElement o)
    {
        var status = Str(o, "order_status") ?? "";
        var addr = Prop(o, "recipient_address");
        var order = new PlatformOrder
        {
            OrderId = Str(o, "order_sn") ?? "",
            OrderNumber = Str(o, "order_sn"),
            RawStatus = status,
            State = MapState(status),
            CreatedAt = FromUnixSeconds(Long(o, "create_time")) ?? DateTime.UtcNow,
            UpdatedAt = FromUnixSeconds(Long(o, "update_time")) ?? DateTime.UtcNow,
            PaidAt = FromUnixSeconds(Long(o, "pay_time")),
            ShipBy = FromUnixSeconds(Long(o, "ship_by_date")),
            IsCod = Bool(o, "cod"),
            Currency = Str(o, "currency") ?? "THB",
            TotalAmount = Dec(o, "total_amount"),
            ShippingFeeBuyer = Dec(o, "estimated_shipping_fee"),
            CarrierName = Clean(Str(o, "shipping_carrier")),
            BuyerNote = Clean(Str(o, "message_to_seller")),
            CancelReason = Clean(Str(o, "cancel_reason")),
            ExternalBuyerId = Str(o, "buyer_user_id"),
            BuyerUsername = Clean(Str(o, "buyer_username")),
        };
        if (addr is { } a)
        {
            // Thailand: state = province, city = district (amphoe / khet), district = sub-district (tambon / khwaeng).
            order.RecipientName = Clean(Str(a, "name"));
            order.RecipientPhone = Clean(Str(a, "phone"));
            order.Province = Clean(Str(a, "state"));
            order.District = Clean(Str(a, "city"));
            order.SubDistrict = Clean(Str(a, "district"));
            order.PostalCode = Clean(Str(a, "zipcode"));
            order.AddressLine = Clean(Str(a, "full_address"));
        }

        var n = 0;
        foreach (var it in Arr(Prop(o, "item_list")))
        {
            var model = Str(it, "model_id") ?? "0";
            var price = Dec(it, "model_discounted_price");
            var qty = Dec(it, "model_quantity_purchased");
            order.Lines.Add(new PlatformOrderLine
            {
                ExternalLineId = $"{Str(it, "item_id")}-{model}-{++n}",
                ItemId = Str(it, "item_id") ?? "",
                VariationId = model == "0" ? "" : model,
                SellerSku = Clean(Str(it, "model_sku")) ?? Clean(Str(it, "item_sku")),
                ItemName = Str(it, "item_name") ?? "",
                VariationName = Clean(Str(it, "model_name")),
                Quantity = qty,
                UnitPrice = price,
                OriginalPrice = Dec(it, "model_original_price"),
                IsGift = string.Equals(Str(it, "promotion_type"), "add_on_free_gift_sub", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(Str(it, "promotion_type"), "bundle_deal_gift", StringComparison.OrdinalIgnoreCase),
            });
        }
        order.ItemsSubtotal = order.Lines.Sum(l => l.UnitPrice * l.Quantity);
        foreach (var p in Arr(Prop(o, "package_list")))
            if (Str(p, "package_number") is { Length: > 0 } pkg) order.PackageIds.Add(pkg);
        if (order.PackageIds.Count == 1)
            foreach (var l in order.Lines) l.PackageId = order.PackageIds[0];
        order.Extra["payment_method"] = Str(o, "payment_method");
        order.Extra["days_to_ship"] = Str(o, "days_to_ship");
        return order;
    }

    internal static PlatformOrderState MapState(string status) => status switch
    {
        "UNPAID" => PlatformOrderState.Unpaid,
        "READY_TO_SHIP" or "PROCESSED" or "RETRY_SHIP" => PlatformOrderState.ToShip,
        "SHIPPED" or "TO_CONFIRM_RECEIVE" => PlatformOrderState.Shipped,
        "COMPLETED" => PlatformOrderState.Delivered,
        "IN_CANCEL" => PlatformOrderState.CancelRequested,
        "CANCELLED" => PlatformOrderState.Cancelled,
        "TO_RETURN" => PlatformOrderState.Returned,
        _ => PlatformOrderState.Other,
    };

    public bool VerifyWebhook(PlatformAppConfig app, string requestUrl, IReadOnlyDictionary<string, string> headers, string body) =>
        PlatformSigning.FixedTimeEquals(PlatformSigning.ShopeePush(app.WebhookSecret ?? app.AppSecret, requestUrl, body), Header(headers, "Authorization"));

    public IReadOnlyList<PlatformWebhookEvent> ParseWebhook(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var shopId = Str(root, "shop_id") ?? "";
        var code = Long(root, "code");
        var data = Prop(root, "data");
        var ts = FromUnixSeconds(Long(root, "timestamp"));
        if (data is null || shopId.Length == 0) return Array.Empty<PlatformWebhookEvent>();
        var orderSn = Str(data.Value, "ordersn") ?? Str(data.Value, "order_sn");
        return code switch
        {
            3 => new[] { new PlatformWebhookEvent(shopId, "OrderUpdated", orderSn, FromUnixSeconds(Long(data.Value, "update_time")) ?? ts) },
            4 => new[] { new PlatformWebhookEvent(shopId, "TrackingUpdate", orderSn, ts) },
            _ => new[] { new PlatformWebhookEvent(shopId, "Other", orderSn, ts) },
        };
    }

    public async Task<PlatformShipment> ArrangeShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId,
        IReadOnlyList<string> orderLineIds, CancellationToken ct)
    {
        var existing = await TryGetTrackingNumberAsync(ctx, shop, orderId, packageId, ct);
        if (existing is { Length: > 0 })
            return new PlatformShipment(packageId ?? orderId, existing, null);

        var param = await ShopGetAsync(ctx, shop, "/api/v2/logistics/get_shipping_parameter", WithPackage(orderId, packageId), ct);
        object body;
        var needed = Prop(param, "info_needed");
        var wantsPickup = needed is { } n && Prop(n, "pickup") is not null;
        if (wantsPickup && Path(param, "pickup", "address_list") is { } list)
        {
            var addresses = Arr(list).ToList();
            var address = addresses.FirstOrDefault(a => Arr(Prop(a, "address_flag")).Any(f => f.GetString() is "pickup_address" or "default_address"));
            if (address.ValueKind == JsonValueKind.Undefined) address = addresses.FirstOrDefault();
            if (address.ValueKind == JsonValueKind.Undefined)
                throw new PlatformApiException(PlatformFailureKind.Permanent, "no_pickup_address", "Shopee shop has no pickup address set up.");
            var slot = Arr(Prop(address, "time_slot_list")).FirstOrDefault();
            body = new
            {
                order_sn = orderId,
                package_number = packageId,
                pickup = new { address_id = Long(address, "address_id"), pickup_time_id = slot.ValueKind == JsonValueKind.Undefined ? null : Str(slot, "pickup_time_id") },
            };
        }
        else
        {
            body = new { order_sn = orderId, package_number = packageId, dropoff = new { } };
        }
        await ShopPostAsync(ctx, shop, "/api/v2/logistics/ship_order", body, ct);

        // The tracking number usually appears a few seconds after ship_order; the job retries if not.
        var tracking = await TryGetTrackingNumberAsync(ctx, shop, orderId, packageId, ct);
        return new PlatformShipment(packageId ?? orderId, tracking, null);
    }

    private async Task<string?> TryGetTrackingNumberAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId, CancellationToken ct)
    {
        try
        {
            var resp = await ShopGetAsync(ctx, shop, "/api/v2/logistics/get_tracking_number", WithPackage(orderId, packageId), ct);
            return Clean(Str(resp, "tracking_number"));
        }
        catch (PlatformApiException ex) when (ex.Kind == PlatformFailureKind.Permanent)
        {
            return null;   // not arranged yet
        }
    }

    public async Task<PlatformLabel?> GetLabelAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId,
        string? trackingNumber, CancellationToken ct)
    {
        var pkg = packageId == orderId ? null : packageId;
        var item = new Dictionary<string, object?> { ["order_sn"] = orderId, ["package_number"] = pkg, ["tracking_number"] = trackingNumber, ["shipping_document_type"] = "THERMAL_AIR_WAYBILL" };
        var result = await ShopPostAsync(ctx, shop, "/api/v2/logistics/get_shipping_document_result",
            new { order_list = new[] { item } }, ct, allowError: true);
        var status = Arr(Prop(result, "result_list")).Select(r => Str(r, "status")).FirstOrDefault();
        if (status is null or "FAILED" or "")
        {
            await ShopPostAsync(ctx, shop, "/api/v2/logistics/create_shipping_document", new { order_list = new[] { item } }, ct);
            return null;
        }
        if (status != "READY") return null;

        using var req = ShopRequest(ctx, shop, HttpMethod.Post, "/api/v2/logistics/download_shipping_document", null);
        req.Content = JsonContent.Create(new { shipping_document_type = "THERMAL_AIR_WAYBILL", order_list = new[] { new { order_sn = orderId, package_number = pkg } } });
        var (bytes, _, type) = await SendRawAsync(ctx, req, "logistics/download_shipping_document", ct);
        if (type is not null && type.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            using var err = JsonDocument.Parse(bytes);
            ThrowIfError(err.RootElement, "logistics/download_shipping_document");
            return null;
        }
        return new PlatformLabel(bytes, "application/pdf", $"label-{orderId}.pdf");
    }

    // ship_order already hands the parcel to Shopee logistics: nothing more to confirm.
    public Task ConfirmShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct) =>
        Task.CompletedTask;

    public async Task<PlatformTracking> GetTrackingAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct)
    {
        var resp = await ShopGetAsync(ctx, shop, "/api/v2/logistics/get_tracking_info", WithPackage(orderId, packageId == orderId ? null : packageId), ct);
        var events = Arr(Prop(resp, "tracking_info"))
            .Select(t => new PlatformTrackingEvent(
                Str(t, "logistics_status") ?? "UPDATE",
                Clean(Str(t, "description")), null,
                FromUnixSeconds(Long(t, "update_time")) ?? DateTime.UtcNow))
            .ToList();
        return new PlatformTracking(null, MapLogistics(Str(resp, "logistics_status")), events);
    }

    internal static string? MapLogistics(string? status) => status switch
    {
        "LOGISTICS_PICKUP_DONE" => "InTransit",
        "LOGISTICS_DELIVERY_DONE" => "Delivered",
        "LOGISTICS_DELIVERY_FAILED" or "LOGISTICS_PICKUP_RETRY" => null,
        "LOGISTICS_LOST" => "Lost",
        "LOGISTICS_INVALID" or "LOGISTICS_REQUEST_CANCELED" => null,
        _ => null,
    };

    // ---- catalogue + stock ----

    // Cursor = offset into get_item_list. Items with variations expand to one
    // row per model; an item without models is one row with VariationId ''.
    public async Task<PlatformItemPage> ListItemsAsync(PlatformCallContext ctx, PlatformShopAuth shop, string? cursor, CancellationToken ct)
    {
        var list = await ShopGetAsync(ctx, shop, "/api/v2/product/get_item_list", new Dictionary<string, string>
        {
            ["offset"] = string.IsNullOrEmpty(cursor) ? "0" : cursor,
            ["page_size"] = "50",
            ["item_status"] = "NORMAL",
        }, ct);
        var ids = Arr(Prop(list, "item")).Select(i => Str(i, "item_id")).Where(i => !string.IsNullOrEmpty(i)).Cast<string>().ToList();
        var items = new List<PlatformListedItem>();
        if (ids.Count > 0)
        {
            var info = await ShopGetAsync(ctx, shop, "/api/v2/product/get_item_base_info", new Dictionary<string, string>
            {
                ["item_id_list"] = string.Join(",", ids),
            }, ct);
            foreach (var it in Arr(Prop(info, "item_list")))
            {
                var itemId = Str(it, "item_id") ?? "";
                var name = Str(it, "item_name") ?? itemId;
                if (!Bool(it, "has_model"))
                {
                    var stock = SellerStock(it);
                    items.Add(new PlatformListedItem(itemId, "", Clean(Str(it, "item_sku")), name, null,
                        Arr(Prop(it, "price_info")).Select(p => (decimal?)Dec(p, "current_price")).FirstOrDefault(),
                        stock.Qty, stock.Location));
                    continue;
                }
                var models = await ShopGetAsync(ctx, shop, "/api/v2/product/get_model_list",
                    new Dictionary<string, string> { ["item_id"] = itemId }, ct);
                items.AddRange(MapModels(itemId, name, models));
            }
        }
        var more = Bool(list, "has_next_page");
        return new PlatformItemPage(items, more ? Str(list, "next_offset") : null);
    }

    internal static IEnumerable<PlatformListedItem> MapModels(string itemId, string itemName, JsonElement models)
    {
        var tiers = Arr(Prop(models, "tier_variation"))
            .Select(t => Arr(Prop(t, "option_list")).Select(o => Str(o, "option") ?? "").ToList()).ToList();
        foreach (var m in Arr(Prop(models, "model")))
        {
            var names = Arr(Prop(m, "tier_index")).Select((ix, level) =>
                level < tiers.Count && ix.TryGetInt32(out var i) && i >= 0 && i < tiers[level].Count ? tiers[level][i] : null)
                .Where(n => !string.IsNullOrEmpty(n)).ToList();
            var stock = SellerStock(m);
            yield return new PlatformListedItem(itemId, Str(m, "model_id") ?? "", Clean(Str(m, "model_sku")), itemName,
                names.Count > 0 ? string.Join(" / ", names) : Clean(Str(m, "model_name")),
                Arr(Prop(m, "price_info")).Select(p => (decimal?)Dec(p, "current_price")).FirstOrDefault(),
                stock.Qty, stock.Location);
        }
    }

    // stock_info_v2.seller_stock: one entry per seller location (one when the shop has no multi-warehouse).
    private static (decimal? Qty, string? Location) SellerStock(JsonElement e)
    {
        var seller = Arr(Path(e, "stock_info_v2", "seller_stock")).ToList();
        if (seller.Count == 0) return (null, null);
        return (seller.Sum(s => Dec(s, "stock")), seller.Count == 1 ? Clean(Str(seller[0], "location_id")) : null);
    }

    // update_stock takes one item at a time, with all its models in stock_list.
    public async Task<IReadOnlyList<PlatformStockResult>> UpdateStockAsync(PlatformCallContext ctx, PlatformShopAuth shop,
        IReadOnlyList<PlatformStockUpdate> updates, CancellationToken ct)
    {
        var results = new List<PlatformStockResult>();
        foreach (var item in updates.GroupBy(u => u.ItemId))
        {
            var body = new
            {
                item_id = long.Parse(item.Key, CultureInfo.InvariantCulture),
                stock_list = item.Select(u => new
                {
                    model_id = string.IsNullOrEmpty(u.VariationId) ? 0L : long.Parse(u.VariationId, CultureInfo.InvariantCulture),
                    seller_stock = new[] { StockEntry(u) },
                }).ToArray(),
            };
            JsonElement resp;
            try
            {
                resp = await ShopPostAsync(ctx, shop, "/api/v2/product/update_stock", body, ct);
            }
            catch (PlatformApiException ex) when (ex.Kind == PlatformFailureKind.Permanent)
            {
                results.AddRange(item.Select(u => new PlatformStockResult(u.ItemId, u.VariationId, false, ex.ErrorCode, ex.Message)));
                continue;
            }
            results.AddRange(MapStockResponse(item.Key, item.ToList(), resp));
        }
        return results;
    }

    private static object StockEntry(PlatformStockUpdate u) => string.IsNullOrEmpty(u.LocationId)
        ? new { stock = u.Quantity }
        : new { location_id = u.LocationId, stock = u.Quantity };

    internal static IEnumerable<PlatformStockResult> MapStockResponse(string itemId, IReadOnlyList<PlatformStockUpdate> sent, JsonElement resp)
    {
        var failed = Arr(Prop(resp, "failure_list"))
            .GroupBy(f => Str(f, "model_id") ?? "0")
            .ToDictionary(g => g.Key, g => Str(g.First(), "failed_reason") ?? "failed");
        foreach (var u in sent)
        {
            var key = string.IsNullOrEmpty(u.VariationId) ? "0" : u.VariationId;
            yield return failed.TryGetValue(key, out var why)
                ? new PlatformStockResult(itemId, u.VariationId, false, "update_failed", why)
                : new PlatformStockResult(itemId, u.VariationId, true, null, null);
        }
    }

    // ---- transport ----

    private static Dictionary<string, string> WithPackage(string orderId, string? packageId)
    {
        var q = new Dictionary<string, string> { ["order_sn"] = orderId };
        if (!string.IsNullOrEmpty(packageId) && packageId != orderId) q["package_number"] = packageId;
        return q;
    }

    private static string ToUnix(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static HttpRequestMessage ShopRequest(PlatformCallContext ctx, PlatformShopAuth shop, HttpMethod method, string path,
        IReadOnlyDictionary<string, string>? extra)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var q = new Dictionary<string, string>
        {
            ["partner_id"] = ctx.App.AppKey, ["timestamp"] = ts.ToString(CultureInfo.InvariantCulture),
            ["access_token"] = shop.AccessToken, ["shop_id"] = shop.ExternalShopId,
            ["sign"] = PlatformSigning.Shopee(ctx.App.AppSecret, ctx.App.AppKey, path, ts, shop.AccessToken, shop.ExternalShopId),
        };
        if (extra is not null) foreach (var (k, v) in extra) q[k] = v;
        return new HttpRequestMessage(method, $"{TrimBase(ctx.App.ApiBaseUrl)}{path}?{Query(q)}");
    }

    private static async Task<JsonElement> ShopGetAsync(PlatformCallContext ctx, PlatformShopAuth shop, string path,
        IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        using var req = ShopRequest(ctx, shop, HttpMethod.Get, path, query);
        var (doc, _) = await SendJsonAsync(ctx, req, path.Replace("/api/v2/", ""), ct);
        using (doc) return Response(doc.RootElement, path);
    }

    private static async Task<JsonElement> ShopPostAsync(PlatformCallContext ctx, PlatformShopAuth shop, string path, object body,
        CancellationToken ct, bool allowError = false)
    {
        using var req = ShopRequest(ctx, shop, HttpMethod.Post, path, null);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var (doc, _) = await SendJsonAsync(ctx, req, path.Replace("/api/v2/", ""), ct);
        using (doc)
        {
            if (allowError && !string.IsNullOrEmpty(Str(doc.RootElement, "error")))
                return default;
            return Response(doc.RootElement, path);
        }
    }

    private static async Task<JsonElement> PublicPostAsync(PlatformCallContext ctx, string path, object body, CancellationToken ct)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var url = $"{TrimBase(ctx.App.ApiBaseUrl)}{path}?" + Query(new Dictionary<string, string>
        {
            ["partner_id"] = ctx.App.AppKey, ["timestamp"] = ts.ToString(CultureInfo.InvariantCulture),
            ["sign"] = PlatformSigning.Shopee(ctx.App.AppSecret, ctx.App.AppKey, path, ts),
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        var (doc, _) = await SendJsonAsync(ctx, req, path.Replace("/api/v2/", ""), ct);
        using (doc)
        {
            ThrowIfError(doc.RootElement, path);
            return doc.RootElement.Clone();
        }
    }

    // Business calls wrap the payload in "response"; errors come in "error" + "message".
    private static JsonElement Response(JsonElement root, string path)
    {
        ThrowIfError(root, path);
        return Prop(root, "response")?.Clone() ?? root.Clone();
    }

    private static void ThrowIfError(JsonElement root, string path)
    {
        var error = Str(root, "error");
        if (string.IsNullOrEmpty(error)) return;
        var message = Str(root, "message") ?? error;
        var kind = error switch
        {
            _ when error.Contains("auth", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("token", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("shop_unbind", StringComparison.OrdinalIgnoreCase) => PlatformFailureKind.Auth,
            _ when error.Contains("server", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("too_many", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("busy", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("rate", StringComparison.OrdinalIgnoreCase) => PlatformFailureKind.Transient,
            _ => PlatformFailureKind.Permanent,
        };
        throw new PlatformApiException(kind, error, $"{path}: {message}");
    }
}
