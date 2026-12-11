using Microsoft.Extensions.Logging;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Platforms;

public sealed class PlatformSyncService : IPlatformSyncService
{
    private const int InboxBatch = 100;
    private const int JobBatch = 50;
    private const int MaxInboxAttempts = 8;
    private const int MaxPagesPerPoll = 50;
    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WindowOverlap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FirstPollLookback = TimeSpan.FromDays(3);
    private static readonly TimeSpan RefreshAhead = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TrackEvery = TimeSpan.FromHours(2);
    private static readonly string[] PlatformJobTypes = { "RequestLabel", "ConfirmShipment" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly PlatformContextFactory _contexts;
    private readonly PlatformOrderIngestor _ingestor;
    private readonly ILabelFileStore _labels;
    private readonly ILogger<PlatformSyncService> _logger;
    private readonly Func<DateTime> _clock;

    public PlatformSyncService(IOmsRepositoryFactory repos, PlatformContextFactory contexts, PlatformOrderIngestor ingestor,
        ILabelFileStore labels, ILogger<PlatformSyncService> logger, Func<DateTime>? clock = null)
    {
        _repos = repos;
        _contexts = contexts;
        _ingestor = ingestor;
        _labels = labels;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    // ---------------- webhook ----------------

    public async Task<WebhookResult> ReceiveWebhookAsync(Guid tenantId, string channelCode, string requestUrl,
        IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct = default)
    {
        if (!PlatformChannels.IsPlatform(channelCode)) return new(WebhookOutcome.BadRequest, 0);
        var ctx = await _contexts.ForChannelAsync(tenantId, channelCode, ct);
        if (ctx is null) return new(WebhookOutcome.NotConfigured, 0);
        var adapter = _contexts.Adapter(channelCode);
        if (!adapter.VerifyWebhook(ctx.App, requestUrl, headers, body)) return new(WebhookOutcome.BadSignature, 0);

        IReadOnlyList<PlatformWebhookEvent> events;
        try { events = adapter.ParseWebhook(body); }
        catch (System.Text.Json.JsonException) { return new(WebhookOutcome.BadRequest, 0); }

        var repo = _repos.Integration(tenantId);
        var stored = 0;
        foreach (var e in events.Where(e => e.MessageType != "Other"))
        {
            var shop = await repo.FindShopByExternalIdAsync(channelCode, e.ExternalShopId, ct);
            var ts = e.Timestamp ?? _clock();
            var id = await repo.InsertInboundAsync(new NewInboundMessage(
                ctx.App.ChannelId, shop?.Id, "Webhook", e.MessageType, e.ExternalRef, e.Timestamp,
                DedupKey(channelCode, e.ExternalShopId, e.MessageType, e.ExternalRef, ts),
                body.Length > 8000 ? body[..8000] : body, ContainsBuyerData: false), ct);
            if (id is not null) stored++;
        }
        return new(WebhookOutcome.Accepted, stored);
    }

    internal static string DedupKey(string channel, string shop, string type, string? reference, DateTime ts)
    {
        var key = $"{channel}:{shop}:{type}:{reference}:{ts:yyyyMMddHHmmss}";
        return key.Length > 250 ? key[..250] : key;
    }

    // ---------------- worker pass ----------------

    public async Task<SyncRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        var repo = _repos.Integration(tenantId);
        var now = _clock();
        await repo.RequeueStuckAsync(now.AddMinutes(-15), ct);
        await repo.RequeueStuckJobsAsync(now.AddMinutes(-15), ct);

        var refreshed = await RefreshTokensAsync(tenantId, ct);

        var polled = 0;
        foreach (var shop in await repo.GetShopsToPollAsync(now - PollEvery, ct))
        {
            try { await PollShopAsync(tenantId, shop, ct); polled++; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Polling failed for shop {ShopId}", shop.Id);
            }
        }

        var processed = await ProcessInboxAsync(tenantId, ct);

        await repo.EnqueueLabelJobsAsync(ct);
        await repo.EnqueueShipConfirmJobsAsync(ct);
        var (run, failed) = await RunJobsAsync(tenantId, ct);
        return new SyncRunResult(refreshed, polled, processed, run, failed);
    }

    public async Task<int> PollShopNowAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default)
    {
        var shop = await _repos.Integration(tenantId).GetPlatformShopAsync(shopId, ct);
        if (shop is null || shop.OwnerId != ownerId) throw new KeyNotFoundException();
        if (shop.Status != "Active") throw new InvalidOperationException("ร้านนี้ไม่ได้เปิดใช้งานอยู่");
        var found = await PollShopAsync(tenantId, shop, ct);
        await ProcessInboxAsync(tenantId, ct);
        return found;
    }

