using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.External;

// The JSON contract with a customer's own warehouse system (external WMS).
// Same order shape for the pull API and the webhook push. Versioned by URL (/v1).
public static class ExternalWmsContract
{
    public const string KeyPrefix = "oxw_";
    public const string SecretPrefix = "whsec_";
    public const int MaxPageSize = 100;
    public const int MaxStockItems = 5000;

    // Statuses the external system may report, in order.
    public static readonly string[] ReportableStatuses = { "Allocated", "Picking", "Packed", "ReadyToShip", "Shipped", "Delivered" };
    public static readonly string[] CancelResults = { "Stopped", "ReturnedToStock", "Refused", "AlreadyShipped" };

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string NewApiKey() => KeyPrefix + Base64Url(RandomNumberGenerator.GetBytes(30));
    public static string NewWebhookSecret() => SecretPrefix + Base64Url(RandomNumberGenerator.GetBytes(30));

    public static byte[] HashKey(string apiKey) => SHA256.HashData(Encoding.UTF8.GetBytes(apiKey.Trim()));

    public static string Last4(string apiKey) => apiKey.Length <= 4 ? apiKey : apiKey[^4..];

    // X-Oms-Signature: t={unix seconds},v1={hex HMAC-SHA256(secret, "{t}.{body}")}
    public static string Sign(string secret, long unixSeconds, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{unixSeconds}.{body}"));
        return $"t={unixSeconds},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }

    public static ExternalOrderDto ToDto(ExternalOrderRow r) => new(
        r.FulfillmentNumber,
        r.Status,
        new ExternalWarehouseDto(r.ExternalWarehouseCode, r.WarehouseCode),
        r.OwnerCode,
        r.ChannelCode,
        r.OrderNumber,
        Utc(r.OrderedAt),
        r.ShipByDeadline is DateTime sb ? Utc(sb) : null,
        r.DeliveryMethod,
        r.PlatformCarrierName,
        new ExternalCodDto(r.CodAmount, r.Currency),
        new ExternalRecipientDto(r.RecipientName, r.RecipientPhone, r.AddressLine, r.SubDistrict, r.District, r.Province,
            r.PostalCode, r.Country),
        r.BuyerNote,
        r.Lines.Select(l => new ExternalLineDto(l.LineNumber, l.Sku, l.ProductName, l.Uom, l.Quantity)).ToList(),
        r.ExternalAckedAt is DateTime a ? Utc(a) : null,
        r.ExternalReference,
        r.CancelRequestedAt is DateTime c ? Utc(c) : null);

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record ExternalOrderDto(
    string FulfillmentNumber,
    string Status,
    ExternalWarehouseDto Warehouse,
    string Owner,
    string Channel,
    string OrderNumber,
    DateTime OrderedAt,
    DateTime? ShipBy,
    string DeliveryMethod,
    string? PlatformCarrier,
    ExternalCodDto Cod,
    ExternalRecipientDto Recipient,
    string? Note,
    IReadOnlyList<ExternalLineDto> Lines,
    DateTime? AcknowledgedAt,
    string? ExternalReference,
    DateTime? CancelRequestedAt);

public sealed record ExternalWarehouseDto(string Code, string OmsCode);
public sealed record ExternalCodDto(decimal Amount, string Currency);
public sealed record ExternalRecipientDto(
    string? Name, string? Phone, string? Address, string? SubDistrict, string? District, string? Province,
    string? PostalCode, string Country);
public sealed record ExternalLineDto(int LineNumber, string Sku, string Name, string Uom, decimal Quantity);

// Bodies the external system sends.
public sealed record ExternalAckRequest(string? ExternalReference);
public sealed record ExternalStatusRequest(string? Status, string? Carrier, string? TrackingNumber, DateTime? At);
public sealed record ExternalCancelResultRequest(string? Result);
public sealed record ExternalStockRequest(string? Warehouse, bool Full, IReadOnlyList<ExternalStockItemDto>? Items);
public sealed record ExternalStockItemDto(string? Owner, string? Sku, string? Uom, decimal? Available);

// Webhook body: { "id": 123, "type": "order.created", "occurredAt": ..., "order": {...} }
public sealed record ExternalWebhookEvent(long Id, string Type, DateTime OccurredAt, ExternalOrderDto Order);
