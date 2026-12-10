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
//   POST /Oms/Orders/Send/{id}    route the order into WMS (sales orders) or hold it
//   POST /Oms/Orders/Bulk         send / hold / cancel the selected rows
// Create + lookups live in OmsOrdersController.Create.cs; split decision,
// cancel answers and dispatch settings in OmsOrdersController.Dispatch.cs.
[Authorize]
[Route("Oms/Orders")]
[RequirePermission("OMS.ORDERS", PermissionAction.View)]
public sealed partial class OmsOrdersController : Controller
{
    private readonly IChannelOrderService _orders;
    private readonly IOrderReleaseService _release;
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    private readonly IOrderCancelService _cancel;
    private readonly WMS.BLL.Services.Auth.IPermissionService _perms;

    public OmsOrdersController(IChannelOrderService orders, IOrderReleaseService release, IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user,
        Microsoft.Extensions.Caching.Memory.IMemoryCache cache, IOrderCancelService cancel, WMS.BLL.Services.Auth.IPermissionService perms)
    {
        _cancel = cancel;
        _perms = perms;
        _cache = cache;
        _orders = orders;
        _release = release;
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
        return detail is null ? NotFound() : await PanelViewAsync(owner.Id, detail, ct);
    }

    // Received → warehouse: routes the order and creates the WMS sales order(s),
    // or holds it with the reason (stock, SKU mapping, split decision).
    [RequireModule(ProductModule.Both)]
    [HttpPost("Send/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Send(Guid id, int version, CancellationToken ct) =>
        ChangeAsync(id, async owner =>
        {
            var r = await _release.ReleaseAsync(_tenant.RequireTenantId(), owner, id, version, _user.UserId, ct);
            return r.Released
                ? $"ส่งเข้าคลังแล้ว · ใบสั่งขาย {string.Join(", ", r.SalesOrderNumbers)}"
                : $"พักออเดอร์ไว้: {OmsText.Hold(r.HoldReason!)}";
        }, ct);

    [HttpPost("Hold/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Hold(Guid id, int version, string? detail, CancellationToken ct) =>
        ChangeAsync(id, async owner => { await _orders.HoldAsync(_tenant.RequireTenantId(), owner, id, version, detail, _user.UserId, ct); return "พักออเดอร์แล้ว"; }, ct);

    [HttpPost("Release/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Release(Guid id, int version, CancellationToken ct) =>
        ChangeAsync(id, async owner => { await _orders.ReleaseAsync(_tenant.RequireTenantId(), owner, id, version, _user.UserId, ct); return "ปล่อยออเดอร์กลับเข้าคิวแล้ว"; }, ct);

    [HttpPost("Cancel/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, int version, string? reason, CancellationToken ct) =>
        ChangeAsync(id, async owner =>
        {
            var tenantId = _tenant.RequireTenantId();
            var to = await _orders.CancelAsync(tenantId, owner, id, version, reason ?? "", _user.UserId, ct);
            if (to != "CancelRequested") return "ยกเลิกออเดอร์แล้ว";
            // Step 2 straight away: stop whatever the warehouse has not picked yet.
            return (await _cancel.ProcessAsync(tenantId, owner, id, _user.UserId, ct)).Message;
        }, ct);

    [HttpPost("Bulk")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Bulk(string op, [FromForm] Guid[] ids, string? reason, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null || ids.Length == 0 || ids.Length > 200 || op is not ("hold" or "cancel" or "send")) return BadRequest();
        var tenantId = _tenant.RequireTenantId();
        if (op == "send")
        {
            var r = await _release.ReleaseManyAsync(tenantId, owner.Id, ids, _user.UserId, ct);
            var parts = new List<string> { $"ส่งเข้าคลัง {r.Released} ออเดอร์" };
            if (r.Held > 0) parts.Add($"พักไว้ {r.Held} (ดูแท็บพัก)");
            if (r.Failed > 0) parts.Add($"ข้าม {r.Failed} ที่ส่งไม่ได้");
            Toast(string.Join(" · ", parts));
            return NoContent();
        }
        int done = 0, skipped = 0;
        foreach (var id in ids.Distinct())
        {
            var d = await _orders.GetDetailAsync(tenantId, owner.Id, id, ct);
            if (d is null) { skipped++; continue; }
            try
            {
                if (op == "hold") await _orders.HoldAsync(tenantId, owner.Id, id, d.Header.Version, reason, _user.UserId, ct);
                else if (await _orders.CancelAsync(tenantId, owner.Id, id, d.Header.Version, reason ?? "", _user.UserId, ct) == "CancelRequested")
                    await _cancel.ProcessAsync(tenantId, owner.Id, id, _user.UserId, ct);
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

    private async Task<IActionResult> ChangeAsync(Guid id, Func<Guid, Task<string>> change, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        string? error = null, done = null;
        try { done = await change(owner.Id); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { error = e.Message; }

        var detail = await _orders.GetDetailAsync(_tenant.RequireTenantId(), owner.Id, id, ct);
        if (detail is null) return NotFound();
        ViewData["PanelError"] = error;
        if (error is null) Toast(done!);
        return await PanelViewAsync(owner.Id, detail, ct);
    }

    private async Task<IActionResult> PanelViewAsync(Guid ownerId, ChannelOrderDetail detail, CancellationToken ct)
    {
        var tenantId = _tenant.RequireTenantId();
        ViewData["Fulfillment"] = await _release.GetFulfillmentAsync(tenantId, ownerId, detail.Header.Id, ct);
        ViewData["Parcels"] = await _repos.Integration(tenantId).GetParcelsForOrderAsync(ownerId, detail.Header.Id, ct);
        var verify = _repos.Verification(tenantId);
        ViewData["Slips"] = detail.Header.PaymentMethod == "Transfer"
            ? await verify.GetSlipsForOrderAsync(ownerId, detail.Header.Id, ct) : Array.Empty<PaymentSlipRow>();
        ViewData["Checks"] = await verify.GetResultsAsync(ownerId, detail.Header.Id, ct);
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