    // ---------------- tokens ----------------

    private async Task<int> RefreshTokensAsync(Guid tenantId, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var count = 0;
        foreach (var shopId in await repo.GetShopsNeedingRefreshAsync(_clock() + RefreshAhead, ct))
        {
            var shop = await repo.GetPlatformShopAsync(shopId, ct);
            var cred = await repo.GetCredentialAsync(shopId, ct);
            if (shop?.ExternalShopId is null || cred?.RefreshTokenEncrypted is not { Length: > 0 } rt) continue;
            if (cred.RefreshTokenExpiresAt is { } rx && rx < _clock())
            {
                await repo.MarkRefreshFailedAsync(shopId, "Refresh token expired; reconnect the shop.", revoked: true, 3, ct);
                continue;
            }
            var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
            if (ctx is null) continue;
            try
            {
                var grant = await _contexts.Adapter(shop.ChannelCode).RefreshAsync(ctx, shop.ExternalShopId,
                    _contexts.UnprotectToken(rt), PlatformContextFactory.ReadExtra(cred.ExtraJson, "shopCipher"), ct);
                await repo.SaveRefreshedTokensAsync(shopId, _contexts.Protect(grant), ct);
                count++;
            }
            catch (PlatformApiException ex)
            {
                await repo.MarkRefreshFailedAsync(shopId, ex.Message, revoked: ex.Kind == PlatformFailureKind.Auth, 3, ct);
                _logger.LogWarning("Token refresh failed for shop {ShopId}: {Kind} {Code}", shopId, ex.Kind, ex.ErrorCode);
            }
            finally
            {
                await PlatformContextFactory.FlushCallsAsync(repo, ctx, shopId, null, ct);
            }
        }
        return count;
    }

    // ---------------- polling ----------------

    // Polling is the safety net under webhooks: each run reads every order
    // updated since the last window (minus an overlap) and queues it in the
    // inbox; dedup keys make repeats harmless.
    private async Task<int> PollShopAsync(Guid tenantId, PlatformShopRow shop, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
        var auth = ctx is null ? null : await _contexts.ShopAuthAsync(tenantId, shop, ct);
        if (ctx is null || auth is null)
        {
            await repo.SaveCursorAsync(shop.Id, "Orders", null, null, null, "Skipped", "App or shop token missing", ct);
            return 0;
        }

        var cursor = await repo.GetCursorAsync(shop.Id, "Orders", ct);
        var to = _clock();
        var from = cursor?.LastWindowTo is { } last ? last - WindowOverlap : to - FirstPollLookback;
        var found = 0;
        try
        {
            string? page = null;
            var complete = false;
            for (var i = 0; i < MaxPagesPerPoll; i++)
            {
                var result = await _contexts.Adapter(shop.ChannelCode).ListOrdersAsync(ctx, auth, from, to, page, ct);
                foreach (var r in result.Orders)
                {
                    var id = await repo.InsertInboundAsync(new NewInboundMessage(
                        ctx.App.ChannelId, shop.Id, "Polling", "OrderUpdated", r.OrderId, r.UpdatedAt,
                        DedupKey(shop.ChannelCode, shop.ExternalShopId!, "OrderUpdated", r.OrderId, r.UpdatedAt ?? to),
                        null, ContainsBuyerData: false), ct);
                    if (id is not null) found++;
                }
                if (!result.HasMore || result.NextCursor is null) { complete = true; break; }
                page = result.NextCursor;
            }
            // An unfinished window is read again next time (not advanced).
            await repo.SaveCursorAsync(shop.Id, "Orders", null, from, complete ? to : cursor?.LastWindowTo, "Ok", null, ct);
            await repo.TouchShopAsync(shop.Id, orderSynced: true, orderReceived: found > 0, ct);
        }
        catch (PlatformApiException ex)
        {
            await repo.SaveCursorAsync(shop.Id, "Orders", null, null, null, "Failed", ex.Message, ct);
            if (ex.Kind == PlatformFailureKind.Auth)
                await repo.MarkRefreshFailedAsync(shop.Id, ex.Message, revoked: false, 3, ct);
        }
        finally
        {
            await PlatformContextFactory.FlushCallsAsync(repo, ctx, shop.Id, null, ct);
        }
        return found;
    }

