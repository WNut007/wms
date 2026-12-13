using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Security;
using WMS.Web.Models.Auth;
using WMS.Web.Services.Auth;

namespace WMS.Web.Controllers;

// 3-step login flow (ADR-008):
//
//   Step 1 — POST /Auth/Login          → AuthenticateAsync
//                                       → set wms.preauth cookie
//                                       → 302 /Auth/SelectTenant
//   Step 2 — GET  /Auth/SelectTenant   → smart-skip if 1 tenant,
//                                         else render picker
//             POST /Auth/SelectTenant  → SignInAsync with TenantId claim
//                                       → 302 /Auth/SelectWarehouse
//   Step 3 — /Auth/SelectWarehouse     → A6 (stub here for now)
public sealed partial class AuthController : BaseController
{
    private const string PreAuthCookieName = "wms.preauth";
    private const string RememberMeCookieName = "wms.rememberme";
    private static readonly TimeSpan PreAuthCookieLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PersistentCookieLifetime = TimeSpan.FromDays(30);

    private readonly IAuthService _auth;
    private readonly IUserTenantMapRepository _userTenantMapRepo;
    private readonly IUserRepositoryFactory _userRepoFactory;
    private readonly IWarehouseRepositoryFactory _warehouseRepoFactory;
    private readonly BadgeLoginService _badge;
    private readonly ITenantModuleReader _modules;
    private readonly ITimeLimitedDataProtector _badgeProtector;

    // Shared login (2026-12-13): one page for WMS and OMS, branded by URL (/oms/login,
    // oms.* host or ?app=oms → OMS). The brand also decides where a tenant with BOTH
    // products lands; OMS-only / WMS-only tenants always land in the product they own.
    internal const string AppCookieName = "wms.app";              // last brand used (Logout goes back to it)
    private const string WorkspaceCookieName = "wms.ws";          // remembered workspace code
    private const string TenantPickCookieName = "wms.tpick";      // workspace chosen at Step 1 → skips the tenant picker
    private const string BadgeCookieName = "wms.badge";           // badge scanned, waiting for the PIN
    private static readonly TimeSpan BadgePinWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LongCookie = TimeSpan.FromDays(180);

    public AuthController(
        IAuthService auth,
        IUserTenantMapRepository userTenantMapRepo,
        IUserRepositoryFactory userRepoFactory,
        IWarehouseRepositoryFactory warehouseRepoFactory,
        BadgeLoginService badge,
        ITenantModuleReader modules,
        IDataProtectionProvider dataProtection)
    {
        _auth = auth;
        _userTenantMapRepo = userTenantMapRepo;
        _userRepoFactory = userRepoFactory;
        _warehouseRepoFactory = warehouseRepoFactory;
        _badge = badge;
        _modules = modules;
        _badgeProtector = dataProtection.CreateProtector("WMS.Auth.BadgeLogin.v1").ToTimeLimitedDataProtector();
    }

    [HttpGet]
    public IActionResult Login(string? returnUrl = null, string? app = null) =>
        View(BuildLoginModel(ResolveApp(app), returnUrl));

    [HttpGet("/oms/login")]
    public IActionResult OmsLogin(string? returnUrl = null) =>
        View(nameof(Login), BuildLoginModel("oms", returnUrl));

    private LoginViewModel BuildLoginModel(string app, string? returnUrl) => new()
    {
        App = app,
        ReturnUrl = returnUrl,
        Workspace = Request.Cookies[WorkspaceCookieName] ?? "",
    };

