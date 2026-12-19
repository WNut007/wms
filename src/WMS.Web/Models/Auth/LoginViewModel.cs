using System.ComponentModel.DataAnnotations;

namespace WMS.Web.Models.Auth;

public class LoginViewModel
{
    // Email, or an employee code when Workspace is filled in (shared login, 2026-12-13).
    // Still named Email so existing posts / scripts keep binding.
    [Required(ErrorMessage = "กรุณาใส่อีเมลหรือรหัสพนักงาน")]
    [StringLength(254)]
    [Display(Name = "อีเมล หรือรหัสพนักงาน")]
    public string Email { get; set; } = "";

    // Workspace (tenant) code. Optional with an email (blank = old tenant picker); required with
    // an employee code. Remembered in a cookie for the next visit.
    [StringLength(50)]
    public string? Workspace { get; set; }

    // "wms" or "oms": which product's login page this is. Drives branding and, for tenants that
    // own both, where the login lands.
    public string App { get; set; } = "wms";

    [Required(ErrorMessage = "กรุณาใส่รหัสผ่าน")]
    [DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = "";

    // Set by [HttpGet] when the user is bounced from a protected page.
    // Round-tripped through a hidden field so a successful login can
    // resume the original navigation. Sanitised at use-site (IsLocalUrl)
    // to block open-redirect attempts.
    public string? ReturnUrl { get; set; }

    // Phase 25 — when true, the session cookie is issued with
    // IsPersistent + 30-day ExpiresUtc. False → cookie expires on browser
    // close (Session lifetime). Default false so the secure path is the
    // path of least resistance.
    [Display(Name = "Remember me on this device")]
    public bool RememberMe { get; set; }
}
