using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;

namespace WMS.Web.Controllers;

// The current Owner (cookie) for pages shared by every plan, such as Billing. OMS pages keep
// their own switcher (OmsOrders/SelectOwner), which also resets the order list.
//   POST /Owner/Select   ownerId, returnUrl (local only; owner-specific ids are dropped)
[Authorize]
[AnyModule]
[Route("Owner")]
public sealed class OwnerContextController : Controller
{
    private readonly IOmsOwnerContext _owner;

    public OwnerContextController(IOmsOwnerContext owner) => _owner = owner;

    [HttpPost("Select")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Select(Guid ownerId, string? returnUrl, CancellationToken ct)
    {
        if ((await _owner.GetOwnersAsync(ct)).Any(o => o.Id == ownerId)) _owner.Select(ownerId);
        // Runs, invoices and rate cards belong to one Owner: go back to the section's first page.
        var target = returnUrl is not null && returnUrl.StartsWith("/Billing/RateCards", StringComparison.OrdinalIgnoreCase)
            ? "/Billing/RateCards"
            : "/Billing";
        return LocalRedirect(target);
    }
}

// Old OMS addresses of the Billing pages (bookmarks, printed links) → the shared Billing area.
[Authorize]
[AnyModule]
[Route("Oms/Billing")]
public sealed class LegacyBillingRedirectController : Controller
{
    [HttpGet("{**rest}")]
    public IActionResult Get(string? rest) =>
        LocalRedirect("/Billing" + (string.IsNullOrEmpty(rest) ? "" : "/" + rest) + Request.QueryString);
}