    // ---------------- inbox ----------------

    private async Task<int> ProcessInboxAsync(Guid tenantId, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var batch = await repo.ClaimInboundAsync(InboxBatch, ct);
        if (batch.Count == 0) return 0;

        var processed = 0;
        foreach (var group in batch.GroupBy(m => m.ShopId))
        {
            if (group.Key is not { } shopId)
            {
                foreach (var m in group) await repo.CompleteInboundAsync(m.Id, "Skipped", "Shop not connected here", ct);
                continue;
            }
            var shop = await repo.GetPlatformShopAsync(shopId, ct);
            if (shop is null || shop.Status is "Disconnected")
            {
                foreach (var m in group) await repo.CompleteInboundAsync(m.Id, "Skipped", "Shop disconnected", ct);
                continue;
            }

            foreach (var m in group.Where(m => m.MessageType != "OrderUpdated"))
                await repo.CompleteInboundAsync(m.Id, "Processed", null, ct);   // tracking pushes: the label / tracking jobs poll for themselves

            var orderMessages = group.Where(m => m.MessageType == "OrderUpdated" && !string.IsNullOrEmpty(m.ExternalRef)).ToList();
            if (orderMessages.Count == 0) continue;
            processed += await ProcessOrdersAsync(tenantId, shop, orderMessages, ct);
        }
        return processed;
    }

    private async Task<int> ProcessOrdersAsync(Guid tenantId, PlatformShopRow shop, IReadOnlyList<InboundMessageRow> messages, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
        var auth = ctx is null ? null : await _contexts.ShopAuthAsync(tenantId, shop, ct);
        if (ctx is null || auth is null)
        {
            foreach (var m in messages) await FailMessageAsync(repo, m, "App or shop token missing", PlatformFailureKind.Auth, ct);
            return 0;
        }

        IReadOnlyList<PlatformOrder> orders;
        try
        {
            orders = await _contexts.Adapter(shop.ChannelCode).GetOrdersAsync(ctx, auth,
                messages.Select(m => m.ExternalRef!).Distinct().ToList(), ct);
        }
        catch (PlatformApiException ex)
        {
            foreach (var m in messages) await FailMessageAsync(repo, m, ex.Message, ex.Kind, ct);
            if (ex.Kind == PlatformFailureKind.Auth) await repo.MarkRefreshFailedAsync(shop.Id, ex.Message, revoked: false, 3, ct);
            return 0;
        }
        finally
        {
            await PlatformContextFactory.FlushCallsAsync(repo, ctx, shop.Id, null, ct);
        }

        var byId = orders.GroupBy(o => o.OrderId).ToDictionary(g => g.Key, g => g.First());
        var done = 0;
        var received = false;
        foreach (var m in messages)
        {
            if (!byId.TryGetValue(m.ExternalRef!, out var po))
            {
                await repo.CompleteInboundAsync(m.Id, "Skipped", "Order not returned by the platform", ct);
                continue;
            }
            try
            {
                var result = await _ingestor.IngestAsync(tenantId, shop, po, m.Id, ct);
                await repo.CompleteInboundAsync(m.Id,
                    result.Outcome is IngestOutcome.Skipped or IngestOutcome.Stale ? "Skipped" : "Processed", result.Note, ct);
                received |= result.Outcome == IngestOutcome.Created;
                done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Ingest failed for {Channel} order {OrderId}", shop.ChannelCode, m.ExternalRef);
                await FailMessageAsync(repo, m, ex.Message, PlatformFailureKind.Transient, ct);
            }
        }
        if (received) await repo.TouchShopAsync(shop.Id, orderSynced: false, orderReceived: true, ct);
        return done;
    }

