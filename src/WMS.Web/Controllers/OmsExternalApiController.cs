using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.External;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Services.Oms.Platforms;

namespace WMS.Web.Controllers;

// API for a customer's own warehouse system (external WMS), one base URL per tenant:
//   GET  /api/oms/v1/{tenantCode}/ping
//   GET  /api/oms/v1/{tenantCode}/orders?limit=50                  new parts, not taken yet (oldest first)
//   GET  /api/oms/v1/{tenantCode}/orders/{number}
//   POST /api/oms/v1/{tenantCode}/orders/{number}/ack              { externalReference }
//   POST /api/oms/v1/{tenantCode}/orders/{number}/status           { status, carrier, trackingNumber, at }
//   GET  /api/oms/v1/{tenantCode}/cancel-requests?limit=50
//   POST /api/oms/v1/{tenantCode}/orders/{number}/cancel-result    { result }
//   PUT  /api/oms/v1/{tenantCode}/stock                            { warehouse, full, items: [{ owner, sku, uom, available }] }
// Auth: "Authorization: Bearer oxw_..." (or "X-Api-Key: oxw_..."), the key of one
// connection made under OMS > คลังภายนอก. Anonymous to cookies; the key decides.
// Contract and examples: docs/oms/external-wms-api.md.
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[Route("api/oms/v1/{tenantCode}")]
public sealed class OmsExternalApiController : ControllerBase
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private readonly IExternalWmsApiService _api;
    private readonly IOmsTenantResolver _tenants;

    public OmsExternalApiController(IExternalWmsApiService api, IOmsTenantResolver tenants)
    {
        _api = api;
        _tenants = tenants;
    }

    [HttpGet("ping")]
    public Task<IActionResult> Ping(string tenantCode, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => Task.FromResult(ExternalApiResult.Ok(new { ok = true, connection = c.Name })), ct);

    [HttpGet("orders")]
    public Task<IActionResult> Orders(string tenantCode, [FromQuery] int limit, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.GetNewOrdersAsync(t, c.Id, limit, ct), ct);

    [HttpGet("orders/{number}")]
    public Task<IActionResult> Order(string tenantCode, string number, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.GetOrderAsync(t, c.Id, number, ct), ct);

    [HttpPost("orders/{number}/ack")]
    public Task<IActionResult> Ack(string tenantCode, string number, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ExternalAckRequest? body, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.AckAsync(t, c.Id, number, body, ct), ct);

    [HttpPost("orders/{number}/status")]
    public Task<IActionResult> Status(string tenantCode, string number, [FromBody] ExternalStatusRequest? body, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.SetStatusAsync(t, c.Id, number, body, ct), ct);

    [HttpGet("cancel-requests")]
    public Task<IActionResult> CancelRequests(string tenantCode, [FromQuery] int limit, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.GetCancelRequestsAsync(t, c.Id, limit, ct), ct);

    [HttpPost("orders/{number}/cancel-result")]
    public Task<IActionResult> CancelResult(string tenantCode, string number, [FromBody] ExternalCancelResultRequest? body, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.CancelResultAsync(t, c.Id, number, body, ct), ct);

    [HttpPut("stock")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Stock(string tenantCode, [FromBody] ExternalStockRequest? body, CancellationToken ct) =>
        RunAsync(tenantCode, (t, c) => _api.SaveStockAsync(t, c.Id, body, ct), ct);

    private async Task<IActionResult> RunAsync(
        string tenantCode, Func<Guid, ExternalWmsAuthRow, Task<ExternalApiResult>> work, CancellationToken ct)
    {
        var tenantId = await _tenants.ResolveAsync(tenantCode, ct);
        var conn = tenantId is null ? null : await _api.AuthenticateAsync(tenantId.Value, ApiKey(), ct);
        if (tenantId is null || conn is null)
            return StatusCode(401, new ExternalApiError("unauthorized", "Missing or invalid API key."));
        var result = await work(tenantId.Value, conn);
        return new JsonResult(result.Body, ExternalWmsContract.Json) { StatusCode = result.StatusCode };
    }

    private string? ApiKey()
    {
        var auth = Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth[7..].Trim();
        var key = Request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }
}
