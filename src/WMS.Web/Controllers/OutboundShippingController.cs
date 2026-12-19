using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Shipping + loading (Nut007 OK'd mockups 44-53, 2026-12-16):
//   Shipments  one per packed order: carrier, tracking, label, cartons, truck trip, handover, delivery result.
//   Loads      truck trips per carrier (pick-up) or own-truck route at a dock: scan cartons onto the truck,
//              close (seal), print manifest, driver signs -> orders shipped.
//   Docks      warehouse master data used by loads (OutboundShippingController.Docks.cs).
// Data: IShipLoadRepository (migration 20261216_046). All reads/writes are scoped to the signed-in warehouse.
[Authorize]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed partial class OutboundShippingController : Controller
{
    private readonly IShipLoadRepositoryFactory _repos;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OutboundShippingController(IShipLoadRepositoryFactory repos, ITenantContext tenant, ICurrentUser user)
    {
        _repos = repos; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;
    private Guid? UserId => _user.UserId;
    private string? WhCode => User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
    private IShipLoadRepository Repo => _repos.For(TenantId);
    private IActionResult Bad(string msg) => BadRequest(new { error = msg });
    private static DateTime Local(DateTime utc) => utc.AddHours(7);

    private async Task PageBagAsync(IShipLoadRepository r, CancellationToken ct)
    {
        ViewBag.WarehouseCode = WhCode;
        ViewBag.Carriers = await r.GetCarriersAsync(Wh, ct);
        ViewBag.Docks = (await r.ListDocksAsync(Wh, null, ct)).Where(d => d.IsActive && d.Type != "Receiving")
            .Select(d => new { id = d.Id, code = d.Code, name = d.Name }).ToList();
    }

    [HttpGet("Outbound/Shipments")]
    public async Task<IActionResult> Shipments(CancellationToken ct)
    {
        var r = Repo; await r.EnsureShipmentsAsync(Wh, ct); await PageBagAsync(r, ct);
        return View("~/Views/Outbound/Shipments.cshtml");
    }

    private static readonly Dictionary<string, string[]> STabs = new()
    {
        ["open"] = new[] { "Pending", "Ready", "Loading", "Loaded" }, ["label"] = new[] { "Pending" }, ["ready"] = new[] { "Ready" },
        ["truck"] = new[] { "Loading", "Loaded" }, ["shipped"] = new[] { "Shipped", "Delivered" }, ["problem"] = new[] { "Problem" },
    };

    internal static object ShipRow(ShipRowDto s) => new
    {
        id = s.Id, no = s.No, so = s.So, channelCode = s.ChannelCode ?? "MANUAL", channelName = s.ChannelName ?? "", customer = s.Customer ?? "",
        province = s.Province ?? "", carrier = s.Carrier ?? "", service = "", tracking = s.Tracking, label = s.LabelPrintedAt != null, cod = s.Cod,
        status = s.Status, packedAt = s.PackedAt, shipBy = s.ShipBy, shippedAt = s.ShippedAt, deliveredAt = s.DeliveredAt, problem = s.ProblemNote, notes = s.Notes,
        cartons = s.Cartons, loaded = s.Loaded, weight = s.Weight, loadId = s.LoadId, loadNo = s.LoadNo,
    };

    [HttpGet("Outbound/Shipments/Data")]
    public async Task<IActionResult> ShipData(string? tab, string? q, string? carrier, string? load, string? sort, int page = 1, int size = 50, CancellationToken ct = default)
    {
        size = Math.Clamp(size, 10, 200); page = Math.Max(1, page);
        var r = Repo; await r.EnsureShipmentsAsync(Wh, ct);
        var (rows, total, counts) = await r.ListShipAsync(new ShipFilter(Wh, tab is not null && STabs.TryGetValue(tab, out var st) ? st : null, q, carrier, load, sort ?? (tab is "shipped" or "problem" ? "-shipped" : null), page, size), ct);
        return Json(new
        {
            items = rows.Select(ShipRow), total, page, pageSize = size, totalPages = Math.Max(1, (total + size - 1) / size),
            counts = counts.Select(c => new { status = c.Status, count = c.Count }),
        });
    }

    [HttpGet("Outbound/Shipments/Get/{id:guid}")]
    public async Task<IActionResult> ShipGet(Guid id, CancellationToken ct)
    {
        var r = Repo; var s = await r.GetShipAsync(Wh, id, ct);
        if (s is null) return NotFound(new { error = "ไม่พบการจัดส่ง" });
        var cartons = await r.GetCartonsAsync(Wh, id, null, ct);
        var real = cartons.Where(c => c.Id != null).ToList();
        var ev = new List<(DateTime At, string? Who, string What)>
        {
            (s.PackedAt, s.PackedBy ?? "สถานีแพ็ก", real.Count > 0 ? $"แพ็กเสร็จ {real.Count} กล่อง · สร้างการจัดส่ง" : "แพ็กเสร็จ · สร้างการจัดส่ง"),
        };
        if (s.ReadyAt is { } ra) ev.Add((ra, "ระบบ", s.Tracking is null ? "พร้อมโหลด (รถบริษัท ไม่ใช้เลขพัสดุ)" : $"ได้เลขพัสดุ {s.Tracking} · พร้อมโหลด"));
        if (s.LabelPrintedAt is { } lp) ev.Add((lp, null, "พิมพ์ป้ายจ่าหน้า"));
        foreach (var c in real.Where(c => c.LoadedAt != null)) ev.Add((c.LoadedAt!.Value, c.LoadedBy, $"สแกน {c.No} ขึ้นรถ {s.LoadNo}"));
        if (s.ShippedAt is { } sh) ev.Add((sh, "คนขับ", $"เซ็นรับของ · ส่งมอบให้ {s.Carrier} แล้ว"));
        if (s.DeliveredAt is { } dv) ev.Add((dv, null, "ส่งถึงผู้รับแล้ว"));
        if (s.ProblemAt is { } pa) ev.Add((pa, null, "แจ้งปัญหา: " + s.ProblemNote));
        var trk = await r.GetTrackingEventsAsync(id, ct);
        return Json(new
        {
            id = s.Id, head = ShipRow(s), address = s.Address ?? "", phone = s.Phone ?? "",
            cartons = cartons.Select(c => new { id = c.Id, no = c.No, box = c.Box ?? (c.Id == null ? "ไม่ได้แพ็กที่สถานีแพ็ก" : ""), weight = c.Weight, dims = c.Dims ?? "", loadedAt = c.LoadedAt, loadedBy = c.LoadedBy }),
            events = ev.OrderBy(e => e.At).Select(e => new { at = e.At, who = e.Who, what = e.What }),
            tracking = trk.Select(t => new { at = t.OccurredAt, text = string.Join(" · ", new[] { t.Description ?? t.EventCode, t.Location }.Where(x => !string.IsNullOrWhiteSpace(x))) }),
        });
    }

    public sealed record IdsBody(List<Guid>? Ids, string? Carrier, Guid? LoadId);
    public sealed record TrackBody(Guid Id, string? Tracking);
    public sealed record DeliveryBody(Guid Id, bool Delivered, string? Note);

    [HttpPost("Outbound/Shipments/Save")]
    public async Task<IActionResult> ShipSave([FromBody] TrackBody b, CancellationToken ct)
    {
        var err = await Repo.SetTrackingAsync(Wh, b.Id, b.Tracking, UserId, ct);
        return err is null ? Json(new { id = b.Id }) : Bad(err);
    }

    [HttpPost("Outbound/Shipments/RequestTracking")]
    public async Task<IActionResult> RequestTracking([FromBody] IdsBody b, CancellationToken ct)
    {
        var ids = b.Ids ?? new();
        var n = ids.Count == 0 ? 0 : await Repo.RequestTrackingAsync(Wh, ids, UserId, ct);
        return Json(new { n, asked = ids.Count });
    }

    [HttpPost("Outbound/Shipments/Carrier")]
    public async Task<IActionResult> ChangeCarrier([FromBody] IdsBody b, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(b.Carrier)) return Bad("เลือกขนส่ง");
        var ids = b.Ids ?? new();
        var n = ids.Count == 0 ? 0 : await Repo.ChangeCarrierAsync(Wh, ids, b.Carrier, UserId, ct);
        return Json(new { n, asked = ids.Count });
    }

    [HttpPost("Outbound/Shipments/AddToLoad")]
    public async Task<IActionResult> AddToLoad([FromBody] IdsBody b, CancellationToken ct)
    {
        if (b.LoadId is not { } lid) return Bad("เลือกรอบรถ");
        var (n, err) = await Repo.AddToLoadAsync(Wh, lid, b.Ids ?? new(), UserId, ct);
        return err is null ? Json(new { n }) : Bad(err);
    }

    [HttpPost("Outbound/Shipments/Printed/{id:guid}")]
    public async Task<IActionResult> Printed(Guid id, CancellationToken ct)
    {
        await Repo.MarkLabelPrintedAsync(Wh, id, ct);
        return Json(new { ok = true });
    }

    [HttpPost("Outbound/Shipments/Delivery")]
    public async Task<IActionResult> Delivery([FromBody] DeliveryBody b, CancellationToken ct)
    {
        if (!b.Delivered && string.IsNullOrWhiteSpace(b.Note)) return Bad("ใส่รายละเอียดปัญหา");
        var err = await Repo.SetDeliveryAsync(Wh, b.Id, b.Delivered, b.Note, UserId, ct);
        return err is null ? Json(new { ok = true }) : Bad(err);
    }
}

public sealed record LoadManifest(string No, string? Wh, string Dock, string Carrier, string Plate, string Driver, string Phone, string? Seal, DateTime? CutOff, DateTime ClosedAt, List<LoadManifestLine> Lines);
public sealed record LoadManifestLine(string Carton, string So, string Tracking, string Customer, string Province, decimal Weight, decimal Cod, bool Loaded);
