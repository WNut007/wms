using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Platforms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.Web.Filters;
using WMS.Web.Services.Oms.Platforms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Each tenant (3PL / brand) brings its own developer app per platform. This page
// stores the keys (encrypted) and shows the redirect and push URLs to register
// in the platform's console. ADMIN only (OMS.PLATFORM_APPS).
//   GET  /Oms/Apps
//   POST /Oms/Apps/Save
[Authorize]
[Route("Oms/Apps")]
[RequirePermission("OMS.PLATFORM_APPS", PermissionAction.View)]
public sealed class OmsPlatformAppsController : Controller
{
    private readonly IPlatformConnectService _connect;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IConfiguration _config;

    public OmsPlatformAppsController(IPlatformConnectService connect, ITenantContext tenant, ICurrentUser user, IConfiguration config)
    {
        _connect = connect;
        _tenant = tenant;
        _user = user;
        _config = config;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["OmsNav"] = "shops";
        return View("~/Views/OmsShops/Apps.cshtml", await BuildAsync(ct));
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.PLATFORM_APPS", PermissionAction.Edit)]
    public async Task<IActionResult> Save(OmsPlatformAppForm form, CancellationToken ct)
    {
        try
        {
            await _connect.SaveAppAsync(_tenant.RequireTenantId(), form.ToInput(), _user.UserId, ct);
            TempData["OmsShopMessage"] = $"บันทึก key ของ {form.ChannelCode} แล้ว";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            TempData["OmsShopError"] = e.Message;
            TempData["OmsAppOpen"] = form.ChannelCode;
        }
        return RedirectToAction(nameof(Index));
    }

    private async Task<OmsPlatformAppsViewModel> BuildAsync(CancellationToken ct)
    {
        var tenantCode = User.FindFirst(WmsClaimTypes.TenantCode)?.Value ?? "";
        var apps = await _connect.GetAppsAsync(_tenant.RequireTenantId(), ct);
        return new OmsPlatformAppsViewModel
        {
            Apps = apps,
            CallbackUrls = apps.ToDictionary(a => a.ChannelCode, a => OmsPlatformUrls.Callback(Request, _config, a.ChannelCode)),
            WebhookUrls = apps.ToDictionary(a => a.ChannelCode, a => OmsPlatformUrls.Webhook(Request, _config, a.ChannelCode, tenantCode)),
        };
    }
}