    // "oms" when asked for (?app=oms, the hidden field) or when served from an oms.* host.
    private string ResolveApp(string? app)
    {
        if (string.Equals(app, "oms", StringComparison.OrdinalIgnoreCase)) return "oms";
        if (string.Equals(app, "wms", StringComparison.OrdinalIgnoreCase)) return "wms";
        return Request.Host.Host.StartsWith("oms.", StringComparison.OrdinalIgnoreCase) ? "oms" : "wms";
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken ct)
    {
        var wantsJson = RequestWantsJson();

        if (!ModelState.IsValid)
        {
            if (wantsJson)
            {
                // Surface the first field error so the JS validator can
                // map it to the right input. Fall through to a generic
                // message if ModelState only has form-level errors.
                var firstError = ModelState
                    .Where(kv => kv.Value!.Errors.Count > 0)
                    .Select(kv => new
                    {
                        field = kv.Key,
                        message = kv.Value!.Errors[0].ErrorMessage
                    })
                    .FirstOrDefault();
                return Json(new
                {
                    status = "format_invalid",
                    message = firstError?.message ?? "Please correct the form errors.",
                    field = firstError?.field
                });
            }
            return View(model);
        }

        model.App = ResolveApp(model.App);
        var identifier = model.Email.Trim();
        WorkspaceInfo? workspace = null;
        if (BadgeLoginService.Clean(model.Workspace) is { } wsCode)
        {
            workspace = await _badge.FindWorkspaceAsync(wsCode, ct);
            if (workspace is null)
                return FieldFailure(model, wantsJson, nameof(model.Workspace), "ไม่พบพื้นที่ทำงานนี้ ตรวจสอบรหัสอีกครั้ง");
        }

        // Employee code instead of an email → needs the workspace to know which tenant DB to look in.
        var email = identifier;
        if (!identifier.Contains('@'))
        {
            if (workspace is null)
                return FieldFailure(model, wantsJson, nameof(model.Workspace), "ใส่รหัสพื้นที่ทำงานเมื่อเข้าด้วยรหัสพนักงาน");
            email = await _badge.EmailForEmployeeCodeAsync(workspace.TenantId, identifier, ct) ?? "";
        }
        // Workspace given → the account must belong to it. Unknown code / wrong workspace get the
        // same generic answer as a wrong password (no account enumeration).
        if (email.Length == 0 || (workspace is not null
            && !(await _userTenantMapRepo.GetByEmailAsync(email, ct)).Any(t => t.TenantId == workspace.TenantId)))
        {
            return await GenericFailureAsync(model, wantsJson, email, ct);
        }

        var result = await _auth.AuthenticateAsync(
            email,
            model.Password,
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers.UserAgent.ToString(),
            ct);

        if (!result.Success)
        {
            // Phase 25 — RateLimited gets a distinct message so the
            // operator knows to back off. UnknownEmail vs InvalidPassword
            // still share a message to avoid email-enumeration leaks.
            // AccountLocked-equivalent failures arrive as InvalidPassword
            // (VerifyPasswordAsync returns null for both) — the audit
            // log differentiates them, but the operator-facing message
            // should not.
            if (wantsJson)
            {
                return await BuildFailureJsonAsync(email, result.FailureReason, ct);
            }

            ModelState.AddModelError(string.Empty,
                result.FailureReason == "RateLimited"
                    ? MsgRateLimited
                    : MsgInvalid);
            return View(model);
        }

        WritePreAuthCookie(result.PreAuthToken!);
        WriteLoginContextCookies(model.App, workspace);
        if (workspace is not null) WriteAuthCookie(TenantPickCookieName, workspace.TenantId.ToString());
        // Phase 25 — stash Remember Me intent in a parallel cookie so it
        // survives the 3-step flow. Read + cleared at SignInAsync time.
        if (model.RememberMe) WriteRememberMeCookie();

        // P0 #4 — user must change their password before continuing.
        // Token is flagged (RequiresPasswordChange=true). Redirect to the
        // in-flow change-password step on the same _AuthLayout shell;
        // session cookie is NOT issued yet, so no sidebar leakage.
        if (result.RequiresPasswordChange)
        {
            if (wantsJson)
            {
                return Json(new
                {
                    status = "must_change",
                    redirectUrl = Url.Action(nameof(ChangePassword))
                });
            }
            return RedirectToAction(nameof(ChangePassword));
        }

        if (wantsJson)
        {
            return Json(new
            {
                status = "ok",
                redirectUrl = Url.Action(nameof(SelectTenant))
            });
        }
        return RedirectToAction(nameof(SelectTenant));
    }

