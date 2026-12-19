using System.Text.Json;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.External;

// Pushes queued events (order.created, order.cancel_requested) to the webhook of
// a customer's own warehouse system. Signed with the connection's secret; a
// failed delivery is retried with back-off (1, 2, 4 ... 60 minutes) and given up
// after MaxAttempts; a person can queue it again from the settings page. Pulling
// /orders works with or without the webhook, so a lost push never loses an order.
public interface IExternalWmsPushService
{
    Task<int> PushDueAsync(Guid tenantId, CancellationToken ct = default);
}

// Sends one HTTP POST (Web implements it with a client that refuses private addresses).
public interface IExternalWmsWebhookSender
{
    Task<WebhookSendResult> SendAsync(string url, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct = default);
}

public sealed record WebhookSendResult(bool Ok, int? StatusCode, string? Error);

public sealed class ExternalWmsPushService : IExternalWmsPushService
{
    public const int MaxAttempts = 15;
    private const int Batch = 50;

    private readonly IOmsRepositoryFactory _repos;
    private readonly IExternalWmsWebhookSender _sender;
    private readonly ISecretProtector _secrets;
    private readonly ILogger<ExternalWmsPushService> _logger;

    public ExternalWmsPushService(IOmsRepositoryFactory repos, IExternalWmsWebhookSender sender, ISecretProtector secrets,
        ILogger<ExternalWmsPushService> logger)
    {
        _repos = repos;
        _sender = sender;
        _secrets = secrets;
        _logger = logger;
    }

    public static TimeSpan Backoff(int attemptsSoFar) =>
        TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Max(0, attemptsSoFar))));

    public async Task<int> PushDueAsync(Guid tenantId, CancellationToken ct = default)
    {
        var repo = _repos.ExternalWms(tenantId);
        var due = await repo.GetDueOutboxAsync(Batch, ct);
        if (due.Count == 0) return 0;
        var orders = (await repo.GetOrdersByIdAsync(due.Select(d => d.FulfillmentOrderId).Distinct().ToList(), ct))
            .ToDictionary(o => o.Id);

        var sent = 0;
        foreach (var item in due)
        {
            if (!orders.TryGetValue(item.FulfillmentOrderId, out var order) || item.WebhookUrl is null)
                continue;
            WebhookSendResult result;
            try
            {
                var body = JsonSerializer.Serialize(
                    new ExternalWebhookEvent(item.Id, item.EventType, DateTime.SpecifyKind(item.CreatedAt, DateTimeKind.Utc),
                        ExternalWmsContract.ToDto(order)),
                    ExternalWmsContract.Json);
                var headers = new Dictionary<string, string>
                {
                    ["X-Oms-Event"] = item.EventType,
                    ["X-Oms-Delivery"] = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                if (item.WebhookSecretEnc is { Length: > 0 } enc)
                    headers["X-Oms-Signature"] = ExternalWmsContract.Sign(
                        _secrets.Unprotect(enc), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), body);
                result = await _sender.SendAsync(item.WebhookUrl, headers, body, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new WebhookSendResult(false, null, ex.Message);
            }

            if (result.Ok)
            {
                await repo.MarkOutboxSentAsync(item.Id, ct);
                sent++;
                continue;
            }
            var error = result.StatusCode is int code ? $"HTTP {code}" + (result.Error is null ? "" : $": {result.Error}") : result.Error ?? "failed";
            var attempts = item.Attempts + 1;
            DateTime? next = attempts >= MaxAttempts ? null : DateTime.UtcNow.Add(Backoff(item.Attempts));
            await repo.MarkOutboxFailedAsync(item.Id, error, next, ct);
            _logger.LogInformation("External WMS webhook {Event} for {Fulfillment} failed ({Error}); attempt {Attempt}",
                item.EventType, item.FulfillmentNumber, error, attempts);
        }
        return sent;
    }
}
