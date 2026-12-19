using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Flow;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

public sealed partial class InventoryFlowController
{
    // ======================= Move docs =======================
    [HttpGet("Moves"), RequirePermission(PStock, PermissionAction.View)]
    public IActionResult Moves() => View("~/Views/Inventory/Moves.cshtml");

    [HttpGet("Moves/Data"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> MovesData(string tab = "all", string? q = null, string? type = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => await Repo.GetMovesAsync(Wh, new FlowFilter(tab, q, page, size, null, type), ct));

    [HttpGet("Moves/Get/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> MovesGet(Guid id, CancellationToken ct) =>
        await Repo.GetMoveAsync(Wh, id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบใบย้าย" });

    [HttpGet("Moves/History/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> MovesHistory(Guid id, CancellationToken ct) => Json(await History("inventory.MoveDocs", id, ct));

    [HttpGet("Moves/Pick"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> MovesPick(string? q, bool lpn = false, Guid? ex = null, CancellationToken ct = default) =>
        Run(async () => await Repo.PickAsync(Wh, q, lpn, ex, ct));

    [HttpGet("Moves/Users"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> MovesUsers(CancellationToken ct) => Run(async () => await Repo.GetUsersAsync(ct));

    public sealed record MoveSaveBody(Guid? Id, MoveHead Head, List<MoveLineRow> Lines);

    [HttpPost("Moves/Save"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> MovesSave([FromBody] MoveSaveBody b, CancellationToken ct) =>
        Run(async () => new { id = await Repo.SaveMoveAsync(Wh, b.Id, b.Head, b.Lines ?? new(), _user.UserId, ct) });

    // Confirm from the desk (the scan app does the same line by line): every open line is moved for real.
    // Stops at the first line that fails; lines already moved stay moved and the doc stays "กำลังย้าย".
    [HttpPost("Moves/Confirm/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> MovesConfirm(Guid id, CancellationToken ct) => Run(async () =>
    {
        var lines = await Repo.GetOpenLinesAsync(Wh, id, ct);
        if (lines.Count == 0) throw new InvalidOperationException("ใบย้ายนี้ไม่มีรายการที่รอย้าย");
        var done = 0;
        foreach (var l in lines)
        {
            try
            {
                var note = l.MoveNumber;
                if (l.PalletId is { } p) await _moves.MoveLpnAsync(TenantId, p, l.ToLocationId, note, _user.UserId, ct, "MoveDocLine", l.Id);
                else await _moves.MoveAsync(TenantId, new MoveBalanceRequest(l.FromStockId!.Value, l.Quantity, l.ToLocationId, LpnPalletMode.Loose), note, _user.UserId, ct, "MoveDocLine", l.Id);
                await Repo.MarkLineDoneAsync(l.Id, l.Quantity, _user.UserId, ct);
                done++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Microsoft.Data.SqlClient.SqlException)
            {
                throw new InvalidOperationException($"ย้ายแล้ว {done} จาก {lines.Count} รายการ · รายการถัดไปย้ายไม่ได้: {ex.Message}");
            }
        }
        return new { done, status = await Repo.FinishMoveAsync(id, _user.UserId, ct) };
    });

    public sealed record ReasonBody(string? Reason);

    [HttpPost("Moves/Cancel/{id:guid}"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> MovesCancel(Guid id, [FromBody] ReasonBody b, CancellationToken ct) => Run(async () =>
    {
        if (!await Repo.CancelMoveAsync(Wh, id, Need(b.Reason), _user.UserId, ct)) throw new InvalidOperationException("ยกเลิกได้เฉพาะใบที่ยังย้ายไม่เสร็จ");
        return new { id };
    });

    public sealed record IdsBody(List<Guid> Ids, string? Reason);

    [HttpPost("Moves/BulkCancel"), RequirePermission(PStock, PermissionAction.Edit)]
    public Task<IActionResult> MovesBulkCancel([FromBody] IdsBody b, CancellationToken ct) => Run(async () =>
    {
        var why = Need(b.Reason);
        var done = 0;
        foreach (var id in (b.Ids ?? new()).Distinct()) if (await Repo.CancelMoveAsync(Wh, id, why, _user.UserId, ct)) done++;
        return new { done };
    });

    [HttpGet("Moves/Export"), RequirePermission(PStock, PermissionAction.Export)]
    public async Task<IActionResult> MovesExport(string tab = "all", string? q = null, string? type = null, CancellationToken ct = default)
    {
        var p = await Repo.GetMovesAsync(Wh, new FlowFilter(tab, q, 1, WMS.DAL.Common.ExportLimit.Max, null, type), ct);
        return Xlsx("Moves", new[] { "เลขที่", "ชนิด", "สถานะ", "รายการ", "จำนวน", "จาก", "ไป", "ผู้ย้าย", "สร้างเมื่อ", "เสร็จเมื่อ", "เหตุผล" }, p,
            x => new object?[] { x.No, x.Type, x.Status, x.Lines, x.Qty, x.From, x.To, x.Who, Bkk(x.Created), Bkk(x.Done), x.Reason });
    }

    // ======================= Movement history (ledger) =======================
    [HttpGet("History"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> Ledger(CancellationToken ct)
    {
        ViewBag.Owners = _user.WarehouseId is { } wh ? await Repo.GetOwnerCodesAsync(wh, ct) : Array.Empty<string>();
        return View("~/Views/Inventory/History.cshtml");
    }

    private static int Days(string? range) => range switch { "0" => 0, "30" => 30, "90" => 90, _ => 7 };

    [HttpGet("History/Data"), RequirePermission(PStock, PermissionAction.View)]
    public Task<IActionResult> LedgerData(string tab = "all", string? q = null, string? type = null, string? range = "7", string? owner = null, int page = 1, int size = 50, CancellationToken ct = default) =>
        Run(async () => await Repo.GetLedgerAsync(Wh, new FlowFilter(tab, q, page, size, owner, type, Days(range)), ct));

    [HttpGet("History/Get/{id:guid}"), RequirePermission(PStock, PermissionAction.View)]
    public async Task<IActionResult> LedgerGet(Guid id, CancellationToken ct) =>
        await Repo.GetLedgerRowAsync(Wh, id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบรายการ" });

    [HttpGet("History/Export"), RequirePermission(PStock, PermissionAction.Export)]
    public async Task<IActionResult> LedgerExport(string tab = "all", string? q = null, string? type = null, string? range = "7", string? owner = null, CancellationToken ct = default)
    {
        var p = await Repo.GetLedgerAsync(Wh, new FlowFilter(tab, q, 1, WMS.DAL.Common.ExportLimit.Max, owner, type, Days(range)), ct);
        return Xlsx("Movements", new[] { "เวลา", "งาน", "เอกสาร", "SKU", "สินค้า", "หน่วย", "Storer", "ล็อต", "LPN", "จาก", "ไป", "จำนวน", "คงเหลือหลังทำ", "โดย", "หมายเหตุ" }, p,
            x => new object?[] { Bkk(x.At), x.Type, x.Doc, x.Sku, x.Name, x.Uom, x.Owner, x.Lot, x.Lpn, x.From, x.To, x.Qty, x.Bal, x.By, x.Note });
    }
}
