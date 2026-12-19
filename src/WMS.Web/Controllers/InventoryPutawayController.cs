using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.BLL.Strategies.Inbound;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Inventory.Putaway;
using WMS.DAL.Repositories.Mobile;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /Inventory/Putaway (real, replaces the stock-group mockup): received stock still in a Receiving / Staging zone, one row per
// LPN (or per loose stock row), the best storage bin + 2 alternatives, put away from the desk. Same queue + bin rule as the scan
// app /M/Put (MobileScanRepository), same writes (IStockMoveService, ReferenceType 'Putaway'). A bin other than the suggestion
// needs a reason (when the Putaway Strategy says so); it goes into the movement note ("ไม่ตรงช่องแนะนำ (แนะนำ X): ...") so the ledger and the KPI card show it.
//   GET  /Inventory/Putaway  /Data?tab=wait|late|done|over&q=  /Get/{p:lpnId|s:stockId|d:key}  /Export
//   POST /Do { id, to, qty, reason }   /Bulk { ids }  (each to its current best bin)
// Bin rule, late threshold, reason rule and alternatives come from the Putaway Strategy of each row (PutawayStrategyResolver:
// product > category > Storer > warehouse default); the strategy code is appended to the movement note.
[Authorize]
[Route("Inventory/Putaway")]
public sealed class InventoryPutawayController : Controller
{
    private const string P = "INBOUND.PUTAWAY";
    private const string Over = "ไม่ตรงช่องแนะนำ";
    private readonly IMobileScanRepositoryFactory _scan;
    private readonly IPutawayDeskRepositoryFactory _desk;
    private readonly IStockMoveService _moves;
    private readonly IStrategyRepositoryFactory _strat;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public InventoryPutawayController(IMobileScanRepositoryFactory scan, IPutawayDeskRepositoryFactory desk, IStockMoveService moves, IStrategyRepositoryFactory strat, ITenantContext tenant, ICurrentUser user)
    { _scan = scan; _desk = desk; _moves = moves; _strat = strat; _tenant = tenant; _user = user; }

