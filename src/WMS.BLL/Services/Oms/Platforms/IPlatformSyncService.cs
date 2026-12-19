namespace WMS.BLL.Services.Oms.Platforms;

public enum WebhookOutcome { Accepted, NotConfigured, BadSignature, BadRequest }

public sealed record WebhookResult(WebhookOutcome Outcome, int Stored);

public sealed record SyncRunResult(int TokensRefreshed, int ShopsPolled, int MessagesProcessed, int JobsRun, int JobsFailed);

// The worker side of the connectors: webhook intake, polling, inbox
// processing, token refresh, label / ship-confirm jobs and tracking.
public interface IPlatformSyncService
{
    // Store fast, process later: verifies the signature and writes the inbox. No platform call here.
    Task<WebhookResult> ReceiveWebhookAsync(Guid tenantId, string channelCode, string requestUrl,
        IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct = default);

    // One worker pass for a tenant (run every minute).
    Task<SyncRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);

    // Tracking refresh for parcels on the road (run every 30 minutes).
    Task<int> RunTrackingAsync(Guid tenantId, CancellationToken ct = default);

    // "Sync now" on the shops page.
    Task<int> PollShopNowAsync(Guid tenantId, Guid ownerId, Guid shopId, CancellationToken ct = default);
}
