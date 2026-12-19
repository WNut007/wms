using WMS.BLL.Services.Oms.Platforms;

namespace WMS.BLL.Services.Oms.Carriers;

// One carrier's API (Flash, Kerry, J&T, Thailand Post ...). Stateless; the tenant's
// own account credentials come in per call, decrypted. A carrier code with no
// registered adapter works "without API": we print our own label and the operator
// keys the tracking number. Errors use PlatformApiException (same retry rules).
public interface ICarrierAdapter
{
    string CarrierCode { get; }
    Task<CarrierBooking> BookAsync(CarrierCredentials credentials, CarrierShipmentRequest request, CancellationToken ct);
    Task<CarrierTracking> GetTrackingAsync(CarrierCredentials credentials, string trackingNumber, CancellationToken ct);
}

// Decrypted account settings: whatever keys the carrier needs, as name → value.
public sealed record CarrierCredentials(IReadOnlyDictionary<string, string> Values)
{
    public string? Get(string key) => Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
}

public sealed record CarrierAddress(string Name, string? Phone, string? AddressLine, string? SubDistrict, string? District,
    string? Province, string? PostalCode);

public sealed record CarrierShipmentRequest(
    string ParcelNumber, string OrderNumber, CarrierAddress Sender, CarrierAddress Recipient,
    decimal? WeightKg, int ItemCount, decimal CodAmount);

// Label null: the carrier gives none, print ours.
public sealed record CarrierBooking(string TrackingNumber, PlatformLabel? Label, decimal? ShippingCost);

// ParcelStatus as in PlatformTracking: null = unchanged, else InTransit / Delivered / Returning / ReturnedToSender / Lost.
public sealed record CarrierTracking(string? ParcelStatus, IReadOnlyList<PlatformTrackingEvent> Events);