    private Task<PutawayStrategyResolver> StratAsync(Guid wh, IEnumerable<PutGroup> groups, CancellationToken ct) =>
        PutawayStrategyResolver.LoadAsync(_strat.For(TenantId), wh, groups.Select(g => g.F.ProductId).Distinct().ToList(), ct);

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private static DateTime TodayUtc => DateTime.UtcNow.AddHours(7).Date.AddHours(-7);

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = Th(ex.Message) }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 547 or >= 50000) { return BadRequest(new { error = "เก็บเข้าช่องนี้ไม่ได้: " + Th(ex.Message) }); }
    }

    // The stock primitives throw English; show the operator Thai.
    private static string Th(string m) =>
        m.Contains("capacity", StringComparison.OrdinalIgnoreCase) || m.Contains("limit", StringComparison.OrdinalIgnoreCase) ? "ช่องเต็มหรือเกินขีดจำกัด (จำนวน / น้ำหนัก / LPN / SKU) · เลือกช่องอื่น"
        : m.Contains("must differ", StringComparison.OrdinalIgnoreCase) ? "ช่องปลายทางต้องไม่ใช่ช่องเดิม"
        : m.Contains("insufficient", StringComparison.OrdinalIgnoreCase) || m.Contains("No stock row", StringComparison.OrdinalIgnoreCase) ? "ของไม่พอหรือถูกย้ายไปแล้ว · รีเฟรชรายการ"
        : m;

    // ---- queue groups: PutGroups (shared with /M/Put): LPN, loose row, or virtual kit x n from one receipt ----
    private Task<List<PutGroup>> QueueAsync(Guid wh, CancellationToken ct) => PutGroups.LoadAsync(_scan.For(TenantId), wh, ct);

    private static string DoneKey(PaDone d) => d.Lpn is { } l ? "d:" + l + "|" + d.At.ToString("yyyyMMddHHmm") : "d:" + d.Id;
    private static List<List<PaDone>> GroupDone(IEnumerable<PaDone> rows) => rows.GroupBy(DoneKey).Select(g => g.ToList()).ToList();

    private static bool Hit(string? q, params string?[] f) => string.IsNullOrWhiteSpace(q) || f.Any(x => x?.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    private static string Why(int same, int items, bool empty) => same > 0 ? "มี SKU เดียวกันอยู่แล้ว · เก็บรวมกัน" : empty ? "ช่องว่าง" : $"ช่องรวมสินค้า · มีของอื่น {items} รายการ";
    private static string Rule(int same, bool empty) => same > 0 ? "same" : empty ? "empty" : "mixed";

    [HttpGet(""), RequirePermission(P, PermissionAction.View)]
    public IActionResult Index() { ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value; return View("~/Views/Inventory/Putaway.cshtml"); }

    [HttpGet("Data"), RequirePermission(P, PermissionAction.View)]
    public Task<IActionResult> Data(string tab = "wait", string? q = null, int page = 1, int size = 50, CancellationToken ct = default) => Run(async () =>
    {
        var (items, total, counts) = await ListAsync(tab, q, page, size, ct);
        size = Math.Clamp(size, 10, 200);
        return new { items, total, page, pageSize = size, totalPages = Math.Max(1, (total + size - 1) / size), counts };
    });

    private async Task<(List<object> Items, int Total, object[] Counts)> ListAsync(string tab, string? q, int page, int size, CancellationToken ct)
    {
        size = Math.Clamp(size, 10, WMS.DAL.Common.ExportLimit.Max); page = Math.Max(1, page);
        var wh = Wh;
        var queue = await QueueAsync(wh, ct);
        var res = await StratAsync(wh, queue, ct);
        PutStrategySettings St(PutGroup g) => res.For(g.F.OwnerId, g.F.ProductId).Settings;
        bool Late(PutGroup g) => g.Mins > St(g).LateMins;
        var desk = _desk.For(TenantId);
        var done = GroupDone(await desk.DoneAsync(wh, TodayUtc, ct));
        var counts = new object[]
        {
            new { status = "wait", count = queue.Count }, new { status = "late", count = queue.Count(Late) },
            new { status = "done", count = done.Count }, new { status = "over", count = done.Count(g => g[0].Notes?.StartsWith(Over) == true) },
        };
        if (tab is "done" or "over")
        {
            var d = done.Where(g => tab == "done" || g[0].Notes?.StartsWith(Over) == true)
                .Where(g => Hit(q, g[0].Lpn, g[0].To, g[0].From, g[0].By) || g.Any(x => Hit(q, x.Sku, x.Name))).ToList();
            var dp = d.Skip((page - 1) * size).Take(size).Select(g =>
            {
                var f = g[0]; var skus = g.Select(x => x.Sku).Distinct().Count();
                return (object)new
                {
                    id = DoneKey(f), lpn = f.Lpn, gr = (string?)null, sku = f.Sku, name = f.Name, skus, uom = f.Uom, owner = f.Owner, lot = skus == 1 ? f.Lot : null, exp = skus == 1 ? f.Exp : null,
                    qty = g.Sum(x => x.Qty), from = f.From, age = (int?)null, status = "Done", to = f.To, rule = f.Notes?.StartsWith(Over) == true ? "over" : "ok", by = f.By, at = f.At,
                };
            }).ToList();
            return (dp, d.Count, counts);
        }
        var rows = queue.Where(g => tab != "late" || Late(g)).ToList();
        var page0 = rows.Where(g => Hit(q, g.Lpn, g.F.LocationCode, g.KitCode, g.KitName, g.Receipt) || g.Lines.Any(l => Hit(q, l.Row.ProductCode, l.Row.ProductName))).ToList();
        var pg = page0.Skip((page - 1) * size).Take(size).ToList();
        // receipt no. + best bin for this page only (2 + 1 round trips, whatever the page size)
        var grs = await desk.ReceiptsAsync(pg.Where(g => g.Receipt is null).SelectMany(g => g.Lines).Select(l => l.Row.StockId).ToList(), ct);
        // one TopSuggest call per (strategy rule, LPN or loose) on this page - usually 1-2
        var top = new Dictionary<(string, bool, Guid), PaTop>();
        foreach (var k in pg.GroupBy(g => (St(g).Rule.Key, g.LpnId is not null)))
            foreach (var t in await desk.TopSuggestAsync(wh, k.Select(g => g.F.ProductId).Distinct().ToList(), k.Key.Item2, ct, St(k.First()).Rule))
                top[(k.Key.Key, k.Key.Item2, t.ProductId)] = t;
        var items = pg.Select(g =>
        {
            var f = g.F; var one = g.Skus == 1; var st = res.For(f.OwnerId, f.ProductId);
            top.TryGetValue((st.Settings.Rule.Key, g.LpnId is not null, f.ProductId), out var t);
            if (!one && !g.IsKit) t = null; // a mixed LPN gets its bin in the pane (rule per first SKU would mislead); a kit goes where its first part goes
            return (object)new
            {
                id = g.Id, lpn = g.Lpn, gr = g.Receipt ?? g.Lines.Select(l => grs.GetValueOrDefault(l.Row.StockId)).FirstOrDefault(x => x is not null),
                sku = g.IsKit ? g.KitCode : f.ProductCode, name = g.IsKit ? g.KitName : f.ProductName, skus = g.Skus, kits = g.IsKit ? g.Kits : (int?)null,
                uom = g.IsKit ? "ชุด" : f.UomCode, owner = f.OwnerCode, lot = one && g.Lines.Count == 1 ? f.LotNumber : null,
                exp = g.Lines.Min(l => l.Row.ExpiryDate), qty = g.IsKit ? g.Kits : g.Qty, from = f.LocationCode, age = g.Mins, status = "Waiting",
                to = t?.Code, rule = t is null ? (one ? "none" : "mix") : Rule(t.SameSku, t.Empty), by = (string?)null, at = (DateTime?)null,
                late = st.Settings.LateMins, strat = st.Code,
            };
        }).ToList();
        return (items, page0.Count, counts);
    }

    [HttpGet("Get/{id}"), RequirePermission(P, PermissionAction.View)]
    public Task<IActionResult> Get(string id, CancellationToken ct) => Run(async () =>
    {
        var wh = Wh; var desk = _desk.For(TenantId);
        if (id.StartsWith("d:"))
        {
            var g = GroupDone(await desk.DoneAsync(wh, TodayUtc, ct)).FirstOrDefault(x => DoneKey(x[0]) == id) ?? throw new ArgumentException("ไม่พบรายการ (เก็บก่อนวันนี้หรือถูกย้ายแล้ว)");
            var f = g[0];
            return new
            {
                id, head = new { status = "Done", lpn = f.Lpn, sku = f.Sku, name = f.Name, skus = g.Select(x => x.Sku).Distinct().Count(), uom = f.Uom, owner = f.Owner, qty = g.Sum(x => x.Qty),
                    from = f.From, to = f.To, by = f.By, at = f.At, notes = f.Notes, loose = f.Lpn is null, gr = (string?)null, age = 0, max = 0m },
                rows = g.Select(x => new { sku = x.Sku, name = x.Name, uom = x.Uom, owner = x.Owner, lot = x.Lot, exp = x.Exp, qty = x.Qty }),
                suggest = Array.Empty<object>(),
            };
        }
        var scan = _scan.For(TenantId);
        var grp = (await QueueAsync(wh, ct)).FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException("รายการนี้ไม่ได้รอจัดเก็บแล้ว (อาจเก็บจากแอปสแกนไปแล้ว)");
        var fr = grp.F;
        var grs = await desk.ReceiptsAsync(grp.Lines.Select(l => l.Row.StockId).ToList(), ct);
        var st = (await StratAsync(wh, new[] { grp }, ct)).For(fr.OwnerId, fr.ProductId);
        var sug = await scan.SuggestAsync(wh, fr.ProductId, fr.LocationId, grp.LpnId is not null, st.Settings.Take, ct, st.Settings.Rule);
        return new
        {
            id,
            head = new
            {
                status = "Waiting", lpn = grp.Lpn, sku = grp.IsKit ? grp.KitCode : fr.ProductCode, name = grp.IsKit ? grp.KitName : fr.ProductName, skus = grp.Skus,
                kits = grp.IsKit ? grp.Kits : (int?)null, uom = grp.IsKit ? "ชุด" : fr.UomCode, owner = fr.OwnerCode, qty = grp.IsKit ? grp.Kits : grp.Qty,
                from = fr.LocationCode, to = sug.FirstOrDefault()?.Code, by = (string?)null, at = (DateTime?)null, notes = (string?)null, loose = grp.Kind == "stock",
                gr = grp.Receipt ?? grp.Lines.Select(l => grs.GetValueOrDefault(l.Row.StockId)).FirstOrDefault(x => x is not null), age = grp.Mins, max = grp.Kind == "stock" ? grp.Qty : 0m,
                received = grp.Lines.Min(l => l.Row.Since), late = st.Settings.LateMins, reason = st.Settings.Reason,
                strat = st.Id is null ? null : new { id = st.Id, code = st.Code, name = st.Name },
            },
            rows = grp.Lines.Select(l => new { sku = l.Row.ProductCode, name = l.Row.ProductName, uom = l.Row.UomCode, owner = l.Row.OwnerCode, lot = l.Row.LotNumber, exp = l.Row.ExpiryDate, qty = l.Qty,
                hold = l.Row.LotStatus is not null and not "Active" || l.Row.PalletStatus is not null and not "Active" }),
            suggest = sug.Select(s => new { loc = s.Code, zone = s.ZoneName, why = Why(s.SameSku, s.Items, s.Empty), rule = Rule(s.SameSku, s.Empty) }),
        };
    });

    public sealed record DoBody(string? Id, string? To, decimal? Qty, string? Reason);
    public sealed record BulkBody(List<string>? Ids);

    [HttpPost("Do"), ValidateAntiForgeryToken, RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Do([FromBody] DoBody b, CancellationToken ct) => Run(async () =>
    {
        var wh = Wh; var scan = _scan.For(TenantId);
        var code = (b.To ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0) throw new ArgumentException("ระบุช่องที่จะเก็บ");
        var to = (await scan.ResolveAsync(wh, code, ct)).FirstOrDefault(h => h.Kind == "loc") ?? throw new ArgumentException($"ไม่พบตำแหน่ง {code} ในคลังนี้");
        var grp = (await QueueAsync(wh, ct)).FirstOrDefault(x => x.Id == b.Id) ?? throw new ArgumentException("รายการนี้ไม่ได้รอจัดเก็บแล้ว (อาจเก็บจากแอปสแกนไปแล้ว)");
        if (to.Id == grp.F.LocationId) throw new ArgumentException("ช่องปลายทางต้องไม่ใช่ช่องเดิม");
        var st = (await StratAsync(wh, new[] { grp }, ct)).For(grp.F.OwnerId, grp.F.ProductId);
        var best = (await scan.SuggestAsync(wh, grp.F.ProductId, grp.F.LocationId, grp.LpnId is not null, 1, ct, st.Settings.Rule)).FirstOrDefault();
        string note;
        if (best is null || best.Code == to.Code) note = best is null ? "จัดเก็บ (ไม่มีช่องแนะนำ)" : "จัดเก็บตามช่องแนะนำ";
        else
        {
            var why = (b.Reason ?? "").Trim();
            if (st.Settings.Reason && why.Length < 3) throw new ArgumentException($"{to.Code} ไม่ตรงช่องแนะนำ ({best.Code}) · ระบุเหตุผลอย่างน้อย 3 ตัวอักษร");
            note = $"{Over} (แนะนำ {best.Code})" + (why.Length > 0 ? ": " + why : "");
        }
        return await MoveAsync(grp, to.Id, to.Code, b.Qty, note + PutawayStrategyResolver.Tag(st), ct);
    });

    private async Task<object> MoveAsync(PutGroup grp, Guid toId, string toCode, decimal? qty, string note, CancellationToken ct)
    {
        if (grp.LpnId is { } p)
        {
            var n = await _moves.MoveLpnAsync(TenantId, p, toId, note, _user.UserId, ct, "Putaway");
            return new { done = n, to = toCode, qty = grp.Qty };
        }
        if (grp.IsKit) return new { done = await PutKitAsync(_moves, TenantId, grp, toId, note, _user.UserId, ct), to = toCode, qty = grp.Kits };
        var s = grp.F; var max = grp.Qty; var q = qty is > 0 ? qty.Value : max;
        if (q > max) throw new ArgumentException($"เก็บได้ไม่เกิน {max:#,0.##} {s.UomCode}");
        await _moves.MoveAsync(TenantId, new MoveBalanceRequest(s.StockId, q, toId), note, _user.UserId, ct, "Putaway");
        return new { done = 1, to = toCode, qty = q };
    }

    // A kit group: n x per of every part to the same bin, all or nothing.
    internal static async Task<int> PutKitAsync(IStockMoveService moves, Guid tenantId, PutGroup grp, Guid toId, string note, Guid? userId, CancellationToken ct)
    {
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Required,
            new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }, System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        var kitNote = $"{note} · ชุด {grp.KitCode} x {grp.Kits}";
        foreach (var l in grp.Lines)
        {
            if (l.Row.LocationId == toId) throw new ArgumentException("ช่องปลายทางต้องไม่ใช่ช่องเดิม");
            await moves.MoveAsync(tenantId, new MoveBalanceRequest(l.Row.StockId, l.Qty, toId), kitNote, userId, ct, "Putaway");
        }
        tx.Complete();
        return grp.Lines.Count;
    }

    // Selected rows each go to their current best bin (re-asked per row, so earlier moves fill bins first). Rows with no bin are skipped.
    [HttpPost("Bulk"), ValidateAntiForgeryToken, RequirePermission(P, PermissionAction.Edit)]
    public Task<IActionResult> Bulk([FromBody] BulkBody b, CancellationToken ct) => Run(async () =>
    {
        var ids = (b.Ids ?? new()).Distinct().Take(200).ToList();
        if (ids.Count == 0) throw new ArgumentException("ยังไม่ได้เลือกรายการ");
        var wh = Wh; var scan = _scan.For(TenantId);
        var all = await QueueAsync(wh, ct);
        var res = await StratAsync(wh, all, ct);
        var queue = all.ToDictionary(g => g.Id);
        int ok = 0; var skipped = new List<string>();
        foreach (var id in ids)
        {
            if (!queue.TryGetValue(id, out var g)) { skipped.Add(id + " (ไม่ได้รอเก็บแล้ว)"); continue; }
            var name = g.Lpn ?? (g.IsKit ? $"{g.KitCode} x {g.Kits}" : g.F.ProductCode);
            var st = res.For(g.F.OwnerId, g.F.ProductId);
            var best = (await scan.SuggestAsync(wh, g.F.ProductId, g.F.LocationId, g.LpnId is not null, 1, ct, st.Settings.Rule)).FirstOrDefault();
            if (best is null) { skipped.Add(name + " (ไม่มีช่องแนะนำ)"); continue; }
            try { await MoveAsync(g, best.LocationId, best.Code, null, "จัดเก็บตามช่องแนะนำ (ทีละหลายรายการ)" + PutawayStrategyResolver.Tag(st), ct); ok++; }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Microsoft.Data.SqlClient.SqlException) { skipped.Add($"{name} ({Th(ex.Message)})"); }
        }
        return new { done = ok, skipped };
    });

    // Putaway list on the shared print template (doc "putaway", warehouse standard only: one list mixes Storers).
    // Prints the waiting queue as the desk shows it (tab wait|late + search), whole list, not one page.
    [HttpGet("Print"), RequirePermission(P, PermissionAction.View)]
    public async Task<IActionResult> Print(string tab = "wait", string? q = null, string? paper = null, string? density = null, bool? auto = null,
        [FromServices] WMS.Web.Services.Printing.PrintDocService print = null!, CancellationToken ct = default)
    {
        if (_user.WarehouseId is null) return BadRequest();
        if (tab is not "late") tab = "wait";
        var (items, _, _) = await ListAsync(tab, q, 1, WMS.DAL.Common.ExportLimit.Max, ct);
        var rows = new List<WMS.Web.Services.Printing.PutawayPrintRow>();
        foreach (dynamic x in items)
            rows.Add(new((string?)x.lpn, (string?)x.gr, (string?)x.sku, (string?)x.name, (int)x.skus, (string?)x.owner, (string?)x.lot,
                (DateTime?)x.exp, Convert.ToDecimal(x.qty), (string?)x.uom, (string?)x.from, (string?)x.to, (int?)x.age, x.age is int a && a > (int)x.late));
        var form = await print.FormAsync(WMS.Web.Services.Printing.PrintForms.Putaway, null, WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(Wh, $"{Request.Scheme}://{Request.Host}/Inventory/Putaway", null, false, auto == true, ct);
        return View("~/Views/Print/Putaway.cshtml", new WMS.Web.Services.Printing.PutawayPrintModel(form, head, tab, q, rows));
    }

    [HttpGet("Export"), RequirePermission(P, PermissionAction.Export)]
    public async Task<IActionResult> Export(string tab = "wait", string? q = null, CancellationToken ct = default)
    {
        if (_user.WarehouseId is null) return BadRequest();
        var (items, total, _) = await ListAsync(tab, q, 1, WMS.DAL.Common.ExportLimit.Max, ct);
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("จัดเก็บ");
        var head = new[] { "LPN", "ใบรับ", "SKU", "ชื่อสินค้า", "Storer", "จำนวน", "หน่วย", "ล็อต", "หมดอายุ", "จาก", "รอมา (นาที)", "ช่อง", "สถานะ", "ผู้เก็บ", "เวลาเก็บ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (dynamic x in items)
        {
            object?[] c = { x.lpn, x.gr, x.sku, x.name, x.owner, x.qty, x.uom, x.lot, x.exp, x.from, x.age, x.to, x.status == "Done" ? "เก็บแล้ว" : "รอเก็บ", x.by, x.at };
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        WMS.Web.Services.Wms.WmsXlsx.Note(ws, r, items.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"putaway-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx");
    }
}