    // TD-116 — content negotiation. The shared auth-login.js (T7)
    // submits via fetch with Accept: application/json + X-Requested-With:
    // XMLHttpRequest so the controller knows to return a structured
    // body instead of an HTML view. Browsers without JS get the
    // server-rendered fallback.
    private bool RequestWantsJson() =>
        Request.Headers["X-Requested-With"].ToString() == "XMLHttpRequest"
        || (Request.Headers["Accept"].ToString()?.Contains("application/json") ?? false);

    private const string MsgInvalid = "อีเมล/รหัสพนักงาน หรือรหัสผ่านไม่ถูกต้อง";
    private const string MsgRateLimited = "ลองเข้าระบบบ่อยเกินไป กรุณารอสักครู่แล้วลองใหม่";

    private IActionResult FieldFailure(LoginViewModel model, bool wantsJson, string field, string message)
    {
        if (wantsJson) return Json(new { status = "format_invalid", field, message });
        ModelState.AddModelError(field, message);
        return View(model);
    }

    // Unknown employee code / account outside the given workspace. Still counts against the
    // per-IP throttle (AuthenticateAsync never ran) and answers like a wrong password.
    private async Task<IActionResult> GenericFailureAsync(LoginViewModel model, bool wantsJson, string email, CancellationToken ct)
    {
        var limiter = HttpContext.RequestServices.GetRequiredService<ILoginRateLimiter>();
        var allowed = limiter.TryRegisterAttempt(HttpContext.Connection.RemoteIpAddress?.ToString());
        if (wantsJson)
            return allowed
                ? Json(new { status = "auth_failed", message = MsgInvalid })
                : await BuildFailureJsonAsync(email, "RateLimited", ct);
        ModelState.AddModelError(string.Empty, allowed ? MsgInvalid : MsgRateLimited);
        return View(model);
    }

    // TD-116 — builds the JSON failure body for the AJAX login path.
    // Reads the failed user's current FailedLoginAttempts + LockedUntil
    // from the user repo so the frontend can render attempts-remaining
    // or a live lockout countdown. Best-effort: if the user can't be
    // resolved (UnknownEmail / cross-tenant lookup race), returns a
    // generic auth_failed with no counters.
    private async Task<IActionResult> BuildFailureJsonAsync(
        string email, string? failureReason, CancellationToken ct)
    {
        if (failureReason == "RateLimited")
        {
            return Json(new
            {
                status = "rate_limited",
                message = MsgRateLimited
            });
        }

        // Try to resolve the user so we can report attempts + lockout.
        // UnknownEmail short-circuits here (GetByEmailAsync goes via
        // UserTenantMap which already returned 0 rows).
        var tenants = await _userTenantMapRepo.GetByEmailAsync(email, ct);
        if (tenants.Count == 0)
        {
            // Email enumeration defence — same generic message even
            // though we know it's UnknownEmail.
            return Json(new
            {
                status = "auth_failed",
                message = MsgInvalid
            });
        }

        var user = await _userRepoFactory.For(tenants[0].TenantId)
            .GetByEmailAsync(email, ct);

        // Account currently locked (regardless of whether THIS attempt
        // tripped the lockout or it was already locked).
        if (user is not null
            && user.LockedUntil is not null
            && user.LockedUntil > DateTime.UtcNow)
        {
            return Json(new
            {
                status = "locked",
                message = "บัญชีถูกล็อกชั่วคราว เพราะใส่รหัสผิดหลายครั้ง",
                lockoutUntil = user.LockedUntil.Value.ToString("o")
            });
        }

        var attemptsRemaining = user is null
            ? (int?)null
            : Math.Max(0, AuthService.LockoutThreshold - user.FailedLoginAttempts);

        return Json(new
        {
            status = "auth_failed",
            message = MsgInvalid,
            attemptsRemaining
        });
    }

