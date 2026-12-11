using System.Text.Json;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Carriers;

public sealed record CarrierRunResult(int Queued, int Booked, int Failed, int Tracked, int Synced);

public interface ICarrierShippingService
{
    // Every minute: queue carrier bookings for orders WMS accepted, book them, follow WMS shipping, track.
    Task<CarrierRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);
    bool HasApi(string carrierCode);
}

// Off-platform orders sent by carrier. Once WMS has the sales order a parcel is booked
// with the account the selection rules pick; COD parcels get a CodCollections row.
// Carriers without an adapter: the parcel is ready at once with our own printable label
// and the operator keys the tracking number and the delivery result.
public sealed class CarrierShippingService : ICarrierShippingService
{
    private const int JobBatch = 50;
    private static readonly string[] JobTypes = { "RequestCarrierLabel" };
    private static readonly TimeSpan TrackEvery = TimeSpan.FromHours(2);

    private readonly IOmsRepositoryFactory _repos;
    private readonly IReadOnlyDictionary<string, ICarrierAdapter> _adapters;
    private readonly ISecretProtector _secrets;
    private readonly ILabelFileStore _labels;
    private readonly ILogger<CarrierShippingService> _logger;
    private readonly Func<DateTime> _clock;

    public CarrierShippingService(IOmsRepositoryFactory repos, IEnumerable<ICarrierAdapter> adapters, ISecretProtector secrets,
        ILabelFileStore labels, ILogger<CarrierShippingService> logger, Func<DateTime>? clock = null)
    {
        _repos = repos;
        _adapters = adapters.ToDictionary(a => a.CarrierCode, StringComparer.OrdinalIgnoreCase);
        _secrets = secrets;
        _labels = labels;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public bool HasApi(string carrierCode) => _adapters.ContainsKey(carrierCode);

    public async Task<CarrierRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        var ship = _repos.Shipping(tenantId);
        var queued = await ship.EnqueueCarrierLabelJobsAsync(ct);
        var (booked, failed) = await RunJobsAsync(tenantId, ct);
        var tracked = await TrackAsync(tenantId, ct);
        var synced = await ship.SyncCarrierParcelsAsync(ct);
        return new CarrierRunResult(queued, booked, failed, tracked, synced);
    }

