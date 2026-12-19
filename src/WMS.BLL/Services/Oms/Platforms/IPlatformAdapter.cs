namespace WMS.BLL.Services.Oms.Platforms;

// One platform's API surface, in the OMS's terms. Adapters hold no state: the
// app config, HTTP client and call log travel in PlatformCallContext.
public interface IPlatformAdapter
{
    string ChannelCode { get; }

    string DefaultApiBaseUrl(string environment);

    // Where the seller is sent to authorise our app. `state` round-trips to the callback.
    string BuildAuthorizeUrl(PlatformAppConfig app, string redirectUrl, string state);

    // Callback query (code, shop_id, ...) → tokens for the shop.
    Task<PlatformTokenGrant> ExchangeCodeAsync(PlatformCallContext ctx, IReadOnlyDictionary<string, string> query, CancellationToken ct);

    Task<PlatformTokenGrant> RefreshAsync(PlatformCallContext ctx, string externalShopId, string refreshToken, string? shopCipher, CancellationToken ct);

    // Orders updated in [from, to), one page at a time.
    Task<PlatformOrderRefPage> ListOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, DateTime fromUtc, DateTime toUtc, string? cursor, CancellationToken ct);

    Task<IReadOnlyList<PlatformOrder>> GetOrdersAsync(PlatformCallContext ctx, PlatformShopAuth shop, IReadOnlyList<string> orderIds, CancellationToken ct);

    // headers: case-insensitive. requestUrl: the full URL the platform called (Shopee signs it).
    bool VerifyWebhook(PlatformAppConfig app, string requestUrl, IReadOnlyDictionary<string, string> headers, string body);

    IReadOnlyList<PlatformWebhookEvent> ParseWebhook(string body);

    // Books the platform's logistics for the package (pickup when offered, else drop-off)
    // and returns the tracking number once the platform has one.
    Task<PlatformShipment> ArrangeShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string? packageId, IReadOnlyList<string> orderLineIds, CancellationToken ct);

    // Null while the platform is still generating the document (retry later).
    Task<PlatformLabel?> GetLabelAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, string? trackingNumber, CancellationToken ct);

    // Tells the platform the parcel left the warehouse, where the platform needs that step (Lazada RTS).
    Task ConfirmShipmentAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct);

    Task<PlatformTracking> GetTrackingAsync(PlatformCallContext ctx, PlatformShopAuth shop, string orderId, string packageId, CancellationToken ct);

    // The shop's live listings, one page at a time (cursor null = first page).
    Task<PlatformItemPage> ListItemsAsync(PlatformCallContext ctx, PlatformShopAuth shop, string? cursor, CancellationToken ct);

    // Sets the sellable quantity. Returns one result per update; a whole-call
    // failure throws PlatformApiException instead.
    Task<IReadOnlyList<PlatformStockResult>> UpdateStockAsync(PlatformCallContext ctx, PlatformShopAuth shop,
        IReadOnlyList<PlatformStockUpdate> updates, CancellationToken ct);
}

public sealed class PlatformCallContext
{
    public PlatformCallContext(PlatformAppConfig app, HttpClient http, Func<DateTime>? clock = null)
    {
        App = app;
        Http = http;
        Clock = clock ?? (() => DateTime.UtcNow);
    }

    public PlatformAppConfig App { get; }
    public HttpClient Http { get; }
    public Func<DateTime> Clock { get; }
    public List<PlatformApiCall> Calls { get; } = new();

    // Per-shop pacing: at most App.RateLimitPerMinute calls per minute from this context.
    internal DateTime LastCallAt { get; set; } = DateTime.MinValue;
}

public interface IPlatformAdapterRegistry
{
    IPlatformAdapter Get(string channelCode);
}

public sealed class PlatformAdapterRegistry : IPlatformAdapterRegistry
{
    private readonly Dictionary<string, IPlatformAdapter> _adapters;

    public PlatformAdapterRegistry(IEnumerable<IPlatformAdapter> adapters) =>
        _adapters = adapters.ToDictionary(a => a.ChannelCode, StringComparer.OrdinalIgnoreCase);

    public IPlatformAdapter Get(string channelCode) =>
        _adapters.TryGetValue(channelCode, out var a) ? a
            : throw new InvalidOperationException($"No platform adapter for channel {channelCode}.");
}