    private Task FailMessageAsync(IIntegrationRepository repo, InboundMessageRow m, string error, PlatformFailureKind kind, CancellationToken ct)
    {
        DateTime? next = kind == PlatformFailureKind.Permanent || m.AttemptCount >= MaxInboxAttempts
            ? null
            : _clock() + Backoff(m.AttemptCount, kind == PlatformFailureKind.Auth);
        return repo.FailInboundAsync(m.Id, error, next, ct);
    }

    internal static TimeSpan Backoff(int attempt, bool slow) =>
        TimeSpan.FromMinutes(Math.Min(slow ? 60 : 30, Math.Pow(2, Math.Max(0, attempt - 1)) * (slow ? 10 : 1)));

    // ---------------- outbound jobs ----------------

    private async Task<(int Run, int Failed)> RunJobsAsync(Guid tenantId, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var jobs = await repo.ClaimJobsAsync(JobBatch, Environment.MachineName + ":oms-platform", ct, PlatformJobTypes);
        int run = 0, failed = 0;
        foreach (var job in jobs)
        {
            PlatformCallContext? ctx = null;
            try
            {
                ctx = job.JobType switch
                {
                    "RequestLabel" => await RequestLabelAsync(tenantId, job, ct),
                    "ConfirmShipment" => await ConfirmShipmentAsync(tenantId, job, ct),
                    _ => throw new PlatformApiException(PlatformFailureKind.Permanent, "unknown_job", $"Unknown job type {job.JobType}."),
                };
                await repo.CompleteJobAsync(job.Id, ct);
                run++;
            }
            catch (PlatformApiException ex)
            {
                failed++;
                var kind = ex.Kind == PlatformFailureKind.Permanent ? "Permanent" : "Transient";
                DateTime? next = ex.Kind == PlatformFailureKind.Permanent ? null : _clock() + Backoff(job.AttemptCount, ex.Kind == PlatformFailureKind.Auth);
                await repo.FailJobAsync(job.Id, kind, ex.Message, next, ct);
                if (ex.Kind == PlatformFailureKind.Permanent && job.JobType == "RequestLabel" && job.EntityId is { } fo)
                    await MarkLabelFailedAsync(repo, fo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.LogWarning(ex, "Outbound job {JobId} ({JobType}) failed", job.Id, job.JobType);
                await repo.FailJobAsync(job.Id, "Transient", ex.Message, _clock() + Backoff(job.AttemptCount, false), ct);
            }
            finally
            {
                if (ctx is not null) await PlatformContextFactory.FlushCallsAsync(repo, ctx, job.ShopId, job.Id, ct);
            }
        }
        return (run, failed);
    }

    private static async Task MarkLabelFailedAsync(IIntegrationRepository repo, Guid fulfillmentOrderId, CancellationToken ct)
    {
        var lc = await repo.GetLabelContextAsync(fulfillmentOrderId, ct);
        if (lc?.ParcelId is { } p) await repo.SetParcelLabelFailedAsync(p, ct);
    }

    // Books platform logistics, stores the tracking number on a parcel and the label PDF as a document.
    private async Task<PlatformCallContext?> RequestLabelAsync(Guid tenantId, OutboundJobRow job, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var lc = await repo.GetLabelContextAsync(job.EntityId ?? Guid.Empty, ct);
        if (lc is null || lc.FulfillmentStatus is "Cancelled" or "CancelRequested" || lc.LabelStatus == "Ready") return null;

        var shop = await repo.GetPlatformShopAsync(lc.ShopId, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_shop", "Shop not found.");
        if (shop.Status != "Active")
            throw new PlatformApiException(PlatformFailureKind.Auth, "shop_inactive", $"Shop is {shop.Status}.");
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Auth, "no_app", "Platform app not configured.");
        var auth = await _contexts.ShopAuthAsync(tenantId, shop, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Auth, "no_token", "Shop token missing.");
        var adapter = _contexts.Adapter(shop.ChannelCode);

        var packageId = lc.ExternalPackageId ?? lc.LinePackageIds.FirstOrDefault();
        var tracking = lc.TrackingNumber;
        var parcelId = lc.ParcelId;
        if (tracking is null)
        {
            var shipment = await adapter.ArrangeShipmentAsync(ctx, auth, lc.ExternalOrderId, packageId, lc.ExternalLineIds, ct);
            packageId = shipment.PackageId;
            tracking = shipment.TrackingNumber;
            parcelId = await repo.UpsertPlatformParcelAsync(lc.FulfillmentOrderId, shipment.PackageId, tracking,
                shipment.CarrierName ?? lc.PlatformCarrierName, lc.CodAmount, ct);
            if (tracking is null)
                throw new PlatformApiException(PlatformFailureKind.Transient, "no_tracking", "Waiting for the platform tracking number.");
        }

        var label = await adapter.GetLabelAsync(ctx, auth, lc.ExternalOrderId, packageId ?? lc.ExternalOrderId, tracking, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Transient, "label_pending", "Label is still being generated.");
        var fileId = await _labels.SaveAsync(tenantId, parcelId!.Value, label, ct);
        await repo.SetParcelLabelAsync(parcelId.Value, fileId, ct);
        return ctx;
    }

    private async Task<PlatformCallContext?> ConfirmShipmentAsync(Guid tenantId, OutboundJobRow job, CancellationToken ct)
    {
        var repo = _repos.Integration(tenantId);
        var parcel = await repo.GetParcelAsync(job.EntityId ?? Guid.Empty, ct);
        if (parcel is null || parcel.Status is not ("Created" or "LabelReady")) return null;
        var shop = await repo.GetPlatformShopAsync(parcel.ShopId, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Permanent, "no_shop", "Shop not found.");
        var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Auth, "no_app", "Platform app not configured.");
        var auth = await _contexts.ShopAuthAsync(tenantId, shop, ct)
            ?? throw new PlatformApiException(PlatformFailureKind.Auth, "no_token", "Shop token missing.");
        await _contexts.Adapter(shop.ChannelCode).ConfirmShipmentAsync(ctx, auth, parcel.ExternalOrderId,
            parcel.ExternalPackageId ?? parcel.ExternalOrderId, ct);
        await repo.MarkParcelHandedOverAsync(parcel.Id, ct);
        return ctx;
    }

