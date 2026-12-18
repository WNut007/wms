using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Drafts;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Order entry grid. Lines are saved to a server-side draft as they are typed, so the grid pages on the
// server (50 a page) and nothing is lost when the tab closes (?draft= in the URL resumes it).
//   POST /Oms/Orders/Drafts                         start a draft → { id }
//   GET  /Oms/Orders/Drafts/Open                    my open drafts (resume list)
//   GET  /Oms/Orders/Drafts/{id}                    header JSON + totals
//   POST /Oms/Orders/Drafts/{id}/Header             save the header (recipient, dates, ...) as JSON
//   POST /Oms/Orders/Drafts/{id}/Discard
//   GET  /Oms/Orders/Drafts/{id}/Lines?page&size&q&order=new|seq
//   POST /Oms/Orders/Drafts/{id}/Lines              add (beforeLineId = insert above that line)
//   POST /Oms/Orders/Drafts/{id}/Edit               patch one or many lines → rows + before values (undo)
//   POST /Oms/Orders/Drafts/{id}/Restore            write back "before" values (undo of an edit)
//   POST /Oms/Orders/Drafts/{id}/Duplicate | Delete | Undelete | Move
//   POST /Oms/Orders/Drafts/{id}/Submit             header in, one order per delivery point out
//   GET  /Oms/Orders/DeliveryPoints                 the Owner's active delivery points (ภาค → สาขา)
// Every call works on the Owner in the top bar; the repository filters by that Owner and the draft id.
public sealed partial class OmsOrdersController
{
    [HttpPost("Drafts")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftStart([FromServices] IOrderDraftService drafts, [FromBody] JsonElement? header, CancellationToken ct) =>
        DraftCall(async owner => Json(new { id = await drafts.StartAsync(_tenant.RequireTenantId(), owner, HeaderText(header), _user.UserId, ct) }));

    [HttpGet("Drafts/Open")]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftOpen(CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var list = await _repos.OrderDrafts(_tenant.RequireTenantId()).GetOpenDraftsAsync(owner, _user.UserId, 10, ct);
            return Json(list.Select(d => new { id = d.Id, lines = d.LineCount, recipient = d.RecipientName, at = d.UpdatedAt ?? d.CreatedAt }));
        });

