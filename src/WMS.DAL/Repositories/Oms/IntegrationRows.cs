namespace WMS.DAL.Repositories.Oms;

// integration.* rows for the platform connectors. Classes so Dapper binds by name.

public sealed class PlatformAppRow
{
    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string Environment { get; set; } = "";
    public string AppKey { get; set; } = "";
    public byte[] AppSecretEncrypted { get; set; } = Array.Empty<byte>();
    public byte[]? WebhookSecretEncrypted { get; set; }
    public string ApiBaseUrl { get; set; } = "";
    public int RateLimitPerMinutePerShop { get; set; }
    public bool IsActive { get; set; }
    public string? ExtraJson { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed record PlatformAppSave(
    string ChannelCode,
    string Environment,
    string AppKey,
    byte[]? AppSecretEncrypted,        // null = keep the stored one
    byte[]? WebhookSecretEncrypted,    // null = keep
    bool ClearWebhookSecret,
    string ApiBaseUrl,
    int RateLimitPerMinutePerShop,
    string? ExtraJson);

public sealed class PlatformShopRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string OwnerName { get; set; } = "";
    public Guid ChannelId { get; set; }
    public string ChannelCode { get; set; } = "";
    public string ChannelName { get; set; } = "";
    public string ShopCode { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string? ExternalShopId { get; set; }
    public string Status { get; set; } = "";
    public bool OrderSyncEnabled { get; set; }
    public DateTime? LastOrderSyncAt { get; set; }
    public DateTime? LastOrderReceivedAt { get; set; }
    public string? CredentialStatus { get; set; }
    public DateTime? AccessTokenExpiresAt { get; set; }
    public DateTime? RefreshTokenExpiresAt { get; set; }
    public string? LastRefreshError { get; set; }
    public string? LastSyncError { get; set; }
    public int PendingMessages { get; set; }
    public int FailedJobs { get; set; }
    public int Version { get; set; }
}

public sealed class ShopCredentialRow
{
    public Guid ShopId { get; set; }
    public byte[]? AccessTokenEncrypted { get; set; }
    public byte[]? RefreshTokenEncrypted { get; set; }
    public DateTime? AccessTokenExpiresAt { get; set; }
    public DateTime? RefreshTokenExpiresAt { get; set; }
    public string Status { get; set; } = "";
    public int RefreshFailCount { get; set; }
    public string? ExtraJson { get; set; }
}

public sealed record ShopTokens(
    byte[] AccessTokenEncrypted,
    byte[] RefreshTokenEncrypted,
    DateTime AccessTokenExpiresAt,
    DateTime? RefreshTokenExpiresAt,
    string? ExtraJson);

public sealed record NewInboundMessage(
    Guid ChannelId,
    Guid? ShopId,
    string Source,
    string MessageType,
    string? ExternalRef,
    DateTime? PlatformTimestamp,
    string DedupKey,
    string? Payload,
    bool ContainsBuyerData);

public sealed class InboundMessageRow
{
    public long Id { get; set; }
    public Guid ChannelId { get; set; }
    public Guid? ShopId { get; set; }
    public string Source { get; set; } = "";
    public string MessageType { get; set; } = "";
    public string? ExternalRef { get; set; }
    public DateTime? PlatformTimestamp { get; set; }
    public string? Payload { get; set; }
    public int AttemptCount { get; set; }
}

public sealed class SyncCursorRow
{
    public Guid ShopId { get; set; }
    public string Resource { get; set; } = "";
    public string? CursorValue { get; set; }
    public DateTime? LastWindowFrom { get; set; }
    public DateTime? LastWindowTo { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastRunStatus { get; set; }
}

public sealed record NewOutboundJob(
    Guid? ShopId,
    string JobType,
    string? EntityType,
    Guid? EntityId,
    string IdempotencyKey,
    string? Payload,
    int Priority = 100);

public sealed class OutboundJobRow
{
    public long Id { get; set; }
    public Guid? ShopId { get; set; }
    public string JobType { get; set; } = "";
    public string? EntityType { get; set; }
    public Guid? EntityId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string? Payload { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; }
}

public sealed record ApiCallLogEntry(
    Guid? ChannelId,
    Guid? ShopId,
    string Direction,
    string Endpoint,
    int? HttpStatus,
    int? DurationMs,
    string? ErrorCode,
    string? RequestId,
    long? OutboundJobId);

// ---- platform order ingest ----

public sealed class PlatformItemLink
{
    public Guid ItemId { get; set; }
    public int Version { get; set; }
    public string MappingStatus { get; set; } = "";
    public Guid? MappingId { get; set; }
    public string? SellerSku { get; set; }
}

public sealed record PlatformItemUpsert(
    string ExternalItemId,
    string ExternalVariationId,
    string? SellerSku,
    string ItemName,
    string? VariationName,
    decimal? LivePrice);

public sealed class ExistingPlatformOrder
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string Status { get; set; } = "";
    public int Version { get; set; }
    public DateTime? PlatformUpdatedAt { get; set; }
    public string? ExternalStatus { get; set; }
}

public sealed record NewPlatformOrderLine(
    int LineNumber,
    string? ExternalLineId,
    Guid ChannelItemId,
    string ExternalItemId,
    string ExternalVariationId,
    string? SellerSku,
    string ItemName,
    decimal Quantity,
    decimal UnitPrice,
    decimal LineDiscount,
    decimal PlatformDiscount,
    decimal? OriginalPrice,
    Guid? SkuMappingId,
    bool IsGift,
    string? ExternalPackageId);

public sealed class NewPlatformOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public Guid ShopId { get; set; }
    public Guid ChannelId { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public string Status { get; set; } = "Received";
    public string ExternalStatus { get; set; } = "";
    public DateTime PlatformUpdatedAt { get; set; }
    public DateTime OrderedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string PaymentMethod { get; set; } = "Prepaid";
    public decimal CodAmount { get; set; }
    public string Currency { get; set; } = "THB";
    public decimal ItemsSubtotal { get; set; }
    public decimal ShippingFeeBuyer { get; set; }
    public decimal SellerDiscount { get; set; }
    public decimal PlatformDiscount { get; set; }
    public decimal TotalAmount { get; set; }
    public string? PlatformCarrierName { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? PostalCode { get; set; }
    public Guid? SubDistrictId { get; set; }
    public Guid? DistrictId { get; set; }
    public Guid? ProvinceId { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string AddressQuality { get; set; } = "Raw";
    public bool IsBuyerDataMasked { get; set; }
    public DateTime? BuyerDataPurgeAfter { get; set; }
    public string? BuyerNote { get; set; }
    public string? ExternalBuyerId { get; set; }
    public string? BuyerUsername { get; set; }
    public long? SourceInboundMessageId { get; set; }
    public string? PlatformDataJson { get; set; }
}

// ---- labels / parcels / tracking ----

public sealed class LabelJobContext
{
    public Guid FulfillmentOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string FulfillmentStatus { get; set; } = "";
    public Guid ChannelOrderId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ShopId { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? PlatformCarrierName { get; set; }
    public decimal CodAmount { get; set; }
    public Guid? ParcelId { get; set; }
    public string? ExternalPackageId { get; set; }
    public string? TrackingNumber { get; set; }
    public string? LabelStatus { get; set; }
    public Guid? LabelFileId { get; set; }
    public List<string> LinePackageIds { get; set; } = new();
    public List<string> ExternalLineIds { get; set; } = new();
}

public sealed class ParcelRow
{
    public Guid Id { get; set; }
    public string ParcelNumber { get; set; } = "";
    public Guid FulfillmentOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public Guid ShopId { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalPackageId { get; set; }
    public string? TrackingNumber { get; set; }
    public string? CarrierNameText { get; set; }
    public string LabelStatus { get; set; } = "";
    public string LabelSource { get; set; } = "";
    public Guid? LabelFileId { get; set; }
    public string Status { get; set; } = "";
    public DateTime? HandedOverAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public string? LastEvent { get; set; }
    public DateTime? LastEventAt { get; set; }
}

public sealed record TrackingEventRow(string EventCode, string? Description, string? Location, DateTime OccurredAt);