    // P0 #4 — in-flow forced password change step. Renders inside
    // _AuthLayout (no sidebar / nav chrome). Cookie issuance is deferred
    // until the password is changed, so unlike the legacy redirect-to-
    // /Account/ChangePassword path the user cannot navigate elsewhere.
    [HttpGet]
    public async Task<IActionResult> ChangePassword(CancellationToken ct)
    {
        var (_, preAuth) = await ResolvePreAuthAsync(ct);
        if (preAuth is null)
            return RedirectToAction(nameof(Login));

        // Wrong-token-type guard: this endpoint only accepts forced-change
        // tokens. A regular preauth token (from a user without
        // MustChangePassword) means someone hit the URL directly mid-flow;
        // bounce them to the normal next step.
        if (!preAuth.RequiresPasswordChange)
            return RedirectToAction(nameof(SelectTenant));

        return View(new ForcedPasswordChangeViewModel { UserEmail = preAuth.UserEmail });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(
        ForcedPasswordChangeViewModel model,
        CancellationToken ct)
    {
        var (oldToken, preAuth) = await ResolvePreAuthAsync(ct);
        if (preAuth is null)
            return RedirectToAction(nameof(Login));

        if (!preAuth.RequiresPasswordChange)
            return RedirectToAction(nameof(SelectTenant));

        // Carry email forward so the re-render after a validation error
        // still shows the "set a new password for {email}" line.
        model.UserEmail = preAuth.UserEmail;

        if (!ModelState.IsValid)
            return View(model);

        var result = await _auth.ApplyForcedPasswordChangeAsync(
            oldToken!, model.NewPassword,
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers.UserAgent.ToString(),
            ct);

        if (!result.Success)
        {
            // FailureReason is either a stable token ("InvalidToken",
            // "WrongTokenType", "UserNotFound") or a PasswordPolicy
            // message. Map the stable tokens to user-facing copy; pass
            // the policy message through verbatim.
            var msg = result.FailureReason switch
            {
                "InvalidToken" or "WrongTokenType" =>
                    "Your session expired. Please sign in again.",
                "UserNotFound" =>
                    "Your account is no longer available. Please contact your administrator.",
                _ => result.FailureReason ?? "Password could not be changed.",
            };

            if (result.FailureReason is "InvalidToken" or "WrongTokenType" or "UserNotFound")
            {
                // No useful state to re-render against — bounce to Login.
                ClearPreAuthCookie();
                TempData["LoginNotice"] = msg;
                return RedirectToAction(nameof(Login));
            }

            // Policy violation — keep the user on the form to fix it.
            ModelState.AddModelError(nameof(model.NewPassword), msg);
            return View(model);
        }

        // Success — swap the cookie to the new token (flag=false) and
        // re-enter the normal Step 2 chain. SelectTenant will smart-skip
        // when the user has a single tenant.
        WritePreAuthCookie(result.PreAuthToken!);
        return RedirectToAction(nameof(SelectTenant));
    }

    [HttpGet]
    public async Task<IActionResult> SelectTenant(CancellationToken ct)
    {
        var (token, preAuth) = await ResolvePreAuthAsync(ct);
        if (preAuth is null) return RedirectToAction(nameof(Login));

        var tenants = await _userTenantMapRepo.GetByEmailAsync(preAuth.UserEmail, ct);
        if (tenants.Count == 0)
        {
            // Race: tenant access removed between Step 1 and Step 2.
            ClearPreAuthCookie();
            return RedirectToAction(nameof(Login));
        }

        // Workspace typed at Step 1 → go straight to it (already checked against the map there).
        if (Guid.TryParse(Request.Cookies[TenantPickCookieName], out var pickedId)
            && tenants.FirstOrDefault(t => t.TenantId == pickedId) is { } picked)
        {
            return await CompleteTenantSelectionAsync(token!, preAuth, picked, ct);
        }

        if (tenants.Count == 1)
        {
            // Smart-skip — single tenant, no picker. GET-with-side-effect
            // is acceptable here because pre-auth tokens are one-shot
            // anyway: re-running the GET wouldn't re-issue anything.
            return await CompleteTenantSelectionAsync(token!, preAuth, tenants[0], ct);
        }

        return View(new TenantSelectViewModel { Tenants = tenants });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectTenant(TenantSelectViewModel model, CancellationToken ct)
    {
        var (token, preAuth) = await ResolvePreAuthAsync(ct);
        if (preAuth is null) return RedirectToAction(nameof(Login));

        var tenants = await _userTenantMapRepo.GetByEmailAsync(preAuth.UserEmail, ct);
        var selected = tenants.FirstOrDefault(t => t.TenantId == model.SelectedTenantId);
        if (selected is null)
        {
            // Authoritative check — never trust the posted Id alone. If
            // it's not in the user's list, treat as a validation failure
            // and re-render with the real list.
            ModelState.AddModelError(string.Empty, "Please select a tenant.");
            return View(new TenantSelectViewModel { Tenants = tenants });
        }

        return await CompleteTenantSelectionAsync(token!, preAuth, selected, ct);
    }

    [HttpGet]
    public async Task<IActionResult> SelectWarehouse(string? returnUrl, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true)
            return RedirectToAction(nameof(Login));

        if (!TryGetTenantId(out var tenantId))
            return RedirectToAction(nameof(Login));

        // OMS works per owner (owner switcher in the OMS menu), not per warehouse. A login that
        // lands in OMS skips the warehouse step; WMS pages ask for it later (ModuleGateFilter
        // sends a session without a warehouse here with ?returnUrl=…).
        returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
        if (returnUrl is null && (await LandingUrlAsync()).StartsWith("/Oms", StringComparison.Ordinal))
            return await FinishWithoutWarehouseAsync();

        ViewData["ReturnUrl"] = returnUrl;

        var repo = _warehouseRepoFactory.For(tenantId);

        // Phase 8.5 picker uses the richer projection (Code, Name,
        // Address, Type) for region grouping. The 0-warehouse + 1-
        // warehouse smart-skip branches still drive off the lighter
        // GetActiveAsync — those paths don't render the picker UI
        // and the projection difference is noise.
        var lightInfo = await repo.GetActiveAsync(ct);

        if (lightInfo.Count == 0)
        {
            // Defensive: tenant has no active warehouses configured. Sign
            // the user out so they're not stuck holding a half-good cookie,
            // and render an explicit "ask your admin" page.
            await HttpContext.SignOutAsync();
            return View("NoWarehouseAccess");
        }

        if (lightInfo.Count == 1)
        {
            // Smart-skip — single warehouse, no picker.
            return await CompleteWarehouseSelectionAsync(lightInfo[0], returnUrl);
        }

        var items = await repo.GetPickerItemsAsync(ct);
        return View(new WarehouseSelectViewModel
        {
            Items = items,
            TenantCode = User.FindFirst(WmsClaimTypes.TenantCode)?.Value ?? "",
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectWarehouse(WarehouseSelectViewModel model, string? returnUrl, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true)
            return RedirectToAction(nameof(Login));

        if (!TryGetTenantId(out var tenantId))
            return RedirectToAction(nameof(Login));

        var repo = _warehouseRepoFactory.For(tenantId);
        var warehouses = await repo.GetActiveAsync(ct);
        var selected = warehouses.FirstOrDefault(w => w.Id == model.SelectedWarehouseId);
        if (selected is null)
        {
            // Authoritative check — re-fetch and confirm. Never trust the
            // posted Id alone.
            ModelState.AddModelError(string.Empty, "Please select a warehouse.");
            ViewData["ReturnUrl"] = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
            var items = await repo.GetPickerItemsAsync(ct);
            return View(new WarehouseSelectViewModel
            {
                Items = items,
                TenantCode = User.FindFirst(WmsClaimTypes.TenantCode)?.Value ?? "",
            });
        }

        return await CompleteWarehouseSelectionAsync(selected, Url.IsLocalUrl(returnUrl) ? returnUrl : null);
    }

    // POST + antiforgery so a cross-site link can't sign someone out.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        ClearPreAuthCookie();
        return Request.Cookies[AppCookieName] == "oms"
            ? Redirect("/oms/login")
            : RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult Forbidden() => View();

    // Final commit of Step 3 — re-issue the session cookie with all
    // existing claims plus WmsClaimTypes.WarehouseId. SignInAsync
    // *replaces* the principal, so existing claims must be carried
    // forward explicitly; any prior WarehouseId claim is dropped before
    // the new one is appended.
    private async Task<IActionResult> CompleteWarehouseSelectionAsync(WarehouseInfo warehouse, string? returnUrl = null)
    {
        // SignInAsync replaces the principal — carry every existing claim
        // forward, drop any prior Warehouse* claims (covers re-pick), and
        // append the freshly chosen Id + Code.
        var claims = User.Claims
            .Where(c => c.Type != WmsClaimTypes.WarehouseId
                     && c.Type != WmsClaimTypes.WarehouseCode)
            .ToList();
        claims.Add(new Claim(WmsClaimTypes.WarehouseId, warehouse.Id.ToString()));
        claims.Add(new Claim(WmsClaimTypes.WarehouseCode, warehouse.Code));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        // Phase 25 — Step 3 (Warehouse) finalises the session cookie. If
        // Remember Me was checked at Step 1, issue a persistent cookie
        // with 30-day ExpiresUtc; otherwise default (expires per
        // Program.cs cookie ExpireTimeSpan = 8h sliding).
        var authProps = BuildAuthProperties();
        ClearRememberMeCookie();
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            authProps);

        return Redirect(returnUrl ?? await LandingUrlAsync());
    }

    // OMS landing: finalise the session (Remember Me) without a warehouse claim.
    private async Task<IActionResult> FinishWithoutWarehouseAsync()
    {
        var identity = new ClaimsIdentity(User.Claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var authProps = BuildAuthProperties();
        ClearRememberMeCookie();
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), authProps);
        return Redirect(await LandingUrlAsync());
    }

    // Where a finished login lands. OMS-only → OMS, WMS-only → WMS, both → the product whose
    // login page was used (switch later from the profile menu).
    private async Task<string> LandingUrlAsync()
    {
        if (!TryGetTenantId(out var tenantId)) return "/";
        var modules = await _modules.GetAsync(tenantId);
        if (!modules.Wms) return "/Oms/Orders";
        if (!modules.Oms) return "/";
        return Request.Cookies[AppCookieName] == "oms" ? "/Oms/Orders" : "/";
    }

    private AuthenticationProperties BuildAuthProperties()
    {
        var rememberMe = Request.Cookies[RememberMeCookieName] == "1";
        return new AuthenticationProperties
        {
            IsPersistent = rememberMe,
            ExpiresUtc = rememberMe ? DateTimeOffset.UtcNow.Add(PersistentCookieLifetime) : null,
        };
    }

    private void WriteRememberMeCookie() =>
        Response.Cookies.Append(RememberMeCookieName, "1", new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = PreAuthCookieLifetime,    // matches preauth flow lifetime
            Path = "/Auth",
        });