    private async Task<(int Booked, int Failed)> RunJobsAsync(Guid tenantId, CancellationToken ct)
    {
        var jobs = _repos.Integration(tenantId);
        var claimed = await jobs.ClaimJobsAsync(JobBatch, Environment.MachineName + ":oms-carrier", ct, JobTypes);
        int booked = 0, failed = 0;
        foreach (var job in claimed)
        {
            try
            {
                await BookAsync(tenantId, job.EntityId ?? Guid.Empty, ct);
                await jobs.CompleteJobAsync(job.Id, ct);
                booked++;
            }
            catch (PlatformApiException ex)
            {
                failed++;
                // Auth = no usable account yet (or bad keys): retry slowly until someone sets it up.
                DateTime? next = ex.Kind == PlatformFailureKind.Permanent ? null
                    : _clock() + PlatformSyncService.Backoff(job.AttemptCount, ex.Kind == PlatformFailureKind.Auth);
                await jobs.FailJobAsync(job.Id, ex.Kind == PlatformFailureKind.Permanent ? "Permanent" : "Transient", ex.Message, next, ct);
                if (ex.Kind == PlatformFailureKind.Permanent && job.EntityId is { } fo)
                    await _repos.Shipping(tenantId).SetCarrierParcelFailedAsync(fo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.LogWarning(ex, "Carrier job {JobId} failed", job.Id);
                await jobs.FailJobAsync(job.Id, "Transient", ex.Message, _clock() + PlatformSyncService.Backoff(job.AttemptCount, false), ct);
            }
        }
        return (booked, failed);
    }

    internal async Task BookAsync(Guid tenantId, Guid fulfillmentOrderId, CancellationToken ct)
    {
        var ship = _repos.Shipping(tenantId);
        var lc = await ship.GetLabelContextAsync(fulfillmentOrderId, ct);
        if (lc is null || lc.FulfillmentStatus is "Cancelled" or "CancelRequested") return;

        Guid accountId;
        if (lc.ParcelId is null)
        {
            var account = CarrierSelector.Pick(
                new CarrierSelector.Parcel(lc.OwnerId, lc.Province, lc.PostalCode, lc.WeightKg, lc.CodAmount > 0),
                await ship.GetRulesAsync(lc.OwnerId, ct), await ship.GetSelectableAccountsAsync(lc.OwnerId, ct))
                ?? throw new PlatformApiException(PlatformFailureKind.Auth, "no_carrier_account",
                    lc.CodAmount > 0 ? "No active carrier account with COD for this order." : "No active carrier account for this order.");
            lc.ParcelId = await ship.CreateCarrierParcelAsync(new CarrierParcelCreate(
                lc.FulfillmentOrderId, account.Id, account.CarrierId, account.CarrierName, lc.CodAmount,
                lc.CodAmount > 0 ? account.CodRemitTo : null, lc.WeightKg), ct);
            accountId = account.Id;
        }
        else
        {
            if (lc.TrackingNumber is not null) return;   // already booked
            accountId = lc.CarrierAccountId ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_account", "Parcel has no carrier account.");
        }

        var secret = await ship.GetAccountSecretAsync(accountId, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_account", "Carrier account not found.");
        if (!_adapters.TryGetValue(secret.CarrierCode, out var adapter))
        {
            // No API: ready now, our own label, tracking keyed by the operator.
            await ship.SetCarrierParcelBookedAsync(lc.ParcelId.Value, null, null, null, ct);
            return;
        }

        var booking = await adapter.BookAsync(Credentials(secret), new CarrierShipmentRequest(
            lc.FulfillmentNumber, lc.ExternalOrderNumber,
            new CarrierAddress(lc.WarehouseName ?? "", null, lc.WarehouseAddress, null, null, null, null),
            new CarrierAddress(lc.RecipientName, lc.RecipientPhone, lc.AddressLine, lc.SubDistrict, lc.District, lc.Province, lc.PostalCode),
            lc.WeightKg, Math.Max(1, lc.ItemCount), lc.CodAmount), ct);
        Guid? fileId = booking.Label is { } label ? await _labels.SaveAsync(tenantId, lc.ParcelId.Value, label, ct) : null;
        await ship.SetCarrierParcelBookedAsync(lc.ParcelId.Value, booking.TrackingNumber, booking.ShippingCost, fileId, ct);
    }

    private async Task<int> TrackAsync(Guid tenantId, CancellationToken ct)
    {
        var ship = _repos.Shipping(tenantId);
        var integration = _repos.Integration(tenantId);
        var updated = 0;
        foreach (var group in (await ship.GetCarrierParcelsToTrackAsync(_clock() - TrackEvery, 200, ct)).GroupBy(p => p.CarrierAccountId))
        {
            var secret = await ship.GetAccountSecretAsync(group.Key, ct);
            if (secret is null || !_adapters.TryGetValue(secret.CarrierCode, out var adapter)) continue;
            var creds = Credentials(secret);
            foreach (var p in group)
            {
                try
                {
                    var t = await adapter.GetTrackingAsync(creds, p.TrackingNumber, ct);
                    await integration.AddTrackingEventsAsync(p.Id,
                        t.Events.Select(e => new TrackingEventRow(e.Code, e.Description, e.Location, e.OccurredAt)).ToList(), ct);
                    await integration.SetParcelTrackingAsync(p.Id, null, t.ParcelStatus, ct);
                    updated++;
                }
                catch (PlatformApiException ex)
                {
                    _logger.LogInformation("Tracking {Tracking} failed: {Message}", p.TrackingNumber, ex.Message);
                    await integration.SetParcelTrackingAsync(p.Id, null, null, ct);   // try again next cycle
                    if (ex.Kind == PlatformFailureKind.Auth) break;
                }
            }
        }
        return updated;
    }

    private CarrierCredentials Credentials(CarrierAccountSecret s)
    {
        if (s.CredentialsEncrypted is null) return new CarrierCredentials(new Dictionary<string, string>());
        try
        {
            var json = _secrets.Unprotect(s.CredentialsEncrypted);
            return new CarrierCredentials(JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new());
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            throw new PlatformApiException(PlatformFailureKind.Auth, "bad_credentials", "Carrier account keys cannot be read; enter them again.");
        }
    }
}
