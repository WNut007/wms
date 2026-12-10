using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Oms.Returns;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Returns: parcels back to sender (created by themselves) and buyer returns (from the order panel).
//   GET  /Oms/Returns                  list + scan box
//   GET  /Oms/Returns/Find?code=       scanned tracking / order / return number → its return
//   GET  /Oms/Returns/{id}             detail + receive form
//   POST /Oms/Returns/{id}/Receive     grade + location per line → stock
//   POST /Oms/Returns/{id}/Cancel
//   POST /Oms/Returns/FromOrder/{orderId}   buyer return for a shipped order
[Authorize]
[Route("Oms/Returns")]
[RequirePermission("OMS.RETURNS", PermissionAction.View)]
public sealed class OmsReturnsController : Controller
{
    private static readonly string[] Tabs = { "open", "received", "done", "all" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly IReturnService _returns;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IPermissionService _perms;

    public OmsReturnsController(IOmsRepositoryFactory repos, IReturnService returns, IOmsOwnerContext owner, ITenantContext tenant,
        ICurrentUser user, IPermissionService perms)
    {
        _repos = repos;
        _returns = returns;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _perms = perms;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? tab, string? q, string? notFound, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "returns";
        var repo = _repos.Returns(_tenant.RequireTenantId());
        var t = Tabs.Contains(tab) ? tab! : "open";
        var search = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        return View(new OmsReturnsViewModel
        {
            Owner = owner,
            Summary = await repo.GetSummaryAsync(owner.Id, ct),
            Rows = await repo.GetListAsync(new ReturnFilter(owner.Id, t, search), ct),
            Tab = t,
            Search = search,
            NotFound = notFound,
        });
    }

    [HttpGet("Find")]
    public async Task<IActionResult> Find(string? code, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null || string.IsNullOrWhiteSpace(code)) return RedirectToAction(nameof(Index));
        var id = await _repos.Returns(_tenant.RequireTenantId()).FindAsync(owner.Id, code.Trim()[..Math.Min(code.Trim().Length, 100)], ct);
        return id is { } found
            ? RedirectToAction(nameof(Detail), new { id = found, scanned = code.Trim() })
            : RedirectToAction(nameof(Index), new { notFound = code.Trim() });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id, string? scanned, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        var t = _tenant.RequireTenantId();
        var repo = _repos.Returns(t);
        var detail = await repo.GetDetailAsync(owner.Id, id, ct);
        if (detail is null) return NotFound();
        ViewData["OmsNav"] = "returns";
        var canEdit = _user.UserId is { } u && await _perms.HasPermissionAsync(u, t, "OMS.RETURNS", PermissionAction.Edit, ct);
        return View(new OmsReturnDetailViewModel
        {
            Owner = owner,
            Detail = detail,
            Locations = detail.WarehouseId is { } wh ? await repo.GetLocationsAsync(wh, ct) : Array.Empty<ReturnLocationRow>(),
            CanEdit = canEdit,
            CanReceive = canEdit && HttpContext.TenantModules().Both && detail.Header.Status is "Requested" or "InTransit" or "Received"
                         && detail.Lines.Any(l => l.ReceivedQuantity < l.ExpectedQuantity),
            Scanned = scanned,
        });
    }

    [RequireModule(ProductModule.Both)]
    [HttpPost("{id:guid}/Receive")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.RETURNS", PermissionAction.Edit)]
    public async Task<IActionResult> Receive(Guid id, OmsReturnReceiveForm form, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        try
        {
            var lines = form.Lines.Select(l => new ReturnReceiveLine(l.Id, l.Qty, l.Grade, Disposition(l.Grade), l.LocationId, l.Note)).ToList();
            await _returns.ReceiveAsync(_tenant.RequireTenantId(), owner.Id, new ReturnReceiveRequest(id, form.Scanned, lines), _user.UserId, ct);
            TempData["ReturnMessage"] = "รับคืนเข้าคลังแล้ว";
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException e) { TempData["ReturnError"] = e.Message; }
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost("{id:guid}/Cancel")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.RETURNS", PermissionAction.Edit)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        var ok = await _repos.Returns(_tenant.RequireTenantId()).CancelAsync(owner.Id, id, _user.UserId, ct);
        TempData[ok ? "ReturnMessage" : "ReturnError"] = ok ? "ยกเลิกใบคืนแล้ว" : "ยกเลิกไม่ได้ ใบคืนนี้รับของแล้วหรือยกเลิกไปแล้ว";
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost("FromOrder/{orderId:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.RETURNS", PermissionAction.Add)]
    public async Task<IActionResult> FromOrder(Guid orderId, string? reason, string? trackingNumber, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        if (reason is { Length: > 500 } || trackingNumber is { Length: > 100 })
        {
            OmsToast.Set(Response, "เหตุผลหรือเลขพัสดุยาวเกินไป", changed: false);
            return NoContent();
        }
        var id = await _repos.Returns(_tenant.RequireTenantId()).CreateFromOrderAsync(owner.Id, orderId, reason, trackingNumber, _user.UserId, ct);
        if (id is null)
        {
            OmsToast.Set(Response, "ออเดอร์นี้ยังไม่มีพัสดุที่ส่งออกไป จึงยังรับคืนไม่ได้", changed: false);
            return NoContent();
        }
        Response.Headers["HX-Redirect"] = Url.Action(nameof(Detail), new { id });
        return NoContent();
    }

    public static string Disposition(string grade) => grade switch
    {
        "Sellable" => "Restock",
        "Repack" => "RepackArea",
        "Damaged" => "DamagedHold",
        _ => "Quarantine",
    };
}
