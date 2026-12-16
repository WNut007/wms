using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;

namespace WMS.Web.Filters;

// Marks a controller or action with the product module it needs. Method wins
// over class. Without the attribute the gate infers it from the controller:
// Oms* → OMS, the shared list below → nothing, everything else → WMS.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireModuleAttribute : Attribute
{
    public RequireModuleAttribute(ProductModule module) => Module = module;
    public ProductModule? Module { get; }
}

// Shared pages any plan can use (account, admin, master data).
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class AnyModuleAttribute : Attribute;

// Global filter: refuses a page or API the tenant's plan does not include.
// Runs for every MVC action; anonymous requests and requests without a tenant
// claim pass through (login flow, webhooks, public tax form, SuperAdmin).
// The tenant's modules are stored in HttpContext.Items for layouts and menus.
public sealed class ModuleGateFilter : IAsyncAuthorizationFilter
{
    public const string ItemsKey = "wms.tenant-modules";

    private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase)
    {
        "Account", "Auth", "Error", "SuperAdmin", "SuperAdminAuth", "Users", "Roles", "AuditLog",
        "Documents", "Products", "Customers", "Warehouses", "Home", "TaxRequest", "OmsWebhook", "FileStorage",
    };

    private readonly ITenantModuleReader _modules;

    public ModuleGateFilter(ITenantModuleReader modules) => _modules = modules;

    public static ProductModule? Required(ControllerActionDescriptor action)
    {
        var onMethod = action.MethodInfo.GetCustomAttributes(true);
        if (onMethod.OfType<AnyModuleAttribute>().Any()) return null;
        if (onMethod.OfType<RequireModuleAttribute>().FirstOrDefault() is { } m) return m.Module;
        var onClass = action.ControllerTypeInfo.GetCustomAttributes(true);
        if (onClass.OfType<AnyModuleAttribute>().Any()) return null;
        if (onClass.OfType<RequireModuleAttribute>().FirstOrDefault() is { } c) return c.Module;
        var name = action.ControllerName;
        if (Shared.Contains(name)) return null;
        return name.StartsWith("Oms", StringComparison.Ordinal) ? ProductModule.Oms : ProductModule.Wms;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated != true
            || !Guid.TryParse(http.User.FindFirstValue(WmsClaimTypes.TenantId), out var tenantId))
            return;

        var modules = await _modules.GetAsync(tenantId, http.RequestAborted);
        http.Items[ItemsKey] = modules;

        if (context.ActionDescriptor is not ControllerActionDescriptor action) return;

        // A tenant without WMS has no warehouse dashboard: its home is the order list.
        if (!modules.Wms && action.ControllerName == "Home" && action.ActionName == "Index")
        {
            context.Result = new RedirectResult("/Oms/Orders");
            return;
        }

        var required = Required(action);

        // WMS pages work inside one warehouse. A session that started in OMS has none yet
        // (OMS skips the warehouse step), so ask for it the first time WMS is opened.
        var wmsPage = required == ProductModule.Wms
            || (action.ControllerName == "Home" && action.ActionName == "Index");
        if (wmsPage && modules.Wms && HttpMethods.IsGet(http.Request.Method)
            && string.IsNullOrEmpty(http.User.FindFirstValue(WmsClaimTypes.WarehouseId))
            && !http.Request.Headers.ContainsKey("HX-Request"))
        {
            var back = http.Request.Path + http.Request.QueryString;
            context.Result = new RedirectResult("/Auth/SelectWarehouse?returnUrl=" + Uri.EscapeDataString(back));
            return;
        }

        if (required is not { } needed || modules.Has(needed)) return;

        var isAjax = http.Request.Headers.ContainsKey("HX-Request")
            || http.Request.Headers.Accept.Any(a => a?.Contains("application/json") == true);
        if (isAjax)
        {
            context.Result = new ContentResult
            {
                StatusCode = StatusCodes.Status403Forbidden,
                ContentType = "text/plain; charset=utf-8",
                Content = Message(needed),
            };
            return;
        }
        context.Result = new ViewResult
        {
            ViewName = "ModuleUnavailable",
            StatusCode = StatusCodes.Status403Forbidden,
            ViewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary(
                new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), context.ModelState)
            {
                Model = new ModuleUnavailableModel(needed, modules, Message(needed)),
            },
        };
    }

    public static string Message(ProductModule needed) => needed switch
    {
        ProductModule.Oms => "แพ็กเกจของคุณยังไม่รวม OMS (ระบบจัดการออเดอร์)",
        ProductModule.Wms => "แพ็กเกจของคุณยังไม่รวม WMS (ระบบคลังสินค้า)",
        _ => "ส่วนนี้ใช้ได้เมื่อแพ็กเกจรวมทั้ง OMS และ WMS ของเรา",
    };
}

public sealed record ModuleUnavailableModel(ProductModule Needed, TenantModules Modules, string Message)
{
    public string HomeUrl => Modules.Wms ? "/" : "/Oms/Orders";
}

public static class TenantModulesHttpExtensions
{
    // The current tenant's modules for views; everything when unknown
    // (anonymous pages, SuperAdmin) so nothing is hidden by mistake there.
    public static TenantModules TenantModules(this HttpContext http) =>
        http.Items.TryGetValue(ModuleGateFilter.ItemsKey, out var v) && v is TenantModules m ? m : Common.Multitenancy.TenantModules.All;
}
