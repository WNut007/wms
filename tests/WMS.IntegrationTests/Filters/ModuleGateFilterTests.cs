using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Moq;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.Web.Controllers;
using WMS.Web.Filters;

namespace WMS.IntegrationTests.Filters;

// Per-tenant product modules (OMS only / WMS only / both): which module each
// page needs, and what the global gate does with a tenant that lacks it.
public class ModuleGateFilterTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static ControllerActionDescriptor Action<T>(string method) where T : Controller => new()
    {
        ControllerName = typeof(T).Name[..^"Controller".Length],
        ActionName = method,
        MethodInfo = typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Instance).First(m => m.Name == method),
        ControllerTypeInfo = typeof(T).GetTypeInfo(),
    };

    public static IEnumerable<object?[]> Cases() => new[]
    {
        new object?[] { Action<OmsOrdersController>("Index"), ProductModule.Oms },
        // Sending works on OMS only too: it hands parts to the customer's own WMS over the API.
        new object?[] { Action<OmsOrdersController>("Send"), ProductModule.Oms },
        new object?[] { Action<OmsOrdersController>("Dispatch"), ProductModule.Oms },
        new object?[] { Action<OmsOrdersController>("CancelReturn"), ProductModule.Both },
        new object?[] { Action<OmsExternalWmsController>("Index"), ProductModule.Oms },
        new object?[] { Action<OmsStockController>("Index"), ProductModule.Both },
        // Billing is a shared add-on module, not part of OMS.
        new object?[] { Action<BillingController>("Index"), ProductModule.Billing },
        new object?[] { Action<RateCardsController>("Index"), ProductModule.Billing },
        new object?[] { Action<OwnerContextController>("Select"), null },
        new object?[] { Action<LegacyBillingRedirectController>("Get"), null },
        new object?[] { Action<OmsReturnsController>("Index"), ProductModule.Oms },
        new object?[] { Action<OmsReturnsController>("Receive"), ProductModule.Both },
        new object?[] { Action<OmsVerifyController>("Index"), ProductModule.Oms },
        new object?[] { Action<PickTasksController>("Index"), ProductModule.Wms },
        new object?[] { Action<ReportsController>("Index"), ProductModule.Wms },
        new object?[] { Action<ProductsController>("Index"), null },
        new object?[] { Action<UsersController>("Index"), null },
        new object?[] { Action<AccountController>("ChangePassword"), null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Required_FollowsAttributesThenControllerName(ControllerActionDescriptor action, ProductModule? expected) =>
        Assert.Equal(expected, ModuleGateFilter.Required(action));

    [Theory]
    [InlineData(true, true, ProductModule.Both, true)]
    [InlineData(true, false, ProductModule.Both, false)]
    [InlineData(false, true, ProductModule.Both, false)]
    [InlineData(false, true, ProductModule.Oms, true)]
    [InlineData(false, true, ProductModule.Wms, false)]
    [InlineData(true, false, ProductModule.Wms, true)]
    public void TenantModules_Has(bool wms, bool oms, ProductModule needed, bool expected) =>
        Assert.Equal(expected, new TenantModules(wms, oms, false).Has(needed));

    // Billing works with OMS only, WMS only or both, as long as the add-on is on.
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    public void TenantModules_HasBilling(bool wms, bool oms, bool billing, bool expected) =>
        Assert.Equal(expected, new TenantModules(wms, oms, billing).Has(ProductModule.Billing));

    private static AuthorizationFilterContext Context(ControllerActionDescriptor action, bool authenticated = true, bool htmx = false)
    {
        var http = new DefaultHttpContext();
        if (authenticated)
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(WmsClaimTypes.TenantId, Tenant.ToString()),
            }, "test"));
        if (htmx) http.Request.Headers["HX-Request"] = "true";
        var ac = new ActionContext(http, new RouteData(), action);
        return new AuthorizationFilterContext(ac, new List<IFilterMetadata>());
    }

    private static ModuleGateFilter Gate(TenantModules modules)
    {
        var reader = new Mock<ITenantModuleReader>();
        reader.Setup(r => r.GetAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(modules);
        return new ModuleGateFilter(reader.Object);
    }

    [Fact]
    public async Task OmsOnly_WarehousePage_RefusedWithPlanPage()
    {
        var ctx = Context(Action<PickTasksController>("Index"));
        await Gate(new TenantModules(false, true, false)).OnAuthorizationAsync(ctx);

        var view = Assert.IsType<ViewResult>(ctx.Result);
        Assert.Equal("ModuleUnavailable", view.ViewName);
        Assert.Equal(StatusCodes.Status403Forbidden, view.StatusCode);
        Assert.Equal("/Oms/Orders", Assert.IsType<ModuleUnavailableModel>(view.Model).HomeUrl);
    }

    [Fact]
    public async Task OmsOnly_ReturnToOurStock_HtmxGets403Text()
    {
        var ctx = Context(Action<OmsOrdersController>("CancelReturn"), htmx: true);
        await Gate(new TenantModules(false, true, false)).OnAuthorizationAsync(ctx);

        var r = Assert.IsType<ContentResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, r.StatusCode);
        Assert.Contains("OMS และ WMS", r.Content);
    }

    [Fact]
    public async Task OmsOnly_Dashboard_RedirectsToOrders()
    {
        var ctx = Context(Action<HomeController>("Index"));
        await Gate(new TenantModules(false, true, false)).OnAuthorizationAsync(ctx);
        Assert.Equal("/Oms/Orders", Assert.IsType<RedirectResult>(ctx.Result).Url);
    }

    [Fact]
    public async Task WmsOnly_OmsPage_Refused_SharedPageAllowed()
    {
        var gate = Gate(new TenantModules(true, false, false));
        var oms = Context(Action<OmsOrdersController>("Index"));
        await gate.OnAuthorizationAsync(oms);
        Assert.IsType<ViewResult>(oms.Result);

        var shared = Context(Action<ProductsController>("Index"));
        await gate.OnAuthorizationAsync(shared);
        Assert.Null(shared.Result);
        Assert.Equal(new TenantModules(true, false, false), shared.HttpContext.TenantModules());
    }

    [Fact]
    public async Task Both_EverythingAllowed()
    {
        var gate = Gate(TenantModules.All);
        foreach (var a in new[] { Action<OmsOrdersController>("Send"), Action<PickTasksController>("Index"), Action<HomeController>("Index") })
        {
            var ctx = Context(a);
            await gate.OnAuthorizationAsync(ctx);
            Assert.Null(ctx.Result);
        }
    }

    [Fact]
    public async Task Anonymous_PassesWithoutReadingPlan()
    {
        var reader = new Mock<ITenantModuleReader>(MockBehavior.Strict);
        var ctx = Context(Action<PickTasksController>("Index"), authenticated: false);
        await new ModuleGateFilter(reader.Object).OnAuthorizationAsync(ctx);
        Assert.Null(ctx.Result);
        Assert.Equal(TenantModules.All, ctx.HttpContext.TenantModules());
    }
}
