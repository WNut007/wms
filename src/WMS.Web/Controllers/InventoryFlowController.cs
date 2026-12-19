using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Inventory;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Flow;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Stock flow screens of the signed-in warehouse (approved mockups 3xx, migration 098).
//   /Inventory/Lots     ล็อต / LPN: lot attributes, hold / release, split LPN, move whole LPN
//   /Inventory/Moves    ใบย้ายสต็อก (inventory.MoveDocs): item / LPN / replen / consolidate, confirm = real stock move
//   /Inventory/History  ความเคลื่อนไหว: inventory.StockMovements ledger with balance after
[Authorize]
[Route("Inventory")]
[AutoValidateAntiforgeryToken]
public sealed partial class InventoryFlowController : Controller
{
    private const string PLot = "INVENTORY.LOTS", PLpn = "INVENTORY.PALLETS", PStock = "INVENTORY.STOCK";
    private readonly IInventoryFlowRepositoryFactory _flow;
    private readonly ILotRepositoryFactory _lots;
    private readonly IPalletRepositoryFactory _lpns;
    private readonly IStockMoveService _moves;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryFlowController(IInventoryFlowRepositoryFactory flow, ILotRepositoryFactory lots, IPalletRepositoryFactory lpns,
        IStockMoveService moves, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _flow = flow; _lots = lots; _lpns = lpns; _moves = moves; _audit = audit; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private IInventoryFlowRepository Repo => _flow.For(TenantId);
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = Th(ex.Message) }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number >= 50000) { return BadRequest(new { error = Th(ex.Message) }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547) { return BadRequest(new { error = "ทำไม่ได้: จำนวนไม่พอ หรือเกินความจุของช่องปลายทาง" }); }
    }

    // stock primitives raise English messages; operators read Thai
    private static readonly (System.Text.RegularExpressions.Regex Re, string Th)[] Msgs =
    {
        (new(@"^Location (\S+) allows only one product"), "ช่อง $1 เก็บได้สินค้าเดียว (SKU เดียว)"),
        (new(@"^Location (\S+) holds at most (\S+) ID"), "ช่อง $1 วาง LPN ได้ไม่เกิน $2"),
        (new(@"^Location (\S+) holds at most (\S+)"), "ช่อง $1 จุได้ไม่เกิน $2"),
        (new(@"^Location (\S+) weight limit is (\S+)"), "ช่อง $1 รับน้ำหนักได้ไม่เกิน $2 กก."),
        (new(@"^Location (\S+) volume limit is (\S+)"), "ช่อง $1 ปริมาตรเต็มแล้ว"),
        (new(@"^Insufficient quantity|^Quantity exceeds|available"), "จำนวนที่ย้ายได้ไม่พอ (หักที่จองแล้ว)"),
        (new(@"^Part of an LPN cannot keep the same ID"), "ย้ายบางส่วนของ LPN ไปช่องอื่นโดยใช้ LPN เดิมไม่ได้ · ย้ายทั้ง LPN หรือย้ายแบบไม่มี LPN"),
        (new(@"^Nothing would change|^Destination location must differ|already in that bin"), "ปลายทางเป็นช่องเดิม"),
        (new(@"^An LPN cannot be nested"), "ซ้อน LPN เข้าตัวเองไม่ได้"),
        (new(@"not found\.?$"), "ไม่พบข้อมูล (อาจถูกย้ายหรือใช้หมดแล้ว)"),
        (new(@"^This stock record has no lot"), "สต็อกนี้ไม่มีล็อตให้แยก"),
        (new(@"^Location is busy"), "ช่องนี้กำลังถูกใช้งาน ลองใหม่อีกครั้ง"),
    };
    internal static string Th(string msg)
    {
        foreach (var (re, th) in Msgs)
        {
            var m = re.Match(msg);
            if (m.Success) return th.Contains('$') ? m.Result(th) : th;
        }
        return msg;
    }

    private Task<IReadOnlyList<ChangeLogRow>> History(string type, Guid id, CancellationToken ct) =>
        _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: type, EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct);

    private static bool TryKey(string? id, char kind, out Guid g)
    {
        g = Guid.Empty;
        return id is { Length: > 2 } && id[0] == kind && id[1] == ':' && Guid.TryParse(id[2..], out g);
    }

    private static string Need(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new ArgumentException("ใส่เหตุผลอย่างน้อย 3 ตัวอักษร");
        return reason.Trim();
    }

    private FileContentResult Xlsx<T>(string sheet, string[] head, IEnumerable<T> rows, Func<T, object?[]> cells)
    {
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add(sheet);
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            var c = cells(x);
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{sheet}-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }

    private static DateTime? Bkk(DateTime? d) => d?.AddHours(7);

    // ======================= Lots + LPN =======================
    [HttpGet("Lots"), RequirePermission(PLot, PermissionAction.View)]
    public async Task<IActionResult> Lots(CancellationToken ct)
    {
        ViewBag.Owners = _user.WarehouseId is { } wh ? await Repo.GetOwnerCodesAsync(wh, ct) : Array.Empty<string>();
        return View("~/Views/Inventory/Lots.cshtml");
    }

    [HttpGet("Lots/Data"), RequirePermission(PLot, PermissionAction.View)]
    public Task<IActionResult> LotsData(string view = "lot", string tab = "all", string? q = null, string? owner = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => view == "lpn"
            ? await Repo.GetLpnsAsync(Wh, new FlowFilter(tab, q, page, size, owner), ct)
            : await Repo.GetLotsAsync(Wh, new FlowFilter(tab, q, page, size, owner), ct));

    [HttpGet("Lots/Get"), RequirePermission(PLot, PermissionAction.View)]
    public async Task<IActionResult> LotsGet(string id, CancellationToken ct)
    {
        if (TryKey(id, 'P', out var p)) return await Repo.GetLpnAsync(Wh, p, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบ LPN" });
        if (TryKey(id, 'L', out var l)) return await Repo.GetLotAsync(Wh, l, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบล็อต" });
        return NotFound(new { error = "ไม่พบรายการ" });
    }

    [HttpGet("Lots/History"), RequirePermission(PLot, PermissionAction.View)]
    public async Task<IActionResult> LotsHistory(string id, CancellationToken ct)
    {
        if (TryKey(id, 'P', out var p)) return Json(await History("inventory.Pallets", p, ct));
        if (TryKey(id, 'L', out var l)) return Json(await History("inventory.Lots", l, ct));
        return Json(Array.Empty<object>());
    }

    public sealed record LotSaveBody(string Id, LotSave Head);

    [HttpPost("Lots/Save"), RequirePermission(PLot, PermissionAction.Edit)]
    public Task<IActionResult> LotsSave([FromBody] LotSaveBody body, CancellationToken ct) => Run(async () =>
    {
        if (!TryKey(body.Id, 'L', out var lot)) throw new ArgumentException("บันทึกได้เฉพาะข้อมูลล็อต");
        var h = body.Head;
        if (h.Mfg is { } m && h.Exp is { } e && e < m) throw new ArgumentException("วันหมดอายุต้องไม่ก่อนวันผลิต");
        await Repo.SaveLotAsync(lot, h, _user.UserId, ct);
        return new { id = body.Id };
    });

    public sealed record StatusBody(string Id, string To, string? Reason);

    // lot: Available (= Active) / Hold / Quarantine. LPN: Active / Hold.
    // A held lot is not allocated to new orders; reservations already made stay until someone releases them.
    [HttpPost("Lots/Status"), RequirePermission(PLot, PermissionAction.Edit)]
    public Task<IActionResult> LotsStatus([FromBody] StatusBody b, CancellationToken ct) => Run(async () =>
    {
        await SetStatus(b.Id, b.To, b.Reason, ct);
        return new { id = b.Id };
    });

    private async Task SetStatus(string id, string to, string? reason, CancellationToken ct)
    {
        var release = to is "Available" or "Active";
        if (TryKey(id, 'L', out var lot))
        {
            var st = release ? LotStatuses.Active : to is LotStatuses.Quarantine ? LotStatuses.Quarantine : LotStatuses.Hold;
            await _lots.For(TenantId).SetStatusAsync(lot, st, release ? null : Need(reason), _user.UserId, ct);
        }
        else if (TryKey(id, 'P', out var p))
        {
            if (await Repo.LpnPlaceAsync(Wh, p, ct) is null) throw new ArgumentException("ไม่พบ LPN ในคลังนี้");
            await _moves.SetLpnStatusAsync(TenantId, p, release ? LpnStatuses.Active : LpnStatuses.Hold, release ? null : Need(reason), _user.UserId, ct);
        }
        else throw new ArgumentException("ไม่พบรายการ");
    }

    public sealed record BulkBody(List<string> Ids, string Action, string? Reason);

    [HttpPost("Lots/Bulk"), RequirePermission(PLot, PermissionAction.Edit)]
    public Task<IActionResult> LotsBulk([FromBody] BulkBody b, CancellationToken ct) => Run(async () =>
    {
        if (b.Ids is not { Count: > 0 }) throw new ArgumentException("ยังไม่ได้เลือกรายการ");
        var to = b.Action == "hold" ? "Hold" : b.Action == "release" ? "Available" : throw new ArgumentException("คำสั่งไม่ถูกต้อง");
        if (to == "Hold") Need(b.Reason);
        var done = 0;
        foreach (var id in b.Ids.Distinct()) { await SetStatus(id, to, b.Reason, ct); done++; }
        return new { done };
    });

    public sealed record SplitBody(string Id, LpnSplit Split, string? Note);

    // new LPN of the chosen type on the given bin (default = where the source LPN is), then move each chosen quantity onto it
    [HttpPost("Lots/SplitLpn"), RequirePermission(PLpn, PermissionAction.Edit)]
    public Task<IActionResult> LotsSplitLpn([FromBody] SplitBody b, CancellationToken ct) => Run(async () =>
    {
        if (!TryKey(b.Id, 'P', out var src)) throw new ArgumentException("ไม่พบ LPN ต้นทาง");
        var lines = (b.Split.Lines ?? new()).Where(x => x.Qty > 0).ToList();
        if (lines.Count == 0) throw new ArgumentException("ใส่จำนวนที่จะแยกอย่างน้อย 1 รายการ");
        var place = await Repo.LpnPlaceAsync(Wh, src, ct) ?? throw new ArgumentException("ไม่พบ LPN ในคลังนี้");
        var loc = place.LocationId;
        if (!string.IsNullOrWhiteSpace(b.Split.ToLocation))
            loc = await Repo.FindLocationAsync(Wh, b.Split.ToLocation.Trim().ToUpperInvariant(), ct) ?? throw new ArgumentException($"ไม่พบตำแหน่ง {b.Split.ToLocation}");
        if (loc is null) throw new ArgumentException("ระบุตำแหน่งที่จะวาง LPN ใหม่");
        var type = LpnTypes.All.Contains(b.Split.LpnType) ? b.Split.LpnType : LpnTypes.Carton;
        // new LPN + its moves land together: a blocked move must not leave an empty LPN behind
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Required,
            new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var made = await _lpns.For(TenantId).CreateAsync(new LpnCreateRequest(type, place.OwnerId, Wh, loc, null, "LpnSplit", src), _user.UserId, ct);
        var note = string.IsNullOrWhiteSpace(b.Note) ? $"แยกจาก LPN ไป {made.Number}" : b.Note;
        foreach (var l in lines)
            await _moves.MoveAsync(TenantId, new MoveBalanceRequest(l.StockId, l.Qty, loc, LpnPalletMode.Target, made.Id), note, _user.UserId, ct, "LpnSplit", src);
        tx.Complete();
        return new { id = "P:" + made.Id, no = made.Number };
    });

    public sealed record MoveLpnBody(string Id, string To, string? Note);

    [HttpPost("Lots/MoveLpn"), RequirePermission(PLpn, PermissionAction.Edit)]
    public Task<IActionResult> LotsMoveLpn([FromBody] MoveLpnBody b, CancellationToken ct) => Run(async () =>
    {
        if (!TryKey(b.Id, 'P', out var p)) throw new ArgumentException("ไม่พบ LPN");
        if (await Repo.LpnPlaceAsync(Wh, p, ct) is null) throw new ArgumentException("ไม่พบ LPN ในคลังนี้");
        var to = await Repo.FindLocationAsync(Wh, (b.To ?? "").Trim().ToUpperInvariant(), ct) ?? throw new ArgumentException($"ไม่พบตำแหน่ง {b.To}");
        var rows = await _moves.MoveLpnAsync(TenantId, p, to, b.Note, _user.UserId, ct);
        return new { rows };
    });

    public sealed record SplitLotBody(Guid StockId, decimal Qty, string? NewLot, string Status, string? Reason);

    [HttpPost("Lots/SplitLot"), RequirePermission(PLot, PermissionAction.Edit)]
    public Task<IActionResult> LotsSplitLot([FromBody] SplitLotBody b, CancellationToken ct) => Run(async () =>
    {
        var st = b.Status is "Available" or "Active" ? LotStatuses.Active : b.Status == LotStatuses.Quarantine ? LotStatuses.Quarantine : LotStatuses.Hold;
        var r = await _moves.SplitLotAsync(TenantId, b.StockId, b.Qty, b.NewLot, st, Need(b.Reason), _user.UserId, ct);
        return new { id = "L:" + r.NewLotId, no = r.NewLotNumber };
    });

    [HttpGet("Lots/Export"), RequirePermission(PLot, PermissionAction.Export)]
    public async Task<IActionResult> LotsExport(string view = "lot", string tab = "all", string? q = null, string? owner = null, CancellationToken ct = default)
    {
        if (view == "lpn")
        {
            var p = await Repo.GetLpnsAsync(Wh, new FlowFilter(tab, q, 1, 500, owner), ct);
            return Xlsx("LPN", new[] { "LPN", "ชนิด", "ตำแหน่ง", "โซน", "สถานะ", "ล็อต", "Storer", "SKU", "จำนวน", "น้ำหนัก กก.", "สร้างเมื่อ" }, p.Items,
                x => new object?[] { x.No, x.Type, x.Loc, x.Zone, x.Status, x.Lot, x.Owner, x.Skus, x.Qty, x.Kg, Bkk(x.Created) });
        }
        var l = await Repo.GetLotsAsync(Wh, new FlowFilter(tab, q, 1, 500, owner), ct);
        return Xlsx("Lots", new[] { "ล็อต", "SKU", "สินค้า", "หน่วย", "Storer", "ผลิต", "หมดอายุ", "เหลือ (วัน)", "สถานะ", "คงเหลือ", "จองแล้ว", "ว่างจ่าย", "ช่อง", "LPN" }, l.Items,
            x => new object?[] { x.No, x.Sku, x.Name, x.Uom, x.Owner, x.Mfg, x.Exp, x.Left, x.Status, x.Qty, x.Alloc, x.Free, x.Locs, x.Lpns });
    }
}
