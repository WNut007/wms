using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Platforms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.Services.Oms.Platforms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Marketplace shops of the Owner picked in the top bar.
//   GET  /Oms/Shops                       page: connect buttons + shop list
//   GET  /Oms/Shops/List                  grid partial (htmx)
//   GET  /Oms/Shops/Connect/{channel}     → platform authorize page (state signed, 15 min)
//   GET  /Oms/Shops/Callback/{channel}    platform returns here with the code
//   POST /Oms/Shops/Pause|Resume|Disconnect|SyncNow/{id}
//   GET  /Oms/Shops/Label/{parcelId}      platform label PDF
[Authorize]
[Route("Oms/Shops")]
[RequirePermission("OMS.SHOPS", PermissionAction.View)]
public sealed class OmsShopsController : Controller
{
    private const string StatePurpose = "WMS.Oms.ShopConnectState.v1";
    private readonly IPlatformConnectService _connect;
    private readonly IPlatformSyncService _sync;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly ITimeLimitedDataProtector _state;
    private readonly OmsLabelFileStore _labels;
    private readonly IConfiguration _config;
    private readonly ILogger<OmsShopsController> _logger;

    public OmsShopsController(IPlatformConnectService connect, IPlatformSyncService sync, IOmsRepositoryFactory repos,
        IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user, IDataProtectionProvider dp,
        OmsLabelFileStore labels, IConfiguration config, ILogger<OmsShopsController> logger)
    {
        _connect = connect;
        _sync = sync;
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _state = dp.CreateProtector(StatePurpose).ToTimeLimitedDataProtector();
        _labels = labels;
        _config = config;
        _logger = logger;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "shops";
        return View(await BuildAsync(owner, ct));
    }

    [HttpGet("List")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NoContent() : PartialView("_Grid", await BuildAsync(owner, ct));
    }

    [HttpGet("Connect/{channel}")]
    [RequirePermission("OMS.SHOPS", PermissionAction.Add)]
    public async Task<IActionResult> Connect(string channel, CancellationToken ct)
    {
        var code = channel.ToUpperInvariant();
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null || !PlatformChannels.IsPlatform(code)) return NotFound();
        var tenantId = _tenant.RequireTenantId();
        var state = _state.Protect($"{tenantId:N}|{owner.Id:N}|{code}|{_user.UserId:N}", TimeSpan.FromMinutes(15));
        try
        {
            var url = await _connect.BuildConnectUrlAsync(tenantId, code, CallbackUrl(code), state, ct);
            return Redirect(url);
        }
        catch (InvalidOperationException e)
        {
            TempData["OmsShopError"] = e.Message;
            return RedirectToAction(nameof(Index));
        }
    }

    [HttpGet("Callback/{channel}")]
    [RequirePermission("OMS.SHOPS", PermissionAction.Add)]
    public async Task<IActionResult> Callback(string channel, CancellationToken ct)
    {
        var code = channel.ToUpperInvariant();
        var query = Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var tenantId = _tenant.RequireTenantId();
        if (!TryReadState(query.GetValueOrDefault("state"), tenantId, code, out var ownerId))
        {
            TempData["OmsShopError"] = "ลิงก์เชื่อมต่อหมดอายุหรือไม่ถูกต้อง ลองกดเชื่อมต่อใหม่";
            return RedirectToAction(nameof(Index));
        }
        try
        {
            await _connect.CompleteConnectAsync(tenantId, ownerId, code, query, _user.UserId, ct);
            TempData["OmsShopMessage"] = "เชื่อมต่อร้านแล้ว ระบบจะดึงออเดอร์ 3 วันล่าสุดภายในไม่กี่นาที";
        }
        catch (Exception e) when (e is PlatformApiException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning("OMS shop connect failed for {Channel}: {Message}", code, e.Message);
            TempData["OmsShopError"] = "เชื่อมต่อร้านไม่สำเร็จ: " + e.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("Pause/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SHOPS", PermissionAction.Edit)]
    public Task<IActionResult> Pause(Guid id, CancellationToken ct) =>
        ChangeAsync(async (t, o) => { await _connect.SetPausedAsync(t, o, id, true, _user.UserId, ct); return "พักการดึงออเดอร์ของร้านนี้แล้ว"; }, ct);

    [HttpPost("Resume/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SHOPS", PermissionAction.Edit)]
    public Task<IActionResult> Resume(Guid id, CancellationToken ct) =>
        ChangeAsync(async (t, o) => { await _connect.SetPausedAsync(t, o, id, false, _user.UserId, ct); return "เริ่มดึงออเดอร์ต่อแล้ว"; }, ct);

    [HttpPost("Disconnect/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SHOPS", PermissionAction.Edit)]
    public Task<IActionResult> Disconnect(Guid id, CancellationToken ct) =>
        ChangeAsync(async (t, o) => { await _connect.DisconnectAsync(t, o, id, _user.UserId, ct); return "ยกเลิกการเชื่อมต่อและลบสิทธิ์ของร้านแล้ว"; }, ct);

    [HttpPost("SyncNow/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.SHOPS", PermissionAction.Edit)]
    public Task<IActionResult> SyncNow(Guid id, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var n = await _sync.PollShopNowAsync(t, o, id, ct);
            return n == 0 ? "ดึงแล้ว ไม่มีออเดอร์ใหม่" : $"ดึงแล้ว {n:N0} ออเดอร์ (กำลังบันทึกเข้าระบบ)";
        }, ct);

    [HttpGet("Label/{id:guid}")]
    [RequirePermission("OMS.ORDERS", PermissionAction.View)]
    public async Task<IActionResult> Label(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var tenantId = _tenant.RequireTenantId();
        var parcel = await _repos.Integration(tenantId).GetParcelForOwnerAsync(owner.Id, id, ct);
        if (parcel?.LabelFileId is not { } fileId) return NotFound();
        var file = await _labels.OpenAsync(tenantId, fileId, _user.UserId, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        if (file is null) return NotFound();
        return File(file.Value.Stream, file.Value.File.ContentType, file.Value.File.FileName);
    }

    private async Task<IActionResult> ChangeAsync(Func<Guid, Guid, Task<string>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        try
        {
            Toast(await action(_tenant.RequireTenantId(), owner.Id));
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception e) when (e is InvalidOperationException or PlatformApiException)
        {
            Toast(e.Message);
        }
        return NoContent();
    }

    private bool TryReadState(string? state, Guid tenantId, string code, out Guid ownerId)
    {
        ownerId = Guid.Empty;
        if (string.IsNullOrEmpty(state)) return false;
        try
        {
            var parts = _state.Unprotect(state).Split('|');
            return parts.Length == 4
                && Guid.TryParse(parts[0], out var t) && t == tenantId
                && Guid.TryParse(parts[1], out ownerId)
                && parts[2] == code
                && Guid.TryParse(parts[3], out var u) && u == _user.UserId;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private string CallbackUrl(string code) => OmsPlatformUrls.Callback(Request, _config, code);

    private void Toast(string message) =>
        Response.Headers["HX-Trigger"] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["omsChanged"] = true,
            ["omsToast"] = message,
        });

    private async Task<OmsShopsViewModel> BuildAsync(DAL.Common.LookupItem owner, CancellationToken ct)
    {
        var tenantId = _tenant.RequireTenantId();
        return new OmsShopsViewModel
        {
            Owner = owner,
            Apps = await _connect.GetAppsAsync(tenantId, ct),
            Shops = await _connect.GetShopsAsync(tenantId, owner.Id, ct),
        };
    }
}