    [HttpGet("Drafts/{id:guid}")]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftGet(Guid id, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var repo = _repos.OrderDrafts(_tenant.RequireTenantId());
            var d = await repo.GetDraftAsync(owner, id, ct);
            if (d is null) return NotFound();
            var totals = await repo.GetTotalsAsync(owner, id, ct);
            return Json(new { id = d.Id, status = d.Status, header = d.HeaderJson, totals = TotalsJson(totals) });
        });

    [HttpPost("Drafts/{id:guid}/Header")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftHeader([FromServices] IOrderDraftService drafts, Guid id, [FromBody] JsonElement? header, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            await drafts.SaveHeaderAsync(_tenant.RequireTenantId(), owner, id, HeaderText(header), _user.UserId, ct);
            return Json(new { ok = true });
        });

    [HttpPost("Drafts/{id:guid}/Discard")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftDiscard([FromServices] IOrderDraftService drafts, Guid id, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            await drafts.DiscardAsync(_tenant.RequireTenantId(), owner, id, _user.UserId, ct);
            return Json(new { ok = true });
        });

    [HttpGet("Drafts/{id:guid}/Lines")]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftLines([FromServices] IOrderDraftService drafts, Guid id, int page = 1, int size = 50, string? q = null,
        string? order = "new", CancellationToken ct = default) =>
        DraftCall(async owner =>
        {
            var p = await drafts.GetPageAsync(_tenant.RequireTenantId(), owner, id, q, order != "seq", page, size, ct);
            return Json(new { rows = p.Rows.Select(RowJson), filtered = p.Filtered, totals = TotalsJson(p.Totals) });
        });

    public sealed record DraftAddBody(Guid? ProductId, string? ProductCode, Guid? UomId, decimal Quantity, decimal? UnitPrice,
        decimal LineDiscount, Guid? DeliveryPointId, long? BeforeLineId, Dictionary<string, string?>? Lot = null);

    [HttpPost("Drafts/{id:guid}/Lines")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftAdd([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftAddBody body, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var input = new DraftLineInput(body.ProductId, body.ProductCode, body.UomId, body.Quantity, body.UnitPrice, body.LineDiscount, body.DeliveryPointId, body.Lot);
            return ChangeJson(await drafts.AddLineAsync(_tenant.RequireTenantId(), owner, id, input, body.BeforeLineId, _user.UserId, ct));
        });

    public sealed record DraftEditBody(long[] Ids, decimal? Quantity, Guid? UomId, string? UomCode, decimal? UnitPrice,
        decimal? LineDiscount, Guid? DeliveryPointId, bool ClearDeliveryPoint, Dictionary<string, string?>? Lot = null);

    [HttpPost("Drafts/{id:guid}/Edit")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftEdit([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftEditBody body, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var patch = new DraftLinePatch(body.Quantity, body.UomId, body.UomCode, body.UnitPrice, body.LineDiscount, body.DeliveryPointId, body.ClearDeliveryPoint, body.Lot);
            var r = await drafts.EditAsync(_tenant.RequireTenantId(), owner, id, body.Ids ?? Array.Empty<long>(), patch, _user.UserId, ct);
            return Json(new { rows = r.Change.Rows.Select(RowJson), totals = TotalsJson(r.Change.Totals), before = r.Before, skipped = r.Skipped });
        });

    [HttpPost("Drafts/{id:guid}/Restore")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftRestore([FromServices] IOrderDraftService drafts, Guid id, [FromBody] OrderDraftLineValues[] values, CancellationToken ct) =>
        DraftCall(async owner => ChangeJson(await drafts.RestoreValuesAsync(_tenant.RequireTenantId(), owner, id, values ?? Array.Empty<OrderDraftLineValues>(), _user.UserId, ct)));

    public sealed record DraftIdsBody(long[] Ids);

    [HttpPost("Drafts/{id:guid}/Duplicate")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftDuplicate([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftIdsBody body, CancellationToken ct) =>
        DraftCall(async owner => ChangeJson(await drafts.DuplicateAsync(_tenant.RequireTenantId(), owner, id, body.Ids ?? Array.Empty<long>(), _user.UserId, ct)));

    [HttpPost("Drafts/{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftDelete([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftIdsBody body, CancellationToken ct) =>
        DraftCall(async owner => ChangeJson(await drafts.SetDeletedAsync(_tenant.RequireTenantId(), owner, id, body.Ids ?? Array.Empty<long>(), true, _user.UserId, ct)));

    [HttpPost("Drafts/{id:guid}/Undelete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftUndelete([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftIdsBody body, CancellationToken ct) =>
        DraftCall(async owner => ChangeJson(await drafts.SetDeletedAsync(_tenant.RequireTenantId(), owner, id, body.Ids ?? Array.Empty<long>(), false, _user.UserId, ct)));

    public sealed record DraftMoveBody(long LineId, long? BeforeLineId);

    [HttpPost("Drafts/{id:guid}/Move")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftMove([FromServices] IOrderDraftService drafts, Guid id, [FromBody] DraftMoveBody body, CancellationToken ct) =>
        DraftCall(async owner => ChangeJson(await drafts.MoveAsync(_tenant.RequireTenantId(), owner, id, body.LineId, body.BeforeLineId, _user.UserId, ct)));

    [HttpPost("Drafts/{id:guid}/Submit")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public Task<IActionResult> DraftSubmit([FromServices] IOrderDraftService drafts, Guid id, [FromBody] OmsCreateOrderInput header, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            header.Lines = new();
            var r = await drafts.SubmitAsync(_tenant.RequireTenantId(), owner, id, header.ToRequest(owner, DateTime.UtcNow), _user.UserId, ct);
            return Json(new
            {
                ok = r.Ok,
                orders = r.Orders.Select(o => new { id = o.Id, number = o.Number, point = o.DeliveryPoint, lines = o.Lines }),
                problems = r.Problems.Select(p => new { field = p.Field, message = p.Message, lineId = p.LineId, lineNo = p.LineNo }),
            });
        });

    // Lot columns of the order grid: the Storer's default lot template, fields open for order lines
    // (OutboundMode Optional / Required). A product with its own template is checked against that one on save.
    [HttpGet("LotColumns")]
    public Task<IActionResult> LotColumns([FromServices] WMS.BLL.Services.Inventory.ILotAttributeRulesService lots, CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var fields = await lots.GetFieldsAsync(_tenant.RequireTenantId(), owner, Guid.Empty, ct);
            return Json(fields.Where(f => f.OutboundMode is "Optional" or "Required").Select(f => new
            {
                key = f.FieldKey, label = f.Label, type = WMS.Common.Inventory.LotCriteria.IsDateKey(f.FieldKey) ? "Date" : f.DataType,
                list = string.IsNullOrEmpty(f.ListValues) ? Array.Empty<string>() : f.ListValues.Split('|', StringSplitOptions.TrimEntries),
                pattern = f.Pattern, max = f.MaxLength, required = f.OutboundMode == "Required",
            }));
        });

    [HttpGet("DeliveryPoints")]
    public Task<IActionResult> DeliveryPointsJson(CancellationToken ct) =>
        DraftCall(async owner =>
        {
            var list = await _repos.OrderDrafts(_tenant.RequireTenantId()).GetDeliveryPointsAsync(owner, true, ct);
            return Json(list.Select(p => new { id = p.Id, region = p.Region, name = p.Name, code = p.Code, recipient = p.RecipientName,
                address = string.Join(" ", new[] { p.AddressLine, p.SubDistrictName, p.DistrictName, p.ProvinceName, p.PostalCode }.Where(s => !string.IsNullOrWhiteSpace(s))) }));
        });

    // Owner check + the two "your input is wrong" exceptions mapped to 400 / 409 with a Thai message for a toast.
    private async Task<IActionResult> DraftCall(Func<Guid, Task<IActionResult>> body)
    {
        var owner = await _owner.GetCurrentAsync(HttpContext.RequestAborted);
        if (owner is null) return BadRequest(new { error = "เลือกเจ้าของสินค้าก่อน" });
        try { return await body(owner.Id); }
        catch (DraftClosedException e) { return Conflict(new { error = e.Message, closed = true }); }
        catch (DraftInputException e) { return BadRequest(new { error = e.Message }); }
    }

    private static string? HeaderText(JsonElement? header) =>
        header is { ValueKind: JsonValueKind.Object } h ? h.GetRawText() : null;

    private IActionResult ChangeJson(DraftChange c) => Json(new { rows = c.Rows.Select(RowJson), totals = TotalsJson(c.Totals) });

    private static object RowJson(OrderDraftLineRow r) => new
    {
        id = r.Id, no = r.LineNo, seq = r.Seq, productId = r.ProductId, code = r.ProductCode, name = r.ItemName,
        uomId = r.UomId, uom = r.UomCode, qty = r.Quantity, price = r.UnitPrice, disc = r.LineDiscount, kg = r.WeightKg, point = r.DeliveryPointId,
        lot = WMS.Common.Inventory.LotCriteria.Parse(r.LotCriteria),
        kind = r.LineKind, parent = r.ParentLineId, sub = r.SubNo, per = r.QtyPerKit, share = r.PriceShare,
    };

    private static object TotalsJson(OrderDraftTotals t) => new { lines = t.Lines, qty = t.Quantity, kg = t.WeightKg, noKg = t.NoWeight, amount = t.Amount };
}