    private void ClearRememberMeCookie() =>
        Response.Cookies.Delete(RememberMeCookieName, new CookieOptions { Path = "/Auth" });

    private bool TryGetTenantId(out Guid tenantId)
    {
        var raw = User.FindFirstValue(WmsClaimTypes.TenantId);
        return Guid.TryParse(raw, out tenantId);
    }

    // Final commit of Step 2 — issue the full session cookie with the
    // chosen TenantId, mark the pre-auth token used (one-shot), drop the
    // pre-auth cookie. Shared between smart-skip and the POST handler.
    private async Task<IActionResult> CompleteTenantSelectionAsync(
        string preAuthToken,
        PreAuthData preAuth,
        UserTenantInfo selected,
        CancellationToken ct)
    {
        // The same email may have a different UserId per tenant DB —
        // look up the User in the *selected* tenant for the
        // NameIdentifier claim.
        var userRepo = _userRepoFactory.For(selected.TenantId);
        var user = await userRepo.GetByEmailAsync(preAuth.UserEmail, ct);
        if (user is null || !user.IsActive)
        {
            // Defensive: data inconsistency between master.UserTenantMap
            // and the tenant's security.Users (e.g. user disabled in the
            // tenant DB after the map row was added).
            ClearPreAuthCookie();
            return RedirectToAction(nameof(Login));
        }

        await _auth.MarkPreAuthTokenUsedAsync(preAuthToken, ct);
        ClearPreAuthCookie();
        Response.Cookies.Delete(TenantPickCookieName, new CookieOptions { Path = "/Auth" });

        await SignInTenantSessionAsync(user.Id, user.Email, user.FullName, user.MustChangePassword,
            selected.TenantId, selected.TenantCode);

        if (user.MustChangePassword)
            return Redirect("/Account/ChangePassword");

        return RedirectToAction(nameof(SelectWarehouse));
    }

