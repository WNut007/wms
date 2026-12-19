using Microsoft.AspNetCore.Mvc;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.Web.Controllers;

// Docks (master.WarehouseDocks) of the signed-in warehouse: list -> pane -> save. Loads pick a dock;
// a dock shows "Occupied" while a load is loading / closed at it.
public sealed partial class OutboundShippingController
{
    [HttpGet("Outbound/Docks")]
    public IActionResult Docks()
    {
        ViewBag.WarehouseCode = WhCode;
        return View("~/Views/Outbound/Docks.cshtml");
    }

    private static object DockJson(DockRow d) => new
    {
        id = d.Id, code = d.Code, name = d.Name ?? "", type = d.Type, status = d.Status, capacity = d.Capacity, active = d.IsActive,
        openLoads = d.OpenLoads, currentLoad = d.CurrentLoad, loadsToday = d.LoadsToday, updatedAt = d.UpdatedAt ?? d.CreatedAt,
    };

    private static readonly Dictionary<string, Func<DockRow, bool>> DTabs = new()
    {
        ["all"] = _ => true, ["free"] = d => d.IsActive && d.Status == "Available", ["busy"] = d => d.IsActive && d.Status == "Occupied",
        ["maint"] = d => d.IsActive && d.Status == "Maintenance", ["off"] = d => !d.IsActive,
    };

    [HttpGet("Outbound/Docks/Data")]
    public async Task<IActionResult> DockData(string? tab, string? q, CancellationToken ct)
    {
        var all = await Repo.ListDocksAsync(Wh, q, ct);
        var rows = all.Where(DTabs.TryGetValue(tab ?? "all", out var f) ? f : DTabs["all"]).ToList();
        var counts = DTabs.Select(t => new { status = t.Key, count = all.Count(t.Value) });
        return Json(new { items = rows.Select(DockJson), total = rows.Count, page = 1, pageSize = Math.Max(1, rows.Count), totalPages = 1, counts });
    }

    [HttpGet("Outbound/Docks/Get/{id:guid}")]
    public async Task<IActionResult> DockGet(Guid id, CancellationToken ct)
    {
        var r = Repo; var d = await r.GetDockAsync(Wh, id, ct);
        if (d is null) return NotFound(new { error = "ไม่พบช่องโหลด" });
        var (loads, _, _) = await r.ListLoadAsync(new LoadFilter(Wh, null, null, null, id, 1, 20), ct);
        return Json(new { id = d.Id, head = DockJson(d), loads = loads.Select(LoadRow) });
    }

    public sealed record DockBody(Guid? Id, string? Code, string? Name, string? Type, string? Status, int? Capacity, bool Active);

    [HttpPost("Outbound/Docks/Save")]
    public async Task<IActionResult> DockSave([FromBody] DockBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return Bad("เลือกคลังก่อน");
        if (string.IsNullOrWhiteSpace(b.Code) || b.Code.Trim().Length > 20) return Bad("ใส่รหัสช่องโหลด (ไม่เกิน 20 ตัว)");
        var type = b.Type is "Shipping" or "Receiving" or "Both" ? b.Type : "Shipping";
        var status = b.Status is "Available" or "Occupied" or "Maintenance" ? b.Status : "Available";
        if (b.Capacity is < 0) return Bad("ความจุต้องไม่ติดลบ");
        var (id, err) = await Repo.SaveDockAsync(Wh, new DockRow
        {
            Id = b.Id ?? Guid.Empty, Code = b.Code, Name = b.Name, Type = type!, Status = status!, Capacity = b.Capacity, IsActive = b.Active,
        }, UserId, ct);
        return err is null ? Json(new { id }) : Bad(err);
    }
}
