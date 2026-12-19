using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using WMS.Web.Services.Auth;

namespace WMS.Web.Controllers;

// Badge + PIN login (2026-12-13). The login page posts the scanned badge (keyboard-wedge
// RFID / barcode reader, or a camera QR scan) here; on a match the user is greeted and asked
// for their PIN. Nothing is signed in until the PIN is right. The pending scan lives in a
// data-protected, 2-minute cookie scoped to /Auth.
public sealed partial class AuthController
{
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Badge(string? workspace, string? badge, string? app, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var r = await _badge.StartAsync(workspace, badge, ip, ct);
        if (!r.Ok)
        {
            ClearBadgeCookie();
            return Json(new
            {
                status = "error",
                code = r.Error,
                message = r.Error switch
                {
                    "rate_limited" => MsgRateLimited,
                    "workspace" => "ไม่พบพื้นที่ทำงานนี้ ตรวจสอบรหัสพื้นที่ทำงานก่อนสแกน",
                    "no_pin" => "บัตรนี้ยังไม่ได้ตั้ง PIN ติดต่อผู้ดูแลระบบ",
                    "locked" => "บัญชีถูกล็อกชั่วคราว เพราะใส่ PIN ผิดหลายครั้ง",
                    _ => "ไม่พบบัตรนี้ในพื้นที่ทำงาน ลองสแกนใหม่ หรือใช้รหัสผ่านแทน",
                },
                lockoutUntil = r.Error == "locked" ? r.User?.LockedUntil?.ToString("o") : null,
            });
        }

        var u = r.User!;
        var payload = $"{r.Workspace!.TenantId:N}|{u.Id:N}|{r.Workspace.Code}|{ResolveApp(app)}";
        Response.Cookies.Append(BadgeCookieName, _badgeProtector.Protect(payload, BadgePinWindow), new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            MaxAge = BadgePinWindow,
            Path = "/Auth",
        });
        var name = u.FullName ?? u.Email;
        return Json(new
        {
            status = "pin",
            name,
            initials = Initials(name),
            employeeCode = u.EmployeeCode,
            pinLength = BadgeLoginService.PinMinLength,
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BadgePin(string? pin, CancellationToken ct)
    {
        if (!TryReadBadgeCookie(out var tenantId, out var userId, out var tenantCode, out var app))
            return Json(new { status = "error", code = "expired", message = "หมดเวลายืนยัน กรุณาสแกนบัตรอีกครั้ง" });

        var r = await _badge.VerifyPinAsync(tenantId, userId, pin,
            HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString(), ct);
        if (!r.Ok)
        {
            if (r.Error is "locked" or "expired") ClearBadgeCookie();
            return Json(new
            {
                status = "error",
                code = r.Error,
                attemptsLeft = r.AttemptsLeft,
                lockoutUntil = r.LockedUntil?.ToString("o"),
                message = r.Error switch
                {
                    "pin" => "PIN ไม่ถูกต้อง",
                    "locked" => "ใส่ PIN ผิดหลายครั้ง บัญชีถูกล็อกชั่วคราว",
                    "rate_limited" => MsgRateLimited,
                    _ => "หมดเวลายืนยัน กรุณาสแกนบัตรอีกครั้ง",
                },
            });
        }

        ClearBadgeCookie();
        var u = r.User!;
        await SignInTenantSessionAsync(u.Id, u.Email, u.FullName, u.MustChangePassword, tenantId, tenantCode,
            workspaceLocked: true); // a badge + PIN proves identity in this company only
        WriteLoginContextCookies(app, new WorkspaceInfo(tenantId, tenantCode, tenantCode));
        return Json(new
        {
            status = "ok",
            redirectUrl = u.MustChangePassword ? "/Account/ChangePassword" : Url.Action(nameof(SelectWarehouse)),
        });
    }

    private bool TryReadBadgeCookie(out Guid tenantId, out Guid userId, out string tenantCode, out string app)
    {
        tenantId = userId = Guid.Empty;
        tenantCode = app = "";
        var raw = Request.Cookies[BadgeCookieName];
        if (string.IsNullOrEmpty(raw)) return false;
        try
        {
            var parts = _badgeProtector.Unprotect(raw).Split('|');
            if (parts.Length != 4 || !Guid.TryParse(parts[0], out tenantId) || !Guid.TryParse(parts[1], out userId))
                return false;
            tenantCode = parts[2];
            app = parts[3];
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false; // expired or tampered
        }
    }

    private void ClearBadgeCookie() =>
        Response.Cookies.Delete(BadgeCookieName, new CookieOptions { Path = "/Auth" });

    // Brand + workspace remembered across visits (not secrets: a tenant code and "wms"/"oms").
    private void WriteLoginContextCookies(string app, WorkspaceInfo? workspace)
    {
        var opts = new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = LongCookie,
            Path = "/",
        };
        Response.Cookies.Append(AppCookieName, app == "oms" ? "oms" : "wms", opts);
        if (workspace is not null) Response.Cookies.Append(WorkspaceCookieName, workspace.Code, opts);
    }

    private void WriteAuthCookie(string name, string value) =>
        Response.Cookies.Append(name, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = PreAuthCookieLifetime,
            Path = "/Auth",
        });

    internal static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        if (name.Contains('@')) return name[..1].ToUpperInvariant();
        return parts.Length == 1
            ? new string(parts[0].Where(IsInitial).Take(2).ToArray()).ToUpperInvariant()
            : (FirstLetter(parts[0]) + FirstLetter(parts[1])).ToUpperInvariant();
        static string FirstLetter(string p) => p.FirstOrDefault(IsInitial) is var c && c != default ? c.ToString() : "";
        // Thai leading vowels (เ แ โ ใ ไ) come before the consonant — skip them.
        static bool IsInitial(char c) => char.IsLetter(c) && (c < '\u0E40' || c > '\u0E44');
    }
}
