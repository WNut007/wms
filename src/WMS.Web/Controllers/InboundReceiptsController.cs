using System.Transactions;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inbound;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Inventory;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Receive document page (approved mockups 28 / 29 / 30): list -> pane, modes "by PO" (F2 PO
// picker, pulls remaining lines, fill-all) and "blind" (reason required). Entry in Pack Key
// units, posted to stock in base units through IReceivingHeaderService (stock, movement log,
// PO line bumps, PO status), then the screen extras are stamped on the receipt.
[Authorize]
[Route("Inbound/Receipts")]
[RequirePermission("INBOUND.RECEIVING", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed partial class InboundReceiptsController : Controller
{
    public static readonly string[] BlindReasons =
    {
        "ผู้ขายส่งของมาก่อน PO", "ของคืนจากลูกค้า", "สินค้าตัวอย่าง / ของแถม", "ย้ายเข้าระบบ (ยอดยกมา)", "อื่น ๆ",
    };

    private readonly IReceiptDocRepositoryFactory _docs;
    private readonly IPoDocRepositoryFactory _po;
    private readonly IAsnDocRepositoryFactory _asn;
    private readonly IReceivingHeaderService _svc;
    private readonly ILotAttributeRulesService _lotRules;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly ISerialScanService _serials;
    private readonly WMS.DAL.Repositories.Inventory.Serials.ISerialScanRepositoryFactory _serialRepo;

    public InboundReceiptsController(IReceiptDocRepositoryFactory docs, IPoDocRepositoryFactory po, IAsnDocRepositoryFactory asn, IReceivingHeaderService svc,
        ILotAttributeRulesService lotRules, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user,
        ISerialScanService serials, WMS.DAL.Repositories.Inventory.Serials.ISerialScanRepositoryFactory serialRepo)
    {
        _serials = serials;
        _serialRepo = serialRepo;
        _docs = docs;
        _po = po;
        _asn = asn;
        _svc = svc;
        _lotRules = lotRules;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid UserId => _user.UserId ?? throw new InvalidOperationException("No user");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var (owners, _, wh) = await _po.For(TenantId).GetLookupsAsync(ct);
        ViewBag.Owners = owners;
        ViewBag.Warehouses = wh;
        ViewBag.CurrentWarehouseId = _user.WarehouseId;
        return View("~/Views/Inbound/Receipts.cshtml");
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, string? status, string? mode, Guid? owner, Guid? wh,
        int page = 1, int size = 50, CancellationToken ct = default)
    {
        var f = new ReceiptFilter(q, status, mode, owner, wh, page, size);
        var repo = _docs.For(TenantId);
        var paged = await repo.GetPagedAsync(f, ct);
        var counts = await repo.GetStatusCountsAsync(f, ct);
        return Json(new { paged.Items, paged.Total, paged.Page, paged.PageSize, paged.TotalPages, counts });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var repo = _docs.For(TenantId);
        var doc = await repo.GetAsync(id, ct);
        if (doc is null) return NotFound();
        OpenPoRow? po = null;
        IReadOnlyList<PoReceiveLine> poLines = Array.Empty<PoReceiveLine>();
        if (doc.PurchaseOrderId is { } poId)
        {
            po = await repo.GetOpenPoAsync(poId, ct);
            if (doc.Status == "Draft") poLines = await repo.PoLinesAsync(poId, ct);
        }
        AsnEdit? asn = null;
        if (doc.AsnId is { } asnId) asn = await _asn.For(TenantId).GetAsync(asnId, ct);
        var asnLines = asn?.Lines ?? new List<AsnLine>();
        var pids = doc.Lines.Select(l => l.ProductId).Concat(poLines.Select(l => l.ProductId)).Concat(asnLines.Select(l => l.ProductId)).Distinct().ToList();
        var units = await repo.GetUnitsAsync(pids, ct);
        var rules = await RulesAsync(doc.OwnerId, pids, doc.Lines.Select(l => (l.ProductId, l.TrackingMethod))
            .Concat(poLines.Select(l => (l.ProductId, l.TrackingMethod))).Concat(asnLines.Select(l => (l.ProductId, l.TrackingMethod))), ct);
        var serialCounts = doc.Status == "Draft"
            ? (await _serialRepo.For(TenantId).CountReceiveDraftsAsync(id, ct)).ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)
            : (await _serialRepo.For(TenantId).ListPostedReceiveAsync(id, ct)).GroupBy(r => r.LineKey).ToDictionary(g => g.Key.ToString(), g => g.Count());
        return Json(new { doc, po, poLines, asn, units, rules, serialCounts });
    }

    [HttpGet("Locations/{warehouseId:guid}")]
    public async Task<IActionResult> Locations(Guid warehouseId, CancellationToken ct) =>
        Json(await _docs.For(TenantId).GetLocationsAsync(warehouseId, ct));

    // F2 PO picker + PO scan box: open POs (Open / Receiving) with what is still expected.
    [HttpGet("OpenPos")]
    public async Task<IActionResult> OpenPos(Guid? owner, Guid? wh, string? q, int take = 100, CancellationToken ct = default) =>
        Json(await _docs.For(TenantId).OpenPosAsync(owner, wh, q, take, ct));

    [HttpGet("PoLines/{poId:guid}")]
    public async Task<IActionResult> PoLines(Guid poId, CancellationToken ct)
    {
        var repo = _docs.For(TenantId);
        var po = await repo.GetOpenPoAsync(poId, ct);
        if (po is null) return NotFound();
        var lines = await repo.PoLinesAsync(poId, ct);
        var units = await repo.GetUnitsAsync(lines.Select(l => l.ProductId), ct);
        var rules = await RulesAsync(po.OwnerId, lines.Select(l => l.ProductId), lines.Select(l => (l.ProductId, l.TrackingMethod)), ct);
        return Json(new { po, lines, units, rules });
    }

    // Receive by ASN: F2 picker + ASN / supplier DN / LPN scan box.
    [HttpGet("OpenAsns")]
    public async Task<IActionResult> OpenAsns(Guid? owner, Guid? wh, string? q, int take = 100, CancellationToken ct = default) =>
        Json(await _asn.For(TenantId).OpenAsnsAsync(owner, wh, q, take, ct));

    [HttpGet("AsnLines/{asnId:guid}")]
    public async Task<IActionResult> AsnLines(Guid asnId, CancellationToken ct)
    {
        var asn = await _asn.For(TenantId).GetAsync(asnId, ct);
        if (asn is null) return NotFound();
        var units = await _docs.For(TenantId).GetUnitsAsync(asn.Lines.Select(l => l.ProductId), ct);
        var rules = await RulesAsync(asn.OwnerId, asn.Lines.Select(l => l.ProductId), asn.Lines.Select(l => (l.ProductId, l.TrackingMethod)), ct);
        return Json(new { asn, units, rules });
    }

    // Blind mode: scan / F2 product search in the Storer's SKUs.
    [HttpGet("Products")]
    public async Task<IActionResult> Products(Guid owner, string? q, int take = 50, CancellationToken ct = default)
    {
        var repo = _po.For(TenantId);
        var rows = await repo.FindProductsAsync(owner, q, take, ct);
        var units = await repo.GetUnitsAsync(rows.Select(r => r.ProductId), ct);
        var rules = await RulesAsync(owner, rows.Select(r => r.ProductId), rows.Select(r => (r.ProductId, r.TrackingMethod)), ct);
        return Json(new { rows, units, rules });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "inbound.ReceivingHeaders", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Save")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> Save([FromBody] ReceiptEdit body, CancellationToken ct) =>
        Run(async () =>
        {
            foreach (var l in body.Lines) l.LineKey ??= Guid.NewGuid();
            var id = await _docs.For(TenantId).SaveDraftAsync(body, UserId, ct);
            await _serialRepo.For(TenantId).PruneReceiptAsync(id, body.Lines.Select(l => (l.LineKey!.Value, l.ProductId)).ToList(), ct);
            return new { id, lineKeys = body.Lines.Select(l => l.LineKey) };
        });

    [HttpPost("Post")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Add)]
    public Task<IActionResult> Post([FromBody] ReceiptEdit body, CancellationToken ct) =>
        Run(async () =>
        {
            var repo = _docs.For(TenantId);
            await repo.NormalizeAsync(body, ct);
            var lots = await LotsAsync(body, ct);
            await CheckSerialsAsync(body, ct);
            if (body.AsnId is { } asnId)
            {
                // the receipt closes the ASN: anything short needs a reason
                var asn = await _asn.For(TenantId).GetAsync(asnId, ct) ?? throw new InvalidOperationException("ไม่พบ ASN");
                var got = body.Lines.GroupBy(l => l.AsnLineId).ToDictionary(g => g.Key!.Value, g => g.Sum(x => x.ReceivedQuantity));
                var shortLines = asn.Lines.Count(l => l.ReceivedQuantity + got.GetValueOrDefault(l.Id!.Value) < l.Quantity);
                if (shortLines > 0 && (body.AsnCloseReason?.Trim().Length ?? 0) < 3)
                    throw new InvalidOperationException($"รับไม่ครบ ASN {shortLines} บรรทัด · ใส่เหตุผลที่ต่างจาก ASN");
            }

            using var scope = new TransactionScope(TransactionScopeOption.Required,
                new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                TransactionScopeAsyncFlowOption.Enabled);
            string number;
            if (body.Id is { } draftId)
            {
                var draft = await repo.GetAsync(draftId, ct) ?? throw new InvalidOperationException("ไม่พบใบรับ");
                if (draft.Status != "Draft") throw new InvalidOperationException("ใบรับนี้โพสต์ไปแล้ว");
                number = draft.ReceivingNumber!;
                await repo.DeleteDraftAsync(draftId, ct);
            }
            else number = await repo.NextNumberAsync(ct);

            var lines = body.Lines.Select((l, i) => new PostReceivingLineRequest(
                l.LineNumber, l.PurchaseOrderLineId, l.ProductId, l.UomId, body.OwnerId!.Value, l.LocationId!.Value, l.ReceivedQuantity,
                lots[i], string.IsNullOrWhiteSpace(l.PalletNumber) ? null : new PalletInfo(l.PalletNumber))).ToList();
            var detail = await _svc.PostReceivingAsync(TenantId,
                new PostReceivingRequest(number, body.PurchaseOrderId, body.WarehouseId, body.ReceivedAt, body.Notes, lines), UserId, ct);
            await repo.AfterPostAsync(detail.Header.Id, body, UserId, ct);
            if (body.Id is { } receiptKey)
                await _serialRepo.For(TenantId).ConfirmReceiveAsync(receiptKey, detail.Header.Id, number,
                    body.Lines.Where(l => l.LineKey is not null).Select(l => new WMS.DAL.Repositories.Inventory.Serials.ReceiveConfirmLine(l.LineKey!.Value, l.LineNumber)).ToList(),
                    UserId, ct);
            scope.Complete();
            return new { id = detail.Header.Id, number };
        });

    public sealed record ReasonBody(string? Reason);

    [HttpPost("Discard/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Edit)]
    public Task<IActionResult> Discard(Guid id, CancellationToken ct) =>
        Run(async () =>
        {
            await _docs.For(TenantId).DeleteDraftAsync(id, ct);
            await _serialRepo.For(TenantId).DiscardReceiptAsync(id, ct);
            return new { id };
        });

    // Reverse a posted receipt (stock back out, PO quantities back) — existing service.
    [HttpPost("Cancel/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Edit)]
    public Task<IActionResult> Cancel(Guid id, [FromBody] ReasonBody body, CancellationToken ct) =>
        Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Trim().Length < 3) throw new InvalidOperationException("ใส่เหตุผล (อย่างน้อย 3 ตัวอักษร)");
            using var scope = new TransactionScope(TransactionScopeOption.Required,
                new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                TransactionScopeAsyncFlowOption.Enabled);
            await _svc.CancelReceivingAsync(TenantId, id, body.Reason.Trim(), UserId, ct);
            await _docs.For(TenantId).AfterCancelAsync(id, UserId, ct);
            scope.Complete();
            return new { id };
        });

    // Link a posted blind receipt to a PO later (stock unchanged; PO received quantities go up).
    [HttpPost("Link/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Edit)]
    public Task<IActionResult> Link(Guid id, [FromBody] LinkBody body, CancellationToken ct) =>
        Run(async () => new { id, count = await _docs.For(TenantId).LinkAsync(id, body, UserId, ct) });

    [HttpPost("Unlink/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.Edit)]
    public Task<IActionResult> Unlink(Guid id, CancellationToken ct) =>
        Run(async () => new { id, count = await _docs.For(TenantId).UnlinkAsync(id, UserId, ct) });

    [HttpGet("Export")]
    public async Task<IActionResult> Export(string? q, string? status, string? mode, Guid? owner, Guid? wh, CancellationToken ct)
    {
        var pg = await _docs.For(TenantId).GetPagedAsync(new ReceiptFilter(q, status, mode, owner, wh, 1, WMS.DAL.Common.ExportLimit.Max), ct); var rows = pg.Items; var total = pg.Total;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Receipts");
        string[] head = { "เลขที่ใบรับ", "สถานะ", "แบบ", "อ้างอิง PO", "Storer", "คลัง", "รับเมื่อ", "รายการ", "จำนวน (ฐาน)", "ผู้รับ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.ReceivingNumber; ws.Cell(r, 2).Value = x.Status; ws.Cell(r, 3).Value = x.Mode; ws.Cell(r, 4).Value = x.PoNumber;
            ws.Cell(r, 5).Value = x.OwnerCode; ws.Cell(r, 6).Value = x.WarehouseCode; ws.Cell(r, 7).Value = x.ReceivedAt; ws.Cell(r, 8).Value = x.LineCount;
            ws.Cell(r, 9).Value = x.TotalBase; ws.Cell(r, 10).Value = x.ReceivedByName;
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"receipts-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    // ---------- lot rules ----------

    // Fields = every visible lot field of the product's template (ExpiryDate / ManufactureDate / SupplierLotNumber /
    // Attr01..10) in template order; the receive grid makes one equal-width column per key used by any line.
    public sealed record LotRule(Guid ProductId, string Tracking, bool Lot, string? Exp, string? Mfg, string? SupplierLot,
        string? Template, IReadOnlyList<LotFieldDto> Fields, SerialRuleDto? Serial = null);
    // Serial at receive: Inbound None/Optional/Required, PerLevel Base/Case, hint = pattern / length for the scan box.
    public sealed record SerialRuleDto(string Inbound, string PerLevel, string? Pattern, int? MinLen, int? MaxLen, bool AllowPaste);
    public sealed record LotFieldDto(string Key, string Label, string? LabelEn, string Type, string Mode, string[]? List,
        string? Pattern, int? Max, int Sort);

    private async Task<IReadOnlyList<LotRule>> RulesAsync(Guid? ownerId, IEnumerable<Guid> productIds,
        IEnumerable<(Guid ProductId, string Tracking)> tracking, CancellationToken ct)
    {
        var tr = tracking.GroupBy(x => x.ProductId).ToDictionary(g => g.Key, g => g.First().Tracking ?? "None");
        var list = new List<LotRule>();
        if (ownerId is not { } owner) return list;
        var pidList = productIds.Distinct().ToList();
        var serial = await _serials.PoliciesAsync(TenantId, owner, pidList, ct);
        foreach (var pid in pidList)
        {
            var (tplCode, fields) = await _lotRules.GetTemplateAsync(TenantId, owner, pid, ct);
            string? Mode(string key) => fields.FirstOrDefault(f => f.FieldKey == key)?.Mode;
            var t = tr.GetValueOrDefault(pid, "None");
            var exp = Mode("ExpiryDate");
            var mfg = Mode("ManufactureDate");
            var sup = Mode("SupplierLotNumber");
            var lot = t != "None" || fields.Any(f => f.Mode == "Required");
            var dto = fields.Select(f => new LotFieldDto(f.FieldKey, f.Label, f.LabelEn, f.DataType, f.Mode,
                string.IsNullOrEmpty(f.ListValues) ? null : f.ListValues.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                f.Pattern, f.MaxLength, f.SortOrder)).ToList();
            var sp = serial[pid];
            list.Add(new LotRule(pid, t, lot, exp, mfg, sup, tplCode, dto,
                sp.InboundOn ? new SerialRuleDto(sp.Inbound, sp.PerLevel, sp.Pattern, sp.MinLen, sp.MaxLen, sp.AllowPaste) : null));
        }
        return list;
    }

    // Per line: lot info for the service, after checking the product's lot template.
    private async Task<List<LotInfo?>> LotsAsync(ReceiptEdit d, CancellationToken ct)
    {
        var rules = (await RulesAsync(d.OwnerId, d.Lines.Select(l => l.ProductId),
            d.Lines.Select(l => (l.ProductId, Tracking(l.ProductId))), ct)).ToDictionary(r => r.ProductId);
        var codes = d.Lines.ToDictionary(l => l.LineNumber, l => l.ProductCode ?? "");
        var today = DateOnly.FromDateTime(d.ReceivedAt ?? DateTime.UtcNow);
        var result = new List<LotInfo?>();
        foreach (var l in d.Lines)
        {
            var rule = rules[l.ProductId];
            var who = $"รายการ {l.LineNumber}" + (string.IsNullOrEmpty(codes[l.LineNumber]) ? "" : $" ({codes[l.LineNumber]})");
            var exp = l.ExpiryDate is { } e ? DateOnly.FromDateTime(e) : (DateOnly?)null;
            var mfg = l.ManufactureDate is { } m ? DateOnly.FromDateTime(m) : (DateOnly?)null;
            if (string.IsNullOrWhiteSpace(l.LotNumber))
            {
                if (rule.Lot) throw new InvalidOperationException($"{who}: ใส่เลข Lot");
                if (exp is not null || mfg is not null || l.Attrs.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
                    throw new InvalidOperationException($"{who}: ใส่เลข Lot ก่อนใส่ข้อมูล Lot อื่น");
                result.Add(null);
                continue;
            }
            string? A(string k) => l.Attrs.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            var values = new LotAttributeValues(ExpiryDate: exp, ManufactureDate: mfg, SupplierLotNumber: A("SupplierLotNumber"),
                Attr01: A("Attr01"), Attr02: A("Attr02"), Attr03: A("Attr03"), Attr04: A("Attr04"), Attr05: A("Attr05"),
                Attr06: A("Attr06"), Attr07: A("Attr07"), Attr08: A("Attr08"), Attr09: A("Attr09"), Attr10: A("Attr10"));
            try { await _lotRules.EnsureValidAsync(TenantId, d.OwnerId!.Value, l.ProductId, values, ct); }
            catch (LotAttributeValidationException ex)
            {
                throw new InvalidOperationException($"{who}: " + string.Join(", ", ex.Problems.Select(ThaiLot)));
            }
            result.Add(new LotInfo(l.LotNumber!, today, exp, values));
        }
        return result;

        string Tracking(Guid pid) => d.Lines.First(x => x.ProductId == pid).TrackingMethod ?? "None";
    }

    private static string ThaiLot(string p)
    {
        var m = System.Text.RegularExpressions.Regex.Match(p, "^(.*) (is required|must be a number|must be a date \\(yyyy-MM-dd\\)|must be one of: (.*)|must match (.*)|is longer than (\\d+) characters)$");
        if (!m.Success) return p;
        var label = m.Groups[1].Value; var rule = m.Groups[2].Value;
        return rule == "is required" ? "ต้องกรอก " + label
            : rule.StartsWith("must be a number") ? label + " ต้องเป็นตัวเลข"
            : rule.StartsWith("must be a date") ? label + " ต้องเป็นวันที่"
            : rule.StartsWith("must be one of") ? label + " ต้องเป็นค่าใดค่าหนึ่ง: " + m.Groups[3].Value
            : rule.StartsWith("must match") ? label + " รูปแบบต้องเป็น " + m.Groups[4].Value
            : label + " ยาวเกิน " + m.Groups[5].Value + " ตัวอักษร";
    }

    private async Task<IActionResult> Run(Func<Task<object>> work)
    {
        try { return Json(await work()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = Thai(ex.Message) });
        }
    }

    private static string Thai(string m) =>
        m.Contains("insufficient", StringComparison.OrdinalIgnoreCase) || m.Contains("NonNegative", StringComparison.OrdinalIgnoreCase)
            ? "ยกเลิกไม่ได้ สต็อกที่รับเข้าถูกใช้ไปแล้ว ต้องปรับยอดแทน"
        : m.Contains("discard", StringComparison.OrdinalIgnoreCase) ? "ใบร่างใช้ “ทิ้งใบร่าง” แทน"
        : m;
}
