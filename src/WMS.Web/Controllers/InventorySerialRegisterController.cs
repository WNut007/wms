using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Serials;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Legacy-stock serial registration (Nut007 2026-12-18): when a Storer/SKU switches to serial Required / Strict while stock
// is already on hand and the user chose "Scan" for old stock (InventoryPolicies.SerialLegacy), the old units get their
// serials here, one stock slot (owner + SKU + location + lot) at a time, with the same scan panel as receive / pick.
//   GET  /Inventory/SerialRegister            page
//   GET  Data?tab=all|missing|done&q=          slots + counts
//   GET  Serials/{stockId}                     panel list
//   POST Serials/{stockId}  /Remove            scan (idempotent) / remove
[Authorize]
[Route("Inventory/SerialRegister")]
[RequirePermission("INVENTORY.ADJUSTMENTS", PermissionAction.View)]
public sealed class InventorySerialRegisterController : Controller
{
    private readonly ISerialRegisterRepositoryFactory _repo;
    private readonly ISerialScanService _serials;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventorySerialRegisterController(ISerialRegisterRepositoryFactory repo, ISerialScanService serials, ITenantContext tenant, ICurrentUser user)
    {
        _repo = repo; _serials = serials; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private Guid UserId => _user.UserId ?? Guid.Empty;

    [HttpGet("")]
    public IActionResult Index()
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Inventory/SerialRegister.cshtml");
    }

    private static int Need(SerialSlotRow s) => (int)Math.Floor(s.OnHand);

    private static readonly Dictionary<string, Func<SerialSlotRow, bool>> Tabs = new()
    {
        ["all"] = _ => true, ["missing"] = s => s.Registered < Need(s), ["done"] = s => s.Registered >= Need(s),
    };

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? tab, string? q, CancellationToken ct)
    {
        var all = Wh == Guid.Empty ? new List<SerialSlotRow>() : (await _repo.For(TenantId).ListSlotsAsync(Wh, q, ct)).ToList();
        var rows = all.Where(Tabs.TryGetValue(tab ?? "all", out var f) ? f : Tabs["all"]).ToList();
        return Json(new
        {
            items = rows.Select(s => new
            {
                id = s.StockId, owner = s.OwnerCode, code = s.ProductCode, name = s.ProductName ?? "", loc = s.LocationCode,
                lot = s.LotNumber ?? "", onHand = s.OnHand, need = Need(s), have = s.Registered,
            }),
            total = rows.Count, page = 1, pageSize = Math.Max(1, rows.Count), totalPages = 1,
            counts = Tabs.Select(t => new { status = t.Key, count = all.Count(t.Value) }),
            units = new { need = all.Sum(Need), have = all.Sum(s => Math.Min(s.Registered, Need(s))) },
        });
    }

    public sealed record SerialBody(List<string>? Serials, string? DeviceId);

    [HttpGet("Serials/{stockId:guid}")]
    public async Task<IActionResult> Serials(Guid stockId, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var slot = await repo.GetSlotAsync(stockId, ct);
        if (slot is null) return NotFound(new { error = "ไม่พบสต็อกช่องนี้" });
        var rows = await repo.ListSerialsAsync(slot, ct);
        return Json(new { rows = rows.Select(r => new { sn = r.SerialNo, at = r.At, by = r.By, w = r.Removable ? null : "ใช้งานแล้ว ลบไม่ได้" }) });
    }

    [HttpPost("Serials/{stockId:guid}")]
    [RequirePermission("INVENTORY.ADJUSTMENTS", PermissionAction.Edit)]
    public async Task<IActionResult> Scan(Guid stockId, [FromBody] SerialBody body, CancellationToken ct)
    {
        try { return Json(await _serials.RegisterScanAsync(TenantId, stockId, body.Serials ?? new(), body.DeviceId, UserId, ct)); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    [HttpPost("Serials/{stockId:guid}/Remove")]
    [RequirePermission("INVENTORY.ADJUSTMENTS", PermissionAction.Edit)]
    public async Task<IActionResult> Remove(Guid stockId, [FromBody] SerialBody body, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var slot = await repo.GetSlotAsync(stockId, ct);
        if (slot is null) return NotFound(new { error = "ไม่พบสต็อกช่องนี้" });
        var n = await repo.RemoveAsync(slot, body.Serials, ct);
        var after = await repo.GetSlotAsync(stockId, ct);
        return Json(new { removed = n, count = after?.Registered ?? 0 });
    }
}
