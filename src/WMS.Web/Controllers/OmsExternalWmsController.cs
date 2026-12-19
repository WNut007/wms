using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Oms.External;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Connections to a customer's own warehouse system (external WMS), tenant-wide:
//   GET  /Oms/ExternalWms               list + API base URL
//   GET  /Oms/ExternalWms/New           form;  POST /Oms/ExternalWms/New
//   GET  /Oms/ExternalWms/{id}          form + recent calls + webhook deliveries;  POST saves
//   POST /Oms/ExternalWms/{id}/RotateKey, /{id}/Requeue/{outboxId}
// The API key and webhook secret are shown once (TempData) and never again.
[Authorize]
[Route("Oms/ExternalWms")]
[RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.View)]
public sealed class OmsExternalWmsController : Controller
{
    private const string SecretsKey = "ExternalWmsSecrets";
    private readonly IExternalWmsSettingsService _settings;
    private readonly IOmsRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;
    private readonly IConfiguration _config;

    public OmsExternalWmsController(IExternalWmsSettingsService settings, IOmsRepositoryFactory repos, ITenantContext tenant,
        ICurrentUser user, IPermissionService perms, IConfiguration config)
    {
        _settings = settings;
        _repos = repos;
        _tenant = tenant;
        _user = user;
        _perms = perms;
        _config = config;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["OmsNav"] = "external";
        var tenantId = _tenant.RequireTenantId();
        return View(new OmsExternalWmsListViewModel
        {
            Connections = await _settings.GetConnectionsAsync(tenantId, ct),
            CanEdit = await CanEditAsync(ct),
            ApiBaseUrl = await ApiBaseUrlAsync(ct),
        });
    }

