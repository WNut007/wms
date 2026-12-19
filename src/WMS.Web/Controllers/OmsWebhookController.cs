using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Platforms;
using WMS.Web.Services.Oms.Platforms;

namespace WMS.Web.Controllers;

// Marketplace push endpoint, one URL per tenant and platform:
//   POST /hooks/oms/{channel}/{tenantCode}     channel = shopee | lazada | tiktok
// Anonymous: the platform signs the body with the tenant's own app secret and
// the service checks that before anything is stored. Store fast, process later:
// this only writes the inbox and returns 200; the minutely job does the work.
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[Route("hooks/oms")]
public sealed class OmsWebhookController : Controller
{
    private const int MaxBodyBytes = 1024 * 1024;
    private readonly IPlatformSyncService _sync;
    private readonly IOmsTenantResolver _tenants;
    private readonly IConfiguration _config;
    private readonly ILogger<OmsWebhookController> _logger;

    public OmsWebhookController(IPlatformSyncService sync, IOmsTenantResolver tenants, IConfiguration config,
        ILogger<OmsWebhookController> logger)
    {
        _sync = sync;
        _tenants = tenants;
        _config = config;
        _logger = logger;
    }

    // Some consoles "test" the URL with a GET before saving it.
    [HttpGet("{channel}/{tenantCode}")]
    public IActionResult Ping() => Ok("ok");

    [HttpPost("{channel}/{tenantCode}")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(string channel, string tenantCode, CancellationToken ct)
    {
        var code = channel.ToUpperInvariant();
        if (!PlatformChannels.IsPlatform(code)) return NotFound();
        var tenantId = await _tenants.ResolveAsync(tenantCode, ct);
        if (tenantId is null) return NotFound();

        string body;
        using (var reader = new StreamReader(Request.Body, System.Text.Encoding.UTF8))
            body = await reader.ReadToEndAsync(ct);

        var headers = Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var result = await _sync.ReceiveWebhookAsync(tenantId.Value, code, PublicUrl(), headers, body, ct);
        switch (result.Outcome)
        {
            case WebhookOutcome.Accepted:
                return Ok(new { code = 0, message = "success" });
            case WebhookOutcome.BadSignature:
                _logger.LogWarning("OMS webhook bad signature: {Channel} tenant {TenantCode}", code, tenantCode);
                return Unauthorized();
            case WebhookOutcome.NotConfigured:
                return NotFound();
            default:
                return BadRequest();
        }
    }

    // Shopee signs the URL it posts to, so it must be exactly the one registered
    // in its console. Behind a proxy set Oms:PublicBaseUrl (e.g. https://wms.example.com).
    private string PublicUrl()
    {
        var baseUrl = _config["Oms:PublicBaseUrl"];
        return string.IsNullOrWhiteSpace(baseUrl)
            ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Request.Path}"
            : baseUrl.TrimEnd('/') + Request.Path;
    }
}
