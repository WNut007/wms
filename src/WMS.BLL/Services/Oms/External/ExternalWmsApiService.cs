using Microsoft.Extensions.Logging;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.External;

// What a customer's own warehouse system can do through /api/oms/v1: take new
// parts (pull), acknowledge them, report progress and tracking, answer cancel
// requests and report free stock. Every call is bound to one connection (API
// key) and only sees parts handed to that connection. Each call is logged.
public interface IExternalWmsApiService
{
    Task<ExternalWmsAuthRow?> AuthenticateAsync(Guid tenantId, string? apiKey, CancellationToken ct = default);
    Task<ExternalApiResult> GetNewOrdersAsync(Guid tenantId, Guid connectionId, int limit, CancellationToken ct = default);
    Task<ExternalApiResult> GetCancelRequestsAsync(Guid tenantId, Guid connectionId, int limit, CancellationToken ct = default);
    Task<ExternalApiResult> GetOrderAsync(Guid tenantId, Guid connectionId, string number, CancellationToken ct = default);
    Task<ExternalApiResult> AckAsync(Guid tenantId, Guid connectionId, string number, ExternalAckRequest? body, CancellationToken ct = default);
    Task<ExternalApiResult> SetStatusAsync(Guid tenantId, Guid connectionId, string number, ExternalStatusRequest? body, CancellationToken ct = default);
    Task<ExternalApiResult> CancelResultAsync(Guid tenantId, Guid connectionId, string number, ExternalCancelResultRequest? body, CancellationToken ct = default);
    Task<ExternalApiResult> SaveStockAsync(Guid tenantId, Guid connectionId, ExternalStockRequest? body, CancellationToken ct = default);
}

public sealed record ExternalApiResult(int StatusCode, object Body)
{
    public static ExternalApiResult Ok(object body) => new(200, body);
    public static ExternalApiResult Error(int status, string code, string message) => new(status, new ExternalApiError(code, message));
}

public sealed record ExternalApiError(string Error, string Message);

