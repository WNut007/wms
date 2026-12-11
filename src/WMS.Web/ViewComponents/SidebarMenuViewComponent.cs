using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.Common.Auth;

namespace WMS.Web.ViewComponents;

// Renders the office-layout sidebar — the modules the current user has
// at least one permission in. Modules are derived from the function
// codes in their permission list (the part before the first dot in
// "INVENTORY.STOCK"), so the menu stays in sync with whichever
// functions security.Functions actually contains — no second source of
// truth to drift.
//
// Display order follows operational flow: inbound → inventory →
// outbound → returns, then counts / billing, then admin (master /
// security / config / reports). Unknown modules sort last alphabetically
// so an out-of-spec function code still surfaces (visibly out of place,
// easy to notice).
//
// Anonymous requests get an empty list — the layout hides the sidebar
// entirely in that branch.
public sealed class SidebarMenuViewComponent : ViewComponent
{
    private static readonly string[] ModuleOrder =
    {
        "INBOUND", "INVENTORY", "OUTBOUND", "OMS", "RETURNS",
        "COUNTS", "BILLING", "MASTER", "SECURITY",
        "CONFIG", "REPORTS",
    };

    private static readonly Dictionary<string, string> ModuleIcons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INBOUND"]   = "ti-package-import",
        ["INVENTORY"] = "ti-archive",
        ["OUTBOUND"]  = "ti-package-export",
        ["OMS"]       = "ti-shopping-cart",
        ["RETURNS"]   = "ti-arrow-back-up",
        ["COUNTS"]    = "ti-checklist",
        ["BILLING"]   = "ti-receipt",
        ["MASTER"]    = "ti-database",
        ["SECURITY"]  = "ti-shield-lock",
        ["CONFIG"]    = "ti-settings",
        ["REPORTS"]   = "ti-chart-bar",
    };

    private readonly ICurrentUser _currentUser;
    private readonly IPermissionService _permService;

    public SidebarMenuViewComponent(
        ICurrentUser currentUser,
        IPermissionService permService)
    {
        _currentUser = currentUser;
        _permService = permService;
    }

    public async Task<IViewComponentResult> InvokeAsync()
    {
        if (!_currentUser.IsAuthenticated
            || _currentUser.UserId is null
            || _currentUser.TenantId is null)
        {
            return View(Array.Empty<ModuleItem>());
        }

        var perms = await _permService.GetForUserAsync(
            _currentUser.UserId.Value,
            _currentUser.TenantId.Value);

        var plan = WMS.Web.Filters.TenantModulesHttpExtensions.TenantModules(HttpContext);
        var modules = perms
            .Select(p => ModuleOf(p.FunctionCode))
            .Where(m => m is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(m => InPlan(m, plan))
            .OrderBy(OrderIndex)
            .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
            .Select(m => new ModuleItem(m, ToTitleCase(m), UrlOf(m), IconOf(m)))
            .ToArray();

        return View(modules);
    }

    // Menu groups by product module: master data / security / config are
    // shared; OMS needs OMS; Billing is its own add-on (any plan); the rest is warehouse work.
    private static bool InPlan(string moduleCode, WMS.Common.Multitenancy.TenantModules plan) =>
        moduleCode.ToUpperInvariant() switch
        {
            "MASTER" or "SECURITY" or "CONFIG" => true,
            "OMS" => plan.Oms,
            "BILLING" => plan.HasBilling,
            _ => plan.Wms,
        };

    // Modules with a single landing page; the others expand in the view or are placeholders.
    private string UrlOf(string moduleCode) => moduleCode.ToUpperInvariant() switch
    {
        "BILLING" => Url.Action("Index", "Billing") ?? "#",
        _ => "#",
    };

    private static string? ModuleOf(string functionCode)
    {
        var dot = functionCode.IndexOf('.');
        return dot > 0 ? functionCode[..dot] : null;
    }

    private static int OrderIndex(string moduleCode)
    {
        var idx = Array.IndexOf(ModuleOrder, moduleCode.ToUpperInvariant());
        return idx == -1 ? int.MaxValue : idx;
    }

    private static string IconOf(string moduleCode) =>
        ModuleIcons.TryGetValue(moduleCode, out var icon) ? icon : "ti-circle";

    private static string ToTitleCase(string code) =>
        code.Length == 0
            ? ""
            : char.ToUpperInvariant(code[0]) + code[1..].ToLowerInvariant();
}

public sealed record ModuleItem(string Code, string DisplayName, string Url, string IconClass);
