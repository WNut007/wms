using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// OMS order list (server keyset paging + filters + status tabs) and the
// floating detail panel. Every action works on the Owner picked in the top
// bar (IOmsOwnerContext); the repository filters every query by that Owner.
//   GET  /Oms/Orders              full page, first page rendered inline
//   GET  /Oms/Orders/List         grid partial (htmx) + tab counts out-of-band
//   GET  /Oms/Orders/Panel/{id}   detail panel partial
//   POST /Oms/Orders/Hold|Release|Cancel/{id}   → refreshed panel + "omsChanged"
//   POST /Oms/Orders/Bulk         hold / cancel the selected rows
// Create + lookups live in OmsOrdersController.Create.cs.
[Authorize]
[Route("Oms/Orders")]
[RequirePermission("OMS.ORDERS", PermissionAction.View)]
public sealed partial class OmsOrdersController : Controller
{
    private readonly IChannelOrderService _orders;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OmsOrdersController(IChannelOrderService orders, IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user)
    {
        _orders = orders;
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] OmsOrderListQuery query, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("NoOwner");
        ViewData["OmsNav"] = query.Tab == "hold" ? "hold" : "orders";
        return View(await BuildListAsync(owner, query, ct));
    }

    [HttpGet("List")]
    public async Task<IActionResult> List([FromQuery] OmsOrderListQuery query, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NoContent();
        return PartialView("_Grid", await BuildListAsync(owner, query, ct));
    }

    [HttpGet("Panel/{id:guid}")]
    public async Task<IActionResult> Panel(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var detail = await _orders.GetDetailAsync(_tenant.RequireTenantId(), owner.Id, id, ct);
        return detail is null ? NotFound() : PartialView("_Panel", detail);
    }

    [HttpPost("Hold/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Hold(Guid id, int version, string? detail, CancellationToken ct) =>
        ChangeAsync(id, owner => _orders.HoldAsync(_tenant.RequireTenantId(), owner, id, version, detail, _user.UserId, ct), "พักออเดอร์แล้ว", ct);

    [HttpPost("Release/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Release(Guid id, int version, CancellationToken ct) =>
        ChangeAsync(id, owner => _orders.ReleaseAsync(_tenant.RequireTenantId(), owner, id, version, _user.UserId, ct), "ปล่อยออเดอร์กลับเข้าคิวแล้ว", ct);

    [HttpPost("Cancel/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, int version, string? reason, CancellationToken ct) =>
        ChangeAsync(id, owner => _orders.CancelAsync(_tenant.RequireTenantId(), owner, id, version, reason ?? "", _user.UserId, ct), "ยกเลิกออเดอร์แล้ว", ct);

    [HttpPost("Bulk")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Bulk(string op, [FromForm] Guid[] ids, string? reason, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null || ids.Length == 0 || ids.Length > 200 || op is not ("hold" or "cancel")) return BadRequest();
        var tenantId = _tenant.RequireTenantId();
        int done = 0, skipped = 0;
        foreach (var id in ids.Distinct())
        {
            var d = await _orders.GetDetailAsync(tenantId, owner.Id, id, ct);
            if (d is null) { skipped++; continue; }
            try
            {
                if (op == "hold") await _orders.HoldAsync(tenantId, owner.Id, id, d.Header.Version, reason, _user.UserId, ct);
                else await _orders.CancelAsync(tenantId, owner.Id, id, d.Header.Version, reason ?? "", _user.UserId, ct);
                done++;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { skipped++; }
        }
        var verb = op == "hold" ? "พัก" : "ยกเลิก";
        Toast(skipped == 0 ? $"{verb} {done} ออเดอร์แล้ว" : $"{verb} {done} ออเดอร์ · ข้าม {skipped} ออเดอร์ที่สถานะไม่อนุญาต");
        return NoContent();
    }

    [HttpPost("SelectOwner")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectOwner(Guid ownerId, string? returnUrl, CancellationToken ct)
    {
        if ((await _owner.GetOwnersAsync(ct)).Any(o => o.Id == ownerId)) _owner.Select(ownerId);
        // The list's keyset cursor belongs to the old Owner — drop paging state.
        return LocalRedirect(Url.IsLocalUrl(returnUrl) && returnUrl!.StartsWith("/Oms/Excel", StringComparison.OrdinalIgnoreCase)
            ? "/Oms/Excel" : Url.Action(nameof(Index))!);
    }

    private async Task<IActionResult> ChangeAsync(Guid id, Func<Guid, Task> change, string done, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        string? error = null;
        try { await change(owner.Id); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { error = e.Message; }

        var detail = await _orders.GetDetailAsync(_tenant.RequireTenantId(), owner.Id, id, ct);
        if (detail is null) return NotFound();
        ViewData["PanelError"] = error;
        if (error is null) Toast(done);
        return PartialView("_Panel", detail);
    }

    // HX-Trigger: the grid listens for omsChanged and reloads itself;
    // oms.js shows the toast text.
    private void Toast(string message) =>
        Response.Headers["HX-Trigger"] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["omsChanged"] = true,
            ["omsToast"] = message,
        });

    private async Task<OmsOrderListViewModel> BuildListAsync(LookupItem owner, OmsOrderListQuery q, CancellationToken ct)
    {
        var tenantId = _tenant.RequireTenantId();
        q.Size = q.Size is 25 or 50 or 100 ? q.Size : 25;
        q.Start = Math.Max(1, q.Start);
        if (q.Tab != "all" && !ChannelOrderStateMachine.Tabs.ContainsKey(q.Tab)) q.Tab = "all";
        if (q.Pay is not (null or "Prepaid" or "COD" or "Transfer")) q.Pay = null;

        var sort = q.Sort switch { "oa" => ChannelOrderSort.OrderedAtAsc, "sb" => ChannelOrderSort.ShipByAsc, _ => ChannelOrderSort.OrderedAtDesc };
        var page = await _orders.GetPageAsync(tenantId, new ChannelOrderQuery(
            owner.Id,
            Statuses: q.Tab == "all" ? null : ChannelOrderStateMachine.Tabs[q.Tab],
            ChannelCode: string.IsNullOrWhiteSpace(q.Channel) ? null : q.Channel,
            PaymentMethod: q.Pay,
            Search: string.IsNullOrWhiteSpace(q.Q) ? null : q.Q.Trim(),
            OrderedFrom: q.From is { } f ? TimeZoneInfo.ConvertTimeToUtc(f.Date, OmsText.Bangkok) : null,
            OrderedTo: q.To is { } t ? TimeZoneInfo.ConvertTimeToUtc(t.Date.AddDays(1), OmsText.Bangkok) : null,
            Sort: sort,
            After: OmsOrderListQuery.Decode(q.After),
            Before: OmsOrderListQuery.Decode(q.Before),
            PageSize: q.Size), ct);

        if (page.Items.Count == 0 && q.Start > 1 && (q.After ?? q.Before) is not null)
            q.Start = 1;   // stale cursor after a filter change → caller sees page 1 info

        return new OmsOrderListViewModel
        {
            Owner = owner,
            Query = q,
            Page = page,
            Counts = await _orders.GetTabCountsAsync(tenantId, owner.Id, ct),
            Channels = await _repos.Lookups(tenantId).GetChannelsAsync(ct),
        };
    }
}
