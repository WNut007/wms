using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Security.Org;
using WMS.Web.Models.Auth;
using WMS.Web.Services.Oms;

namespace WMS.Web.Controllers;

// Login v2 select page (2026-12-13, owner-approved mockup mockups/login/v9): after the password
// or badge step ONE page picks the company (workspace) and then a warehouse (WMS) or an owner
// (OMS). The page skips itself when there is nothing to choose.
public sealed partial class AuthController
{
    internal const string WorkspaceLockClaim = "wms.wslock";       // badge login → company fixed
    private const string LastTenantCookieName = "wms.lt";          // company used last on this device
    private const string RecentCookieName = "wms.recent";          // last picks on this device
    private const int RecentKeep = 6;

    [HttpGet]
    public async Task<IActionResult> SelectWarehouse(string? returnUrl, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true || !TryGetTenantId(out _))
            return RedirectToAction(nameof(Login));

        returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
        var vm = await BuildSelectModelAsync(returnUrl, null, ct);

        // Nothing to choose → finish straight away (same as the old smart-skip).
        if (returnUrl is null && (vm.WorkspaceLocked || vm.Workspaces.Count <= 1))
        {
            if (vm.Mode == "oms" && vm.Owners.Count <= 1)
                return await FinishOmsAsync(vm.Owners.FirstOrDefault());
            if (vm.Mode == "wms" && vm.Warehouses.Count == 1)
            {
                var w = vm.Warehouses[0];
                return await CompleteWarehouseSelectionAsync(new WarehouseInfo(w.Id, w.Code, w.Name), null);
            }
        }
        if (vm.Mode == "wms" && vm.Warehouses.Count == 0 && vm.Workspaces.Count <= 1)
        {
            await HttpContext.SignOutAsync();
            return View("NoWarehouseAccess");
        }
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectWarehouse(SelectPickForm model, string? returnUrl, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true || !TryGetTenantId(out var tenantId))
            return RedirectToAction(nameof(Login));
        returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;

