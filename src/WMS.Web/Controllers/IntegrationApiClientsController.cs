using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.Integration.Auth;
using WMS.Integration.Data;
using WMS.Integration.Keys;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// ADR-022 phase 1 (mockup 1 + 2): API clients -> pane with Storers & scopes, keys, security, recent calls.
[Authorize]
[Route("Integration/ApiClients")]
[RequirePermission("INTEGRATION.API", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class IntegrationApiClientsController : Controller
{
    private readonly IApiClientRepositoryFactory _clients;
    private readonly IApiKeyStore _keys;
    private readonly IApiKeyService _keySvc;
    private readonly IApiKeyCache _cache;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public IntegrationApiClientsController(IApiClientRepositoryFactory clients, IApiKeyStore keys, IApiKeyService keySvc,
        IApiKeyCache cache, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _clients = clients;
        _keys = keys;
        _keySvc = keySvc;
        _cache = cache;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private string? UserName => _user.FullName ?? _user.Email;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Owners = await _clients.For(TenantId).GetOwnersAsync(ct);
        return View("~/Views/Integration/ApiClients.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? status, int page = 1, int size = 50, CancellationToken ct = default)
    {
        var res = await _clients.For(TenantId).GetPagedAsync(new ApiClientFilter(q, status, page, size), ct);
        var counts = (await _keys.ActiveCountsAsync(TenantId, ct)).ToDictionary(c => c.ApiClientId);
        foreach (var r in res.Items)
            if (counts.TryGetValue(r.Id, out var c)) { r.LiveKeys = c.Live; r.TestKeys = c.Test; }
        return Json(res);
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var c = await _clients.For(TenantId).GetAsync(id, ct);
        return c is null ? NotFound() : Json(c);
    }

    [HttpGet("Keys/{id:guid}")]
    public async Task<IActionResult> Keys(Guid id, CancellationToken ct) =>
        Json((await _keys.ListForClientAsync(TenantId, id, ct)).Select(k => new
        {
            k.Id, k.Environment, k.Name, k.Status, k.ExpiresAt, k.LastUsedAt, k.CreatedAt, k.CreatedByName, k.RevokedAt, k.RevokedByName,
            Masked = ApiKeyCodec.Masked(k.Environment, k.KeyId, k.Last4),
        }));

    [HttpGet("Calls/{id:guid}")]
    public async Task<IActionResult> Calls(Guid id, CancellationToken ct) =>
        Json(await _clients.For(TenantId).RecentCallsAsync(id, 50, ct));

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "integration.PublicApiClients", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("INTEGRATION.API", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] ApiClientEdit body, CancellationToken ct)
    {
        try
        {
            var id = await _clients.For(TenantId).SaveAsync(body, _user.UserId, ct);
            _cache.ForgetClient(id);
            return Json(new { id });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    public sealed record IssueBody(Guid ClientId, string Environment, string? Name, DateTime? ExpiresAt);

    [HttpPost("IssueKey")]
    [RequirePermission("INTEGRATION.API", PermissionAction.Edit)]
    public async Task<IActionResult> IssueKey([FromBody] IssueBody body, CancellationToken ct)
    {
        try
        {
            var k = await _keySvc.IssueAsync(TenantId, body.ClientId, body.Environment, body.Name, body.ExpiresAt, _user.UserId, UserName, ct);
            Response.Headers.CacheControl = "no-store";
            return Json(k);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    public sealed record RevokeBody(Guid ClientId, Guid KeyId);

    [HttpPost("RevokeKey")]
    [RequirePermission("INTEGRATION.API", PermissionAction.Edit)]
    public async Task<IActionResult> RevokeKey([FromBody] RevokeBody body, CancellationToken ct) =>
        await _keySvc.RevokeAsync(TenantId, body.ClientId, body.KeyId, _user.UserId, UserName, ct)
            ? Json(new { ok = true })
            : BadRequest(new { error = "key นี้ถูกเพิกถอนไปแล้ว หรือไม่พบ" });
}