    // ---------------- tracking ----------------

    public async Task<int> RunTrackingAsync(Guid tenantId, CancellationToken ct = default)
    {
        var repo = _repos.Integration(tenantId);
        var parcels = await repo.GetParcelsToTrackAsync(_clock() - TrackEvery, 200, ct);
        var updated = 0;
        foreach (var shopGroup in parcels.GroupBy(p => p.ShopId))
        {
            var shop = await repo.GetPlatformShopAsync(shopGroup.Key, ct);
            if (shop is null) continue;
            var ctx = await _contexts.ForChannelAsync(tenantId, shop.ChannelCode, ct);
            var auth = ctx is null ? null : await _contexts.ShopAuthAsync(tenantId, shop, ct);
            if (ctx is null || auth is null) continue;
            try
            {
                foreach (var p in shopGroup)
                {
                    try
                    {
                        var t = await _contexts.Adapter(shop.ChannelCode).GetTrackingAsync(ctx, auth, p.ExternalOrderId,
                            p.ExternalPackageId ?? p.ExternalOrderId, ct);
                        await repo.AddTrackingEventsAsync(p.Id,
                            t.Events.Select(e => new TrackingEventRow(e.Code, e.Description, e.Location, e.OccurredAt)).ToList(), ct);
                        await repo.SetParcelTrackingAsync(p.Id, t.TrackingNumber, t.ParcelStatus, ct);
                        updated++;
                    }
                    catch (PlatformApiException ex) when (ex.Kind != PlatformFailureKind.Auth)
                    {
                        await repo.SetParcelTrackingAsync(p.Id, null, null, ct);   // try again next cycle
                    }
                }
            }
            catch (PlatformApiException ex)
            {
                await repo.MarkRefreshFailedAsync(shop.Id, ex.Message, revoked: false, 3, ct);
            }
            finally
            {
                await PlatformContextFactory.FlushCallsAsync(repo, ctx, shop.Id, null, ct);
            }
        }
        return updated;
    }
}