    [HttpGet("New")]
    [RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.Edit)]
    public async Task<IActionResult> New(CancellationToken ct) => View("Edit", await EditModelAsync(null, null, ct));

    [HttpPost("New")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.Edit)]
    public async Task<IActionResult> Create(string? name, string? webhookUrl, [FromForm] Guid[] warehouseIds, CancellationToken ct)
    {
        var input = Input(name, webhookUrl, warehouseIds);
        try
        {
            var s = await _settings.CreateAsync(_tenant.RequireTenantId(), input, _user.UserId, ct);
            TempData[SecretsKey] = JsonSerializer.Serialize(new OmsExternalWmsSecretsView(s.ApiKey, s.WebhookSecret));
            return RedirectToAction(nameof(Edit), new { id = s.Id });
        }
        catch (ArgumentException ex)
        {
            return View("Edit", await EditModelAsync(null, ex.Message, ct, input));
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var vm = await EditModelAsync(id, null, ct);
        if (vm.Connection is null) return NotFound();
        if (TempData[SecretsKey] is string json)
            ViewData["Secrets"] = JsonSerializer.Deserialize<OmsExternalWmsSecretsView>(json);
        if (TempData["ExternalWmsMessage"] is string msg) ViewData["Message"] = msg;
        return View(vm);
    }

    [HttpPost("{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.Edit)]
    public async Task<IActionResult> Save(Guid id, int version, string? name, string? webhookUrl, bool isActive, bool newSecret,
        [FromForm] Guid[] warehouseIds, CancellationToken ct)
    {
        var input = Input(name, webhookUrl, warehouseIds);
        try
        {
            var s = await _settings.UpdateAsync(_tenant.RequireTenantId(), id, version, input, isActive, newSecret, _user.UserId, ct);
            if (s.WebhookSecret is not null)
                TempData[SecretsKey] = JsonSerializer.Serialize(new OmsExternalWmsSecretsView(null, s.WebhookSecret));
            TempData["ExternalWmsMessage"] = "บันทึกแล้ว";
            return RedirectToAction(nameof(Edit), new { id });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            var vm = await EditModelAsync(id, ex.Message, ct, input);
            return vm.Connection is null ? NotFound() : View("Edit", vm);
        }
    }

    [HttpPost("{id:guid}/RotateKey")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.Edit)]
    public async Task<IActionResult> RotateKey(Guid id, CancellationToken ct)
    {
        try
        {
            var key = await _settings.RotateApiKeyAsync(_tenant.RequireTenantId(), id, _user.UserId, ct);
            TempData[SecretsKey] = JsonSerializer.Serialize(new OmsExternalWmsSecretsView(key, null));
            TempData["ExternalWmsMessage"] = "ออก API key ใหม่แล้ว key เดิมใช้ไม่ได้อีก";
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost("{id:guid}/Requeue/{outboxId:long}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.EXTERNAL_WMS", PermissionAction.Edit)]
    public async Task<IActionResult> Requeue(Guid id, long outboxId, CancellationToken ct)
    {
        TempData["ExternalWmsMessage"] = await _settings.RequeueAsync(_tenant.RequireTenantId(), id, outboxId, ct)
            ? "จะส่ง webhook นี้ใหม่ภายใน 1 นาที" : "ส่งไปแล้ว หรือไม่พบรายการนี้";
        return RedirectToAction(nameof(Edit), new { id });
    }

    private ExternalWmsInput Input(string? name, string? webhookUrl, Guid[] warehouseIds) =>
        new(name, webhookUrl, warehouseIds.Distinct()
            .Select(w => new ExternalWarehouseInput(w, Request.Form[$"code_{w:N}"].ToString()))
            .ToList());

    private async Task<OmsExternalWmsEditViewModel> EditModelAsync(Guid? id, string? error, CancellationToken ct, ExternalWmsInput? posted = null)
    {
        ViewData["OmsNav"] = "external";
        var tenantId = _tenant.RequireTenantId();
        var conn = id is Guid i ? await _settings.GetConnectionAsync(tenantId, i, ct) : null;
        var repo = _repos.ExternalWms(tenantId);
        var codes = posted is not null
            ? posted.Warehouses.ToDictionary(w => w.WarehouseId, w => w.ExternalCode)
            : conn?.Warehouses.ToDictionary(w => w.WarehouseId, w => w.ExternalCode) ?? new Dictionary<Guid, string>();
        return new OmsExternalWmsEditViewModel
        {
            Connection = conn,
            Warehouses = await _settings.GetWarehouseOptionsAsync(tenantId, ct),
            Calls = conn is null ? Array.Empty<ExternalWmsCallRow>() : await repo.GetRecentCallsAsync(conn.Id, 20, ct),
            Outbox = conn is null ? Array.Empty<ExternalOutboxRow>() : await repo.GetRecentOutboxAsync(conn.Id, 20, ct),
            CanEdit = await CanEditAsync(ct),
            ApiBaseUrl = await ApiBaseUrlAsync(ct),
            Error = error,
            Name = posted?.Name ?? conn?.Name,
            WebhookUrl = posted is not null ? posted.WebhookUrl : conn?.WebhookUrl,
            Codes = codes,
        };
    }

    private async Task<bool> CanEditAsync(CancellationToken ct) =>
        _user.UserId is { } uid
        && await _perms.HasPermissionAsync(uid, _tenant.RequireTenantId(), "OMS.EXTERNAL_WMS", PermissionAction.Edit, ct);

    // https://host/api/oms/v1/{tenantCode}; behind a proxy set Oms:PublicBaseUrl.
    private Task<string> ApiBaseUrlAsync(CancellationToken ct)
    {
        _ = ct;
        var code = User.FindFirst(WmsClaimTypes.TenantCode)?.Value;
        if (string.IsNullOrEmpty(code)) code = "{tenantCode}";
        var baseUrl = _config["Oms:PublicBaseUrl"];
        var root = string.IsNullOrWhiteSpace(baseUrl) ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}" : baseUrl.TrimEnd('/');
        return Task.FromResult($"{root}/api/oms/v1/{code.ToLowerInvariant()}");
    }
}
