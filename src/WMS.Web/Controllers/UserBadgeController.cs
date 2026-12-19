using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.Web.Filters;
using WMS.Web.Services.Auth;

namespace WMS.Web.Controllers;

// Admin side of the badge + PIN login: set a user's employee code, badge code and PIN from
// Users → Detail. Same permission as editing the user. Messages reuse the Users TempData keys.
[Authorize]
[RequirePermission("SECURITY.USERS", PermissionAction.Edit)]
[Route("Users")]
public sealed class UserBadgeController : Controller
{
    private readonly BadgeLoginService _badge;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _currentUser;

    public UserBadgeController(BadgeLoginService badge, ITenantContext tenant, ICurrentUser currentUser)
    {
        _badge = badge;
        _tenant = tenant;
        _currentUser = currentUser;
    }

    [HttpPost("Badge/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Codes(Guid id, string? employeeCode, string? badgeCode, CancellationToken ct)
    {
        try
        {
            await _badge.SetCodesAsync(_tenant.RequireTenantId(), id, employeeCode, badgeCode, _currentUser.UserId,
                Ip, Ua, ct);
            TempData["UserMessage"] = "บันทึกรหัสพนักงานและรหัสบัตรแล้ว";
        }
        catch (ArgumentException ex)
        {
            TempData["UserError"] = ex.Message;
        }
        return Redirect($"/Users/Detail/{id}");
    }

    [HttpPost("Pin/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Pin(Guid id, string? pin, string? confirmPin, bool clear, CancellationToken ct)
    {
        try
        {
            if (!clear && pin != confirmPin) throw new ArgumentException("PIN ทั้งสองช่องไม่ตรงกัน");
            if (!clear && string.IsNullOrEmpty(pin)) throw new ArgumentException("กรุณาใส่ PIN");
            await _badge.SetPinAsync(_tenant.RequireTenantId(), id, clear ? null : pin, _currentUser.UserId, Ip, Ua, ct);
            TempData["UserMessage"] = clear ? "ลบ PIN แล้ว ผู้ใช้นี้สแกนบัตรเข้าระบบไม่ได้จนกว่าจะตั้ง PIN ใหม่" : "ตั้ง PIN แล้ว";
        }
        catch (ArgumentException ex)
        {
            TempData["UserError"] = ex.Message;
        }
        return Redirect($"/Users/Detail/{id}");
    }

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();
    private string Ua => Request.Headers.UserAgent.ToString();
}
