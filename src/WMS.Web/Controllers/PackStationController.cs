using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Outbound.PackStation;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Outbound.PackStation;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Scan-to-pack station (multi-carton). The page is one Alpine app; every action is a small JSON POST that
// returns the whole screen state, so a scan costs one round trip. Station + live session ride in a cookie.
[Authorize]
[Route("PackStation")]
[RequirePermission("OUTBOUND.PACKS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed partial class PackStationController : Controller
{
    private const string StationCookie = "wms.packStation";
    private const string SessionCookie = "wms.packSession";

    private readonly IPackStationService _service;
    private readonly IPackStationRepositoryFactory _repos;
    private readonly IPermissionService _permissions;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public PackStationController(IPackStationService service, IPackStationRepositoryFactory repos,
        IPermissionService permissions, ITenantContext tenant, ICurrentUser user)
    {
        _service = service;
        _repos = repos;
        _permissions = permissions;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");

    private PackContext Ctx() => new(
        TenantId, _user.UserId, _user.WarehouseId ?? Guid.Empty,
        Guid.TryParse(Request.Cookies[StationCookie], out var s) ? s : null,
        Guid.TryParse(Request.Cookies[SessionCookie], out var ss) ? ss : null,
        Request.Headers["X-Pack-Device"].FirstOrDefault() ?? Request.Cookies[StationCookie]);

    [HttpGet("")]
    public async Task<IActionResult> Index(string? task, CancellationToken ct)
    {
        if (_user.WarehouseId is null) return RedirectToAction("SelectWarehouse", "Auth");
        using var repo = _repos.For(TenantId);
        var stations = await repo.GetStationsAsync(_user.WarehouseId.Value, ct);
        var stationId = Guid.TryParse(Request.Cookies[StationCookie], out var s) && stations.Any(x => x.Id == s) ? s : (Guid?)null;
        if (stationId is null && stations.Count == 1) stationId = stations[0].Id;
        if (stationId is { } sid && _user.UserId is { } uid)
        {
            var session = await repo.StartSessionAsync(sid, uid, Request.Headers.UserAgent.ToString(), ct);
            SetCookie(StationCookie, sid.ToString());
            SetCookie(SessionCookie, session.ToString());
        }
        ViewBag.Stations = stations;
        ViewBag.StationId = stationId;
        ViewBag.InitialTask = Guid.TryParse(task, out var t) ? t : (Guid?)null;
        ViewBag.CanSettings = await Can("OUTBOUND.PACK_SETTINGS", PermissionAction.View, ct);
        return View();
    }

    [HttpPost("Station")]
    [ValidateAntiForgeryToken]
    public IActionResult Station(Guid stationId)
    {
        SetCookie(StationCookie, stationId.ToString());
        Response.Cookies.Delete(SessionCookie);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("EndShift")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EndShift(CancellationToken ct)
    {
        if (Guid.TryParse(Request.Cookies[SessionCookie], out var ss))
        {
            using var repo = _repos.For(TenantId);
            await repo.EndSessionAsync(ss, ct);
        }
        Response.Cookies.Delete(SessionCookie);
        Response.Cookies.Delete(StationCookie);
        return RedirectToAction("Index", "Home");
    }

    public sealed record ScanBody(Guid? Task, Guid? Carton, string? Value, Guid? SerialFor);
    public sealed record TaskBody(Guid Task, Guid? Box, string? Reason);
    public sealed record CartonBody(Guid Carton, Guid? Box, decimal? Weight, Guid? Line, decimal Delta, Guid? Serial, string? What);
    public sealed record ReactivateBody(Guid Task, Guid Serial, string Kind, string Reason);

    [HttpGet("State")]
    public async Task<IActionResult> State(Guid task, Guid? carton, CancellationToken ct) =>
        Json(await _service.LoadAsync(Ctx(), task, carton, null, ct));

    [HttpPost("Scan")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> Scan([FromBody] ScanBody b, CancellationToken ct) =>
        Json(await _service.ScanAsync(Ctx(), b.Task, b.Carton, b.Value ?? "", b.SerialFor, ct));

    [HttpPost("OpenCarton")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> OpenCarton([FromBody] TaskBody b, CancellationToken ct) =>
        Json(await _service.OpenCartonAsync(Ctx(), b.Task, b.Box, ct));

    [HttpPost("ChangeBox")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> ChangeBox([FromBody] CartonBody b, CancellationToken ct) =>
        b.Box is { } box ? Json(await _service.ChangeBoxAsync(Ctx(), b.Carton, box, ct)) : BadRequest();

    [HttpPost("CloseCarton")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> CloseCarton([FromBody] CartonBody b, CancellationToken ct) =>
        Json(await _service.CloseCartonAsync(Ctx(), b.Carton, b.Weight, ct));

    [HttpPost("Reopen")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> Reopen([FromBody] CartonBody b, CancellationToken ct) =>
        Json(await _service.ReopenCartonAsync(Ctx(), b.Carton, ct));

    [HttpPost("Adjust")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> Adjust([FromBody] CartonBody b, CancellationToken ct) =>
        b.Line is { } line ? Json(await _service.AdjustItemAsync(Ctx(), b.Carton, line, b.Delta, b.Serial, ct)) : BadRequest();

    [HttpPost("CloseOrder")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> CloseOrder([FromBody] TaskBody b, CancellationToken ct) =>
        Json(await _service.CloseOrderAsync(Ctx(), b.Task, b.Reason, ct));

    [HttpPost("Reactivate")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> Reactivate([FromBody] ReactivateBody b, CancellationToken ct) =>
        Json(await _service.ReactivateSerialAsync(Ctx(), b.Task, b.Serial, b.Kind, b.Reason,
            await Can("INVENTORY.SERIAL_REACTIVATE", PermissionAction.Edit, ct), ct));

    [HttpPost("Printed")]
    [RequirePermission("OUTBOUND.PACKS", PermissionAction.Edit)]
    public async Task<IActionResult> Printed([FromBody] CartonBody b, CancellationToken ct)
    {
        await _service.MarkPrintedAsync(Ctx(), b.Carton, b.What ?? "print", ct);
        return NoContent();
    }

    [HttpGet("Cartons")]
    public async Task<IActionResult> Cartons(Guid task, int? before, string? q, CancellationToken ct) =>
        Json(await _service.GetCartonsAsync(TenantId, task, before, q, ct));

    [HttpGet("Serial")]
    public async Task<IActionResult> Serial(string? no, CancellationToken ct)
    {
        ViewData["WmsNav"] = "serial";
        ViewBag.No = no?.Trim();
        if (string.IsNullOrWhiteSpace(no)) return View();
        var (serial, history, others) = await _service.GetSerialHistoryAsync(TenantId, no, ct);
        ViewBag.Serial = serial;
        ViewBag.History = history;
        ViewBag.Others = others;
        return View();
    }

    private async Task<bool> Can(string function, string action, CancellationToken ct) =>
        _user.UserId is { } uid && await _permissions.HasPermissionAsync(uid, TenantId, function, action, ct);

    private void SetCookie(string name, string value) =>
        Response.Cookies.Append(name, value, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, IsEssential = true, Expires = DateTimeOffset.UtcNow.AddDays(30),
            Secure = Request.IsHttps,
        });
}