    // Issues the tenant-scoped session cookie (no warehouse yet — Step 3 adds it). Shared by the
    // password flow and the badge + PIN flow.
    private async Task SignInTenantSessionAsync(Guid userId, string email, string? fullName, bool mustChangePassword,
        Guid tenantId, string tenantCode)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Name, fullName ?? email),
            new(WmsClaimTypes.TenantId, tenantId.ToString()),
            new(WmsClaimTypes.TenantCode, tenantCode),
        };
        // P0 #4 post-30A — both branches below are now BELT-AND-SUSPENDERS.
        // The in-flow forced-change path (AuthController.ChangePassword)
        // applies the new password via AuthService.ApplyForcedPasswordChange-
        // Async BEFORE re-entering this method, so `user.MustChangePassword`
        // is always false here under the primary flow. The branches remain
        // for the rare race where the User row's flag isn't yet cleared
        // when we re-read it (e.g. read replica lag in a future hot path) —
        // MustChangePasswordMiddleware then catches the next request.
        if (mustChangePassword)
            claims.Add(new Claim(WMS.Web.Multitenancy.MustChangePasswordMiddleware.ClaimType,
                WMS.Web.Multitenancy.MustChangePasswordMiddleware.TrueValue));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));
    }

    // Reads + validates the pre-auth cookie. Returns (token, payload) on
    // success; (null, null) — and clears any stale cookie — on miss /
    // expiry / already-used.
    private async Task<(string? Token, PreAuthData? PreAuth)> ResolvePreAuthAsync(CancellationToken ct)
    {
        var token = Request.Cookies[PreAuthCookieName];
        if (string.IsNullOrEmpty(token))
            return (null, null);

        var preAuth = await _auth.ValidatePreAuthTokenAsync(token, ct);
        if (preAuth is null)
        {
            ClearPreAuthCookie();
            return (null, null);
        }

        return (token, preAuth);
    }

    private void WritePreAuthCookie(string token) =>
        Response.Cookies.Append(PreAuthCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = PreAuthCookieLifetime,
            Path = "/Auth",
        });

    private void ClearPreAuthCookie() =>
        Response.Cookies.Delete(PreAuthCookieName, new CookieOptions { Path = "/Auth" });
}