public sealed class ExternalWmsApiService : IExternalWmsApiService
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOrderCancelService _cancel;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<ExternalWmsApiService> _logger;

    public ExternalWmsApiService(IOmsRepositoryFactory repos, IOrderCancelService cancel, IChannelOrderService orders,
        ILogger<ExternalWmsApiService> logger)
    {
        _repos = repos;
        _cancel = cancel;
        _orders = orders;
        _logger = logger;
    }

    public async Task<ExternalWmsAuthRow?> AuthenticateAsync(Guid tenantId, string? apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || !apiKey.Trim().StartsWith(ExternalWmsContract.KeyPrefix, StringComparison.Ordinal))
            return null;
        var conn = await _repos.ExternalWms(tenantId).FindByKeyHashAsync(ExternalWmsContract.HashKey(apiKey), ct);
        return conn is { IsActive: true } ? conn : null;
    }

    public async Task<ExternalApiResult> GetNewOrdersAsync(Guid tenantId, Guid connectionId, int limit, CancellationToken ct = default)
    {
        var rows = await _repos.ExternalWms(tenantId).GetNewOrdersAsync(connectionId, Page(limit), ct);
        return await LogAsync(tenantId, connectionId, "orders.list", null,
            ExternalApiResult.Ok(new { orders = rows.Select(ExternalWmsContract.ToDto).ToList() }), ct);
    }

    public async Task<ExternalApiResult> GetCancelRequestsAsync(Guid tenantId, Guid connectionId, int limit, CancellationToken ct = default)
    {
        var rows = await _repos.ExternalWms(tenantId).GetCancelRequestsAsync(connectionId, Page(limit), ct);
        return await LogAsync(tenantId, connectionId, "cancel-requests.list", null,
            ExternalApiResult.Ok(new { orders = rows.Select(ExternalWmsContract.ToDto).ToList() }), ct);
    }

    public async Task<ExternalApiResult> GetOrderAsync(Guid tenantId, Guid connectionId, string number, CancellationToken ct = default)
    {
        var repo = _repos.ExternalWms(tenantId);
        var part = await repo.GetPartAsync(connectionId, number, ct);
        if (part is null) return NotFound();
        var row = (await repo.GetOrdersByIdAsync(new[] { part.Id }, ct)).Single();
        return ExternalApiResult.Ok(ExternalWmsContract.ToDto(row));
    }

    public async Task<ExternalApiResult> AckAsync(Guid tenantId, Guid connectionId, string number, ExternalAckRequest? body, CancellationToken ct = default)
    {
        var repo = _repos.ExternalWms(tenantId);
        var part = await repo.GetPartAsync(connectionId, number, ct);
        ExternalApiResult result;
        if (part is null) result = NotFound();
        else if (part.ExternalAckedAt is not null) result = ExternalApiResult.Ok(new { fulfillmentNumber = number, status = part.Status, changed = false });
        else if (part.Status != "Pending")
            result = ExternalApiResult.Error(409, "cancelled", "The order was cancelled before it was taken; do not ship it.");
        else if (await repo.AckAsync(connectionId, part.Id, Clean(body?.ExternalReference), ct))
            result = ExternalApiResult.Ok(new { fulfillmentNumber = number, status = "SentToWms", changed = true });
        else
            result = ExternalApiResult.Error(409, "conflict", "The order changed meanwhile; read it again.");
        return await LogAsync(tenantId, connectionId, "orders.ack", number, result, ct);
    }

    public async Task<ExternalApiResult> SetStatusAsync(Guid tenantId, Guid connectionId, string number, ExternalStatusRequest? body, CancellationToken ct = default)
    {
        var status = Canonical(body?.Status, ExternalWmsContract.ReportableStatuses);
        var result = status is null
            ? ExternalApiResult.Error(400, "invalid_status", "status must be one of: " + string.Join(", ", ExternalWmsContract.ReportableStatuses))
            : await SetStatusCoreAsync(tenantId, connectionId, number, status, body!, ct);
        return await LogAsync(tenantId, connectionId, "orders.status", number, result, ct);
    }

    private async Task<ExternalApiResult> SetStatusCoreAsync(
        Guid tenantId, Guid connectionId, string number, string status, ExternalStatusRequest body, CancellationToken ct)
    {
        var repo = _repos.ExternalWms(tenantId);
        var part = await repo.GetPartAsync(connectionId, number, ct);
        if (part is null) return NotFound();
        if (part.Status is "Cancelled" or "Returned")
            return ExternalApiResult.Error(409, "cancelled", "The order is cancelled.");

        var shipped = status is "Shipped" or "Delivered";
        if (part.Status == "CancelRequested")
        {
            if (part.ExternalAckedAt is null || !shipped)
                return ExternalApiResult.Error(409, "cancel_requested",
                    "A cancel is waiting for your answer: POST .../cancel-result first, or report Shipped if it already left.");
            await _cancel.ApplyExternalResultAsync(tenantId, part.OwnerId, part.Id, "AlreadyShipped", ct);
        }
        else if (part.ExternalAckedAt is null && !await repo.AckAsync(connectionId, part.Id, null, ct))
            return ExternalApiResult.Error(409, "conflict", "The order changed meanwhile; read it again.");

        var changed = await repo.SetStatusAsync(connectionId, part.Id, status, Clean(body.Carrier), Clean(body.TrackingNumber), ToUtc(body.At), ct);
        if (changed || part.Status == "CancelRequested")
        {
            await _repos.Fulfillment(tenantId).SyncFromWmsAsync(ct);
            _orders.InvalidateCounts(tenantId, part.OwnerId);
        }
        return ExternalApiResult.Ok(new { fulfillmentNumber = number, status, changed });
    }

    public async Task<ExternalApiResult> CancelResultAsync(Guid tenantId, Guid connectionId, string number, ExternalCancelResultRequest? body, CancellationToken ct = default)
    {
        var answer = Canonical(body?.Result, ExternalWmsContract.CancelResults);
        ExternalApiResult result;
        var part = answer is null ? null : await _repos.ExternalWms(tenantId).GetPartAsync(connectionId, number, ct);
        if (answer is null)
            result = ExternalApiResult.Error(400, "invalid_result", "result must be one of: " + string.Join(", ", ExternalWmsContract.CancelResults));
        else if (part is null) result = NotFound();
        else if (part.WmsCancelResult == answer) result = ExternalApiResult.Ok(new { fulfillmentNumber = number, result = answer, changed = false });
        else if (part.Status != "CancelRequested" || part.ExternalAckedAt is null)
            result = ExternalApiResult.Error(409, "no_cancel_request", "No cancel is waiting for this order.");
        else
        {
            try
            {
                var progress = await _cancel.ApplyExternalResultAsync(tenantId, part.OwnerId, part.Id, answer, ct);
                _orders.InvalidateCounts(tenantId, part.OwnerId);
                result = ExternalApiResult.Ok(new { fulfillmentNumber = number, result = answer, changed = true, orderStatus = progress.OrderStatus });
            }
            catch (InvalidOperationException ex)
            {
                result = ExternalApiResult.Error(409, "conflict", ex.Message);
            }
        }
        return await LogAsync(tenantId, connectionId, "orders.cancel-result", number, result, ct);
    }

    public async Task<ExternalApiResult> SaveStockAsync(Guid tenantId, Guid connectionId, ExternalStockRequest? body, CancellationToken ct = default)
    {
        ExternalApiResult result;
        if (body is null || string.IsNullOrWhiteSpace(body.Warehouse) || body.Items is null)
            result = ExternalApiResult.Error(400, "invalid_body", "warehouse and items are required.");
        else if (body.Items.Count > ExternalWmsContract.MaxStockItems)
            result = ExternalApiResult.Error(400, "too_many_items", $"Send at most {ExternalWmsContract.MaxStockItems} items per call.");
        else
        {
            try
            {
                var saved = await _repos.ExternalWms(tenantId).SaveStockAsync(connectionId, body.Warehouse.Trim(),
                    body.Items.Select(i => new ExternalStockItem(i.Owner ?? "", i.Sku ?? "", i.Uom, i.Available ?? -1)).ToList(),
                    body.Full, ct);
                result = ExternalApiResult.Ok(new
                {
                    saved = saved.Saved,
                    zeroed = saved.Zeroed,
                    rejected = saved.Rejected.Select(r => new { index = r.Index, reason = r.Reason }).ToList(),
                });
            }
            catch (KeyNotFoundException)
            {
                result = ExternalApiResult.Error(400, "unknown_warehouse", "This warehouse code is not linked to your connection.");
            }
        }
        return await LogAsync(tenantId, connectionId, "stock.put", body?.Warehouse, result, ct);
    }

    private async Task<ExternalApiResult> LogAsync(Guid tenantId, Guid connectionId, string op, string? reference, ExternalApiResult result, CancellationToken ct)
    {
        try
        {
            var message = result.Body is ExternalApiError e ? e.Message : null;
            await _repos.ExternalWms(tenantId).LogCallAsync(connectionId, op, reference, result.StatusCode, message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not log external WMS call {Operation}", op);
        }
        return result;
    }

    private static ExternalApiResult NotFound() =>
        ExternalApiResult.Error(404, "not_found", "No such order for this connection.");

    private static int Page(int limit) => limit <= 0 ? 50 : Math.Min(limit, ExternalWmsContract.MaxPageSize);

    private static string? Canonical(string? value, string[] allowed) =>
        value is null ? null : allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static DateTime? ToUtc(DateTime? d) => d is DateTime x
        ? (x.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(x, DateTimeKind.Utc) : x.ToUniversalTime())
        : null;
}
