namespace WMS.BLL.Services.Oms.Platforms;

public static class PlatformChannels
{
    public const string Shopee = "SHOPEE";
    public const string Lazada = "LAZADA";
    public const string TikTok = "TIKTOK";
    public static readonly IReadOnlyList<string> All = new[] { Shopee, Lazada, TikTok };
    public static bool IsPlatform(string? code) => code is Shopee or Lazada or TikTok;
}

// Our developer app on one platform, secrets already decrypted. Lives only in
// memory for the length of one call; never logged.
public sealed record PlatformAppConfig(
    Guid ChannelId,
    string ChannelCode,
    string Environment,
    string AppKey,
    string AppSecret,
    string? WebhookSecret,
    string ApiBaseUrl,
    int RateLimitPerMinute,
    string? ServiceId = null);

public sealed record PlatformShopAuth(string ExternalShopId, string AccessToken, string? ShopCipher);

public sealed record PlatformTokenGrant(
    string ExternalShopId,
    string? ShopName,
    string AccessToken,
    string RefreshToken,
    DateTime AccessExpiresAt,
    DateTime? RefreshExpiresAt,
    string? ShopCipher);

public sealed record PlatformOrderRef(string OrderId, DateTime? UpdatedAt);

public sealed record PlatformOrderRefPage(IReadOnlyList<PlatformOrderRef> Orders, string? NextCursor, bool HasMore);

// Platform status folded into what the OMS acts on.
public enum PlatformOrderState { Unpaid, ToShip, Shipped, Delivered, CancelRequested, Cancelled, Returned, Other }

// One platform order in one shape for all three platforms.
public sealed class PlatformOrder
{
    public string OrderId { get; set; } = "";
    public string? OrderNumber { get; set; }
    public string RawStatus { get; set; } = "";
    public PlatformOrderState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? ShipBy { get; set; }
    public bool IsCod { get; set; }
    public string Currency { get; set; } = "THB";
    public decimal ItemsSubtotal { get; set; }
    public decimal ShippingFeeBuyer { get; set; }
    public decimal SellerDiscount { get; set; }
    public decimal PlatformDiscount { get; set; }
    public decimal TotalAmount { get; set; }
    public string? CarrierName { get; set; }
    public string? BuyerNote { get; set; }
    public string? CancelReason { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string? PostalCode { get; set; }
    public string? ExternalBuyerId { get; set; }
    public string? BuyerUsername { get; set; }
    public List<string> PackageIds { get; set; } = new();
    public List<PlatformOrderLine> Lines { get; set; } = new();
    // Non-PII extras kept so nothing a platform sends is lost.
    public Dictionary<string, string?> Extra { get; set; } = new();
}

public sealed class PlatformOrderLine
{
    public string? ExternalLineId { get; set; }
    public string ItemId { get; set; } = "";
    public string VariationId { get; set; } = "";
    public string? SellerSku { get; set; }
    public string ItemName { get; set; } = "";
    public string? VariationName { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal? OriginalPrice { get; set; }
    public decimal LineDiscount { get; set; }
    public decimal PlatformDiscount { get; set; }
    public string? PackageId { get; set; }
    public bool IsGift { get; set; }
}

// MessageType: OrderUpdated / TrackingUpdate / Other.
public sealed record PlatformWebhookEvent(string ExternalShopId, string MessageType, string? ExternalRef, DateTime? Timestamp);

public sealed record PlatformShipment(string PackageId, string? TrackingNumber, string? CarrierName);

public sealed record PlatformLabel(byte[] Content, string ContentType, string FileName);

public sealed record PlatformTrackingEvent(string Code, string? Description, string? Location, DateTime OccurredAt);

// ParcelStatus: null = unchanged, else InTransit / Delivered / Returning / ReturnedToSender / Lost.
public sealed record PlatformTracking(string? TrackingNumber, string? ParcelStatus, IReadOnlyList<PlatformTrackingEvent> Events);

// Summary of one HTTP call for integration.ApiCallLog. No payloads, no tokens.
public sealed record PlatformApiCall(string Endpoint, int? HttpStatus, int DurationMs, string? ErrorCode, string? RequestId);

public enum PlatformFailureKind { Transient, Permanent, Auth }

public sealed class PlatformApiException : Exception
{
    public PlatformApiException(PlatformFailureKind kind, string? errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        ErrorCode = errorCode;
    }

    public PlatformFailureKind Kind { get; }
    public string? ErrorCode { get; }
}

// ---- catalogue + stock ----

// One sellable unit (item + variation) as the platform lists it. VariationId is
// '' for an item without variations, the same key orders use.
public sealed record PlatformListedItem(
    string ItemId,
    string VariationId,
    string? SellerSku,
    string ItemName,
    string? VariationName,
    decimal? Price,
    decimal? Stock,
    string? LocationId);   // platform warehouse / location the stock lives in, when the platform needs it on update

public sealed record PlatformItemPage(IReadOnlyList<PlatformListedItem> Items, string? NextCursor);

public sealed record PlatformStockUpdate(string ItemId, string VariationId, int Quantity, string? LocationId);

public sealed record PlatformStockResult(string ItemId, string VariationId, bool Ok, string? ErrorCode, string? Message);