        if (model.SelectedOwnerId is { } ownerId)
        {
            var access = await AccessAsync(tenantId, ct);
            var owners = await OmsLookups(tenantId).GetOwnerPickerAsync(ct);
            if (owners.FirstOrDefault(o => o.Id == ownerId) is { } owner && (access?.OwnerIds is null || access.OwnerIds.Contains(owner.Id)))
                return await FinishOmsAsync(owner);
        }
        else if (model.SelectedWarehouseId is { } whId)
        {
            var access = await AccessAsync(tenantId, ct);
            var warehouses = await _warehouseRepoFactory.For(tenantId).GetActiveAsync(ct);
            if (warehouses.FirstOrDefault(w => w.Id == whId) is { } wh && (access?.WarehouseIds is null || access.WarehouseIds.Contains(wh.Id)))
                return await CompleteWarehouseSelectionAsync(wh, returnUrl);
        }
        // Never trust the posted id: re-render with the real list.
        return View(await BuildSelectModelAsync(returnUrl, "รายการที่เลือกไม่มีแล้ว กรุณาเลือกใหม่", ct));
    }

    // Changes company inside the session. Allowed only for companies mapped to the same email and
    // not after a badge login (a PIN proves identity in one company only).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SwitchWorkspace(Guid tenantId, string? returnUrl, Guid? pickId, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return RedirectToAction(nameof(Login));
        returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
        TryGetTenantId(out var currentId);
        if (tenantId != currentId)
        {
            if (!await TrySwitchTenantAsync(tenantId, ct))
                return RedirectToAction(nameof(SelectWarehouse), new { returnUrl });
        }
        // Recent card → company + pick in one click.
        if (pickId is { } id)
        {
            var form = await ModeAsync(returnUrl) == "oms"
                ? new SelectPickForm { SelectedOwnerId = id }
                : new SelectPickForm { SelectedWarehouseId = id };
            return await SelectWarehouse(form, returnUrl, ct);
        }
        return RedirectToAction(nameof(SelectWarehouse), new { returnUrl });
    }

    private async Task<bool> TrySwitchTenantAsync(Guid tenantId, CancellationToken ct)
    {
        if (User.HasClaim(WorkspaceLockClaim, "1")) return false;
        var email = User.FindFirstValue(ClaimTypes.Email) ?? "";
        var target = (await _userTenantMapRepo.GetByEmailAsync(email, ct)).FirstOrDefault(t => t.TenantId == tenantId);
        if (target is null) return false;
        var user = await _userRepoFactory.For(tenantId).GetByEmailAsync(email, ct);
        if (user is null || !user.IsActive) return false;
        await SignInTenantSessionAsync(user.Id, user.Email, user.FullName, user.MustChangePassword,
            target.TenantId, target.TenantCode);
        // SignInAsync above replaced the principal; the rest of this request still sees the old
        // one, so hand the new tenant to code that runs after this call.
        HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Name, user.FullName ?? user.Email), new Claim(WmsClaimTypes.TenantId, target.TenantId.ToString()),
            new Claim(WmsClaimTypes.TenantCode, target.TenantCode),
        }, "Cookies"));
        return true;
    }

    // "oms" when this login lands in OMS (and no WMS page asked for a warehouse), else "wms".
    private async Task<string> ModeAsync(string? returnUrl) =>
        returnUrl is null && (await LandingUrlAsync()).StartsWith("/Oms", StringComparison.Ordinal) ? "oms" : "wms";

    private async Task<SelectContextViewModel> BuildSelectModelAsync(string? returnUrl, string? error, CancellationToken ct)
    {
        TryGetTenantId(out var tenantId);
        var mode = await ModeAsync(returnUrl);
        var email = User.FindFirstValue(ClaimTypes.Email) ?? "";
        var locked = User.HasClaim(WorkspaceLockClaim, "1");
        IReadOnlyList<UserTenantInfo> workspaces = await _userTenantMapRepo.GetByEmailAsync(email, ct);
        // Badge login: the company is fixed (the PIN proves identity in that company only).
        if (locked) workspaces = workspaces.Where(w => w.TenantId == tenantId).ToList();
        if (workspaces.All(w => w.TenantId != tenantId))
        {
            var code = User.FindFirstValue(WmsClaimTypes.TenantCode) ?? "";
            workspaces = workspaces.Append(new UserTenantInfo(tenantId, code, code)).ToList();
        }
        var kind = mode == "oms" ? "ow" : "wh";
        // org chart scopes (migration 20261217_060): only the warehouses / Storers this user may work in
        var access = await AccessAsync(tenantId, ct);
        IReadOnlyList<WarehousePickerItem> warehouses = mode == "wms" ? await _warehouseRepoFactory.For(tenantId).GetPickerItemsAsync(ct) : Array.Empty<WarehousePickerItem>();
        if (access?.WarehouseIds is { } whOk) warehouses = warehouses.Where(w => whOk.Contains(w.Id)).ToList();
        IReadOnlyList<OwnerPickerRow> owners = mode == "oms" ? await OmsLookups(tenantId).GetOwnerPickerAsync(ct) : Array.Empty<OwnerPickerRow>();
        if (access?.OwnerIds is { } owOk) owners = owners.Where(o => owOk.Contains(o.Id)).ToList();
        return new SelectContextViewModel
        {
            Mode = mode,
            App = mode == "oms" ? "oms" : "wms",
            ReturnUrl = returnUrl,
            UserName = User.FindFirstValue(ClaimTypes.Name) ?? email,
            UserEmail = email,
            WorkspaceLocked = locked,
            CurrentTenantId = tenantId,
            Workspaces = workspaces,
            Warehouses = warehouses,
            Owners = owners,
            Recent = ReadRecent().Where(r => r.K == kind && workspaces.Any(w => w.TenantId == r.T)).Take(2).ToList(),
            Error = error,
        };
    }

    // null = no limits known (tenant DB not upgraded yet / no user id) -> old behaviour
    private async Task<UserAccess?> AccessAsync(Guid tenantId, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid)) return null;
        try { return await HttpContext.RequestServices.GetRequiredService<IOrgRepositoryFactory>().For(tenantId).GetAccessAsync(uid, ct); }
        catch (Microsoft.Data.SqlClient.SqlException) { return null; }
    }

    private IOmsLookupRepository OmsLookups(Guid tenantId) =>
        HttpContext.RequestServices.GetRequiredService<IOmsRepositoryFactory>().Lookups(tenantId);

    // OMS works per owner, not per warehouse: remember the owner, finish the session, land in OMS.
    private async Task<IActionResult> FinishOmsAsync(OwnerPickerRow? owner)
    {
        if (owner is not null)
        {
            HttpContext.RequestServices.GetRequiredService<IOmsOwnerContext>().Select(owner.Id);
            RememberPick("ow", owner.Id, owner.Code, owner.Name);
        }
        return await FinishWithoutWarehouseAsync();
    }

    private void RememberPick(string kind, Guid id, string code, string name)
    {
        if (!TryGetTenantId(out var tenantId)) return;
        var ws = User.FindFirstValue(WmsClaimTypes.TenantCode) ?? "";
        var list = ReadRecent().Where(r => !(r.T == tenantId && r.I == id)).ToList();
        list.Insert(0, new RecentPick(tenantId, ws, kind, id, code, name));
        var json = JsonSerializer.Serialize(list.Take(RecentKeep));
        Response.Cookies.Append(RecentCookieName, Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), LongCookieOptions());
        Response.Cookies.Append(LastTenantCookieName, tenantId.ToString(), LongCookieOptions());
    }

    private IReadOnlyList<RecentPick> ReadRecent()
    {
        try
        {
            var raw = Request.Cookies[RecentCookieName];
            if (string.IsNullOrEmpty(raw)) return Array.Empty<RecentPick>();
            return JsonSerializer.Deserialize<List<RecentPick>>(Encoding.UTF8.GetString(Convert.FromBase64String(raw)))
                   ?? new List<RecentPick>();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return Array.Empty<RecentPick>();
        }
    }

    private CookieOptions LongCookieOptions() => new()
    {
        HttpOnly = true,
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        MaxAge = LongCookie,
        IsEssential = true,
    };
}
