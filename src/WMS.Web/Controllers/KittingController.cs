using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inventory.Flow;
using WMS.DAL.Repositories.Inventory.Kitting;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /Inventory/Kitting ประกอบ / แยกชุด: kitting work orders of the signed-in warehouse (BOM step 4, migration 109).
[Authorize]
[Route("Inventory/Kitting")]
[AutoValidateAntiforgeryToken]
public sealed partial class KittingController : Controller
{
    private const string PStock = "INVENTORY.STOCK";
    private readonly IKitWorkOrderRepositoryFactory _repo;
    private readonly IKitWorkOrderService _svc;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly IKitSerialService _serials;
    private readonly IKitSerialRepositoryFactory _serialRepo;

    public KittingController(IKitWorkOrderRepositoryFactory repo, IKitWorkOrderService svc, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user,
        IKitSerialService serials, IKitSerialRepositoryFactory serialRepo)
    {
        _repo = repo; _svc = svc; _audit = audit; _tenant = tenant; _user = user; _serials = serials; _serialRepo = serialRepo;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private IKitWorkOrderRepository Repo => _repo.For(TenantId);
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private Guid? Me => _user.UserId;

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = InventoryFlowController.Th(ex.Message) }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number >= 50000) { return BadRequest(new { error = InventoryFlowController.Th(ex.Message) }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547) { return BadRequest(new { error = "ทำไม่ได้: จำนวนสต็อกไม่พอ หรือเกินความจุของตำแหน่งปลายทาง" }); }
    }

    [HttpGet(""), RequirePermission(PStock, PermissionAction.View)]
    public IActionResult Index() => View("~/Views/Inventory/Kitting.cshtml");

    [HttpGet("Data"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> Data(string tab = "open", string? q = null, string? type = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => await Repo.GetPageAsync(Wh, new FlowFilter(tab, q, page, size, null, type), ct));

    [HttpGet("Get/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        await Repo.GetAsync(Wh, id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบใบงาน" });

    [HttpGet("History/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: "inventory.KitWorkOrders", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpGet("Kits"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> Kits(string? q, CancellationToken ct) => Run(async () => await Repo.KitsAsync(Wh, q, ct));

    [HttpGet("Components/{kit:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> Components(Guid kit, CancellationToken ct) => Run(async () => await Repo.ComponentsAsync(Wh, kit, ct));

    public sealed record SaveBody(Guid? Id, KitWoSave Head);

    [HttpPost("Save"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Save([FromBody] SaveBody b, CancellationToken ct) =>
        Run(async () => new { id = await Repo.SaveAsync(Wh, b.Id, b.Head, Me, ct) });

    public sealed record ReleaseBody(decimal? Kits);

    [HttpPost("Release/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Release(Guid id, [FromBody] ReleaseBody? b, CancellationToken ct) =>
        Run(async () => { await _svc.ReleaseAsync(TenantId, Wh, id, Me, ct, b?.Kits); return new { id }; });

    // kitting v2: what free stock covers now (release dialog + "จองเพิ่ม")
    [HttpGet("ReservePlan/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> ReservePlan(Guid id, CancellationToken ct) => Run(async () => await _svc.PlanAsync(TenantId, Wh, id, ct));

    [HttpPost("TopUp/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> TopUp(Guid id, CancellationToken ct) =>
        Run(async () => new { id, added = await _svc.TopUpAsync(TenantId, Wh, id, Me, ct) });

    // kitting v2 step 4: pick parts to the station (desktop parts tab + /M/Pick "ใบงานประกอบ")
    [HttpGet("Picks/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> Picks(Guid id, CancellationToken ct) => Run(async () => new { rows = await Repo.PickListAsync(Wh, id, ct) });

    [HttpGet("PickQueue"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> PickQueue(CancellationToken ct) => Run(async () => new { rows = await Repo.PickQueueAsync(Wh, ct) });

    public sealed record PickBody(Guid AllocId, decimal? Qty);

    [HttpPost("Pick/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Pick(Guid id, [FromBody] PickBody b, CancellationToken ct) =>
        Run(async () => new { id, qty = await _svc.PickAsync(TenantId, Wh, id, b.AllocId, b.Qty, Me, ct) });

    public sealed record BatchBody(decimal Qty, Dictionary<Guid, decimal>? Scrap, string? Note);

    [HttpPost("Batch/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Batch(Guid id, [FromBody] BatchBody b, CancellationToken ct) =>
        Run(async () => await _svc.RecordBatchAsync(TenantId, Wh, id, new KitBatchRequest(b.Qty, b.Scrap, b.Note), Me, ct));

    public sealed record NoteBody(string? Note);

    [HttpPost("Close/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Close(Guid id, [FromBody] NoteBody b, CancellationToken ct) =>
        Run(async () => { await _svc.CloseAsync(TenantId, Wh, id, b.Note, Me, ct); return new { id }; });

    [HttpPost("Cancel/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] NoteBody b, CancellationToken ct) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(b.Note) || b.Note.Trim().Length < 3) throw new ArgumentException("ใส่เหตุผลอย่างน้อย 3 ตัวอักษร");
        await _svc.CancelAsync(TenantId, Wh, id, b.Note, Me, ct);
        return new { id };
    });

    [HttpGet("Export"), RequirePermission(PStock, PermissionAction.Export)]
    public async Task<IActionResult> Export(string tab = "open", string? q = null, string? type = null, CancellationToken ct = default)
    {
        var p = await Repo.GetPageAsync(Wh, new FlowFilter(tab, q, 1, 200, null, type), ct);
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("Kitting");
        var head = new[] { "เลขที่", "ประเภท", "สถานะ", "Storer", "ชุด SKU", "ชื่อชุด", "สั่ง", "ประกอบแล้ว", "สถานี", "กำหนด", "สร้างเมื่อ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in p.Items)
        {
            object?[] c = { x.No, x.Type, x.Status, x.Owner, x.Kit, x.KitName, x.Planned, x.Produced, x.Station, x.Due?.AddHours(7), x.Created.AddHours(7) };
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Kitting-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }
}
