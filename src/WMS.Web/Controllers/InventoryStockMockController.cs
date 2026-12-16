using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-16, waiting for Nut007's OK): new stock screens on the WMS shell with sample data only.
//   /Inventory/Balance   stock on hand by SKU / location / lot + where it is reserved
//   /Inventory/Adjust    multi-line adjustment docs with approval
//   /Inventory/Counts    cycle count plans -> count -> variance review -> approve (posts an adjustment)
//   /Inventory/Putaway   received stock waiting in the receiving zone + suggested bin
// Nothing here writes to the database. Real build replaces this controller.
[Authorize]
[Route("Inventory")]
public sealed class InventoryStockMockController : Controller
{
    private string? WhCode => User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;

    private static readonly (string Code, string Name, string Uom, bool Lot, decimal Cost)[] Skus =
    {
        ("SMP-001", "ชาเขียวมัทฉะ 100 ก.", "ชิ้น", true, 120), ("SMP-002", "กาแฟดริป คั่วกลาง 10 ซอง", "กล่อง", true, 95),
        ("SMP-003", "แก้วมัค เซรามิก 350 มล.", "ชิ้น", false, 65), ("SMP-004", "สบู่สมุนไพร 100 ก.", "ก้อน", true, 25),
        ("SMP-005", "ครีมกันแดด SPF50 50 มล.", "หลอด", true, 180), ("SMP-006", "เสื้อยืดคอกลม สีขาว ไซซ์ M", "ตัว", false, 89),
        ("SMP-007", "เสื้อยืดคอกลม สีขาว ไซซ์ L", "ตัว", false, 89), ("SMP-008", "ถุงผ้าแคนวาส", "ใบ", false, 35),
        ("SMP-009", "น้ำผึ้งป่า 500 ก.", "ขวด", true, 210), ("SMP-010", "หูฟังบลูทูธ ไร้สาย", "ชิ้น", false, 450),
        ("SMP-011", "สายชาร์จ USB-C 1 ม.", "เส้น", false, 59), ("SMP-012", "ปากกาเจล 0.5 มม. (แพ็ค 3 ด้าม)", "แพ็ค", false, 29),
    };
    private static readonly DateTime Today = DateTime.UtcNow.AddHours(7).Date;

    private sealed record StockRow(int Id, string Loc, string Zone, string Sku, string Name, string Uom, string Owner, string? Lot, DateTime? Exp,
        string? Lpn, decimal OnHand, decimal Alloc, string Status, DateTime Received);

    private static List<StockRow>? _stock;
    private static List<StockRow> Stock()
    {
        if (_stock is not null) return _stock;
        var r = new Random(7); var list = new List<StockRow>(); var id = 1;
        for (var i = 0; i < Skus.Length; i++)
        {
            var s = Skus[i]; var n = 2 + r.Next(4);
            for (var k = 0; k < n; k++)
            {
                var aisle = 1 + (i + k) % 6; var bay = 1 + r.Next(5); var lvl = 1 + r.Next(3);
                var pick = k == 0; var loc = pick ? $"0{aisle}-0{bay}-0{lvl}-01" : $"0{aisle}-{10 + bay}-0{lvl}-0{1 + r.Next(3)}";
                var exp = s.Lot ? Today.AddDays(i == 4 && k == 1 ? 18 : i == 8 && k == 0 ? 9 : 40 + r.Next(400)) : (DateTime?)null;
                var oh = pick ? 10 + r.Next(60) : 24 * (1 + r.Next(6));
                var al = pick ? Math.Min(oh, r.Next(3) * 6) : 0;
                var st = i == 5 && k == 2 ? "Hold" : i == 9 && k == 1 ? "Damaged" : "Available";
                list.Add(new StockRow(id++, loc, pick ? "A · หยิบ" : "B · สำรอง", s.Code, s.Name, s.Uom, i % 4 == 3 ? "SELF" : "SAMPLE",
                    s.Lot ? $"L{Today.AddDays(-30 - r.Next(200)):yyMMdd}-{1 + k}" : null, exp,
                    pick ? null : $"LPN{240100 + id * 7}", oh, al, st, Today.AddDays(-3 - r.Next(120))));
            }
        }
        list.Add(new StockRow(id++, "RECV-01", "R · รับเข้า", "SMP-002", Skus[1].Name, "กล่อง", "SAMPLE", "L261214-1", Today.AddDays(300), "LPN240911", 48, 0, "Available", Today));
        return _stock = list;
    }

    private static object Page<T>(IEnumerable<T> rows, IEnumerable<(string Key, int Count)> counts)
    {
        var l = rows.ToList();
        return new { items = l, total = l.Count, page = 1, pageSize = Math.Max(1, l.Count), totalPages = 1, counts = counts.Select(c => new { status = c.Key, count = c.Count }) };
    }

    private static bool Hit(string? q, params string?[] f) => string.IsNullOrWhiteSpace(q) || f.Any(x => x?.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    // ---------------- Balance ----------------
    [HttpGet("Balance")]
    public IActionResult Balance() { ViewBag.WarehouseCode = WhCode; return View("~/Views/Inventory/Balance.cshtml"); }

    private static bool Near(StockRow s) => s.Exp is { } e && (e - Today).TotalDays <= 30;

    [HttpGet("Balance/Data")]
    public IActionResult BalanceData(string? tab, string? q, string? view, string? owner)
    {
        var st = Stock().Where(s => s.Zone[0] != 'R' || view == "loc").Where(s => string.IsNullOrEmpty(owner) || s.Owner == owner).ToList();
        Func<StockRow, bool> f = tab switch
        {
            "avail" => s => s.Status == "Available" && s.OnHand - s.Alloc > 0, "alloc" => s => s.Alloc > 0, "exp" => Near,
            "hold" => s => s.Status != "Available", _ => _ => true,
        };
        var counts = new[] { ("all", st.Select(s => s.Sku).Distinct().Count()), ("avail", st.Where(s => s.Status == "Available" && s.OnHand > s.Alloc).Select(s => s.Sku).Distinct().Count()),
            ("alloc", st.Where(s => s.Alloc > 0).Select(s => s.Sku).Distinct().Count()), ("exp", st.Count(Near)), ("hold", st.Count(s => s.Status != "Available")) };
        if (view is "loc" or "lot")
        {
            var rows = st.Where(f).Where(s => Hit(q, s.Loc, s.Sku, s.Name, s.Lot, s.Lpn)).OrderBy(s => view == "lot" ? (s.Exp ?? DateTime.MaxValue).ToString("yyyyMMdd") + s.Sku : s.Loc)
                .Select(s => new { id = s.Sku + "|" + s.Owner, rowId = s.Id, loc = s.Loc, zone = s.Zone, sku = s.Sku, name = s.Name, uom = s.Uom, owner = s.Owner, lot = s.Lot, exp = s.Exp,
                    lpn = s.Lpn, onHand = s.OnHand, alloc = s.Alloc, avail = s.Status == "Available" ? s.OnHand - s.Alloc : 0, status = s.Status, days = s.Exp is { } e ? (int)(e - Today).TotalDays : (int?)null });
            return Json(Page(rows, counts));
        }
        var g = st.GroupBy(s => (s.Sku, s.Owner)).Where(x => x.Any(f)).Where(x => Hit(q, x.Key.Sku, x.First().Name) || x.Any(s => Hit(q, s.Loc, s.Lot, s.Lpn)))
            .Select(x => new
            {
                id = x.Key.Sku + "|" + x.Key.Owner, sku = x.Key.Sku, name = x.First().Name, uom = x.First().Uom, owner = x.Key.Owner,
                onHand = x.Sum(s => s.OnHand), alloc = x.Sum(s => s.Alloc), hold = x.Where(s => s.Status != "Available").Sum(s => s.OnHand),
                avail = x.Where(s => s.Status == "Available").Sum(s => s.OnHand - s.Alloc), locs = x.Count(), lots = x.Select(s => s.Lot).Distinct().Count(l => l != null),
                exp = x.Min(s => s.Exp), days = x.Min(s => s.Exp) is { } e ? (int)(e - Today).TotalDays : (int?)null,
                pickFace = x.Where(s => s.Zone[0] == 'A').Sum(s => s.OnHand),
            }).OrderBy(x => x.sku);
        return Json(Page(g, counts));
    }

    [HttpGet("Balance/Get")]
    public IActionResult BalanceGet(string id)
    {
        var p = (id ?? "").Split('|'); var rows = Stock().Where(s => s.Sku == p[0] && (p.Length < 2 || s.Owner == p[1])).ToList();
        if (rows.Count == 0) return NotFound(new { error = "ไม่พบสินค้า" });
        var f = rows[0]; var cost = Skus.First(s => s.Code == f.Sku).Cost; var r = new Random(f.Id);
        var sos = rows.Where(s => s.Alloc > 0).SelectMany(s => Enumerable.Range(0, (int)(s.Alloc / 6)).Select(k => new
        { so = $"SO-2612-{100 + r.Next(80):0000}", qty = 6m, loc = s.Loc, lot = s.Lot, status = k % 2 == 0 ? "Allocated" : "Picking", ship = Today.AddDays(r.Next(2)) })).ToList();
        var types = new[] { ("Receive", "รับเข้า", 1), ("Putaway", "จัดเก็บ", 0), ("Pick", "หยิบ", -1), ("Adjust", "ปรับยอด", -1), ("Transfer", "ย้าย", 0) };
        var moves = Enumerable.Range(0, 9).Select(k =>
        {
            var t = types[k % types.Length]; var q = t.Item3 == 0 ? 12 : t.Item3 * (k == 3 ? 2 : 6 + r.Next(30));
            return new { at = DateTime.UtcNow.AddHours(-k * 9 - r.Next(8)), type = t.Item2, qty = q, loc = rows[k % rows.Count].Loc, @ref = t.Item1 switch { "Receive" => "GR-2612-00" + (40 + k), "Pick" => "SO-2612-0" + (120 + k), "Adjust" => "ADJ-2612-0007", _ => "—" }, by = k % 3 == 0 ? "สมศรี" : "วิชัย" };
        });
        return Json(new
        {
            id, head = new
            {
                sku = f.Sku, name = f.Name, uom = f.Uom, owner = f.Owner, cost, onHand = rows.Sum(s => s.OnHand), alloc = rows.Sum(s => s.Alloc),
                avail = rows.Where(s => s.Status == "Available").Sum(s => s.OnHand - s.Alloc), hold = rows.Where(s => s.Status != "Available").Sum(s => s.OnHand),
                locs = rows.Count, exp = rows.Min(s => s.Exp), min = 20, reorder = 40,
            },
            rows = rows.OrderBy(s => s.Exp ?? DateTime.MaxValue).Select(s => new { s.Id, loc = s.Loc, zone = s.Zone, lot = s.Lot, exp = s.Exp, lpn = s.Lpn, onHand = s.OnHand, alloc = s.Alloc, status = s.Status, received = s.Received, days = s.Exp is { } e ? (int)(e - Today).TotalDays : (int?)null }),
            sos, moves,
        });
    }

    // ---------------- Adjust ----------------
    [HttpGet("Adjust")]
    public IActionResult Adjust() { ViewBag.WarehouseCode = WhCode; return View("~/Views/Inventory/Adjust.cshtml"); }

    private static readonly string[] Reasons = { "Damaged", "Expired", "Lost", "Found", "ReturnToSupplier", "Sample", "Other" };
    private static List<object>? _adj;
    private static List<object> Adjs()
    {
        if (_adj is not null) return _adj;
        var r = new Random(11); var st = Stock(); var list = new List<object>();
        var sts = new[] { "Draft", "Pending", "Pending", "Approved", "Approved", "Approved", "Rejected", "Approved", "Pending", "Approved" };
        for (var i = 0; i < sts.Length; i++)
        {
            var reason = Reasons[i % Reasons.Length]; var n = 1 + r.Next(4);
            var lines = Enumerable.Range(0, n).Select(k =>
            {
                var s = st[r.Next(st.Count - 1)]; var d = reason == "Found" ? 1 + r.Next(5) : -(1 + r.Next(Math.Max(1, (int)Math.Min(8, s.OnHand))));
                return new { id = $"{i}-{k}", loc = s.Loc, sku = s.Sku, name = s.Name, uom = s.Uom, lot = s.Lot, exp = s.Exp, lpn = s.Lpn, onHand = s.OnHand, delta = (decimal)d, note = "" };
            }).ToList();
            var cost = lines.Sum(l => Math.Abs(l.delta) * Skus.First(x => x.Code == l.sku).Cost);
            list.Add(new
            {
                id = $"ADJ-2612-{12 - i:0000}", no = $"ADJ-2612-{12 - i:0000}", status = sts[i], reason, owner = i % 3 == 2 ? "SELF" : "SAMPLE",
                refDoc = reason == "ReturnToSupplier" ? "RTV-2612-003" : reason == "Damaged" ? "แจ้งเสียหาย #45" : "", note = reason == "Damaged" ? "กล่องบุบจากการขนย้าย ถ่ายรูปไว้แล้ว" : "",
                photos = reason == "Damaged" ? 3 : 0, plus = lines.Where(l => l.delta > 0).Sum(l => l.delta), minus = lines.Where(l => l.delta < 0).Sum(l => l.delta), cost,
                lines, by = i % 2 == 0 ? "สมศรี (คลัง)" : "วิชัย (คลัง)", at = DateTime.UtcNow.AddHours(-i * 11 - 2),
                approver = sts[i] is "Approved" or "Rejected" ? "มานพ (หัวหน้าคลัง)" : null, approvedAt = sts[i] is "Approved" or "Rejected" ? DateTime.UtcNow.AddHours(-i * 11 + 1) : (DateTime?)null,
                rejectNote = sts[i] == "Rejected" ? "ไม่มีรูปประกอบ ขอรูปก่อน" : null, needLevel = cost > 2000 ? "manager" : "lead",
                fromCount = i == 3 ? "CC-2612-0004" : null,
            });
        }
        return _adj = list;
    }

    [HttpGet("Adjust/Data")]
    public IActionResult AdjustData(string? tab, string? q)
    {
        var all = Adjs().Select(x => (dynamic)x).ToList();
        var rows = all.Where(x => tab is null or "all" || (string)x.status == tab switch { "draft" => "Draft", "wait" => "Pending", "done" => "Approved", "rej" => "Rejected", _ => "" })
            .Where(x => Hit(q, (string)x.no, (string)x.reason) || ((IEnumerable<dynamic>)x.lines).Any(l => Hit(q, (string)l.sku, (string)l.loc)));
        var counts = new[] { ("all", all.Count), ("draft", all.Count(x => x.status == "Draft")), ("wait", all.Count(x => x.status == "Pending")), ("done", all.Count(x => x.status == "Approved")), ("rej", all.Count(x => x.status == "Rejected")) };
        return Json(Page(rows.Select(x => (object)x), counts));
    }

    [HttpGet("Adjust/Get/{id}")]
    public IActionResult AdjustGet(string id)
    {
        var x = Adjs().Select(a => (dynamic)a).FirstOrDefault(a => a.id == id);
        return x is null ? NotFound(new { error = "ไม่พบใบปรับยอด" }) : Json(new { id, head = x, lines = x.lines });
    }

    [HttpGet("Adjust/Stock")]
    public IActionResult AdjustStock(string? q) => Json(Stock().Where(s => Hit(q, s.Loc, s.Sku, s.Name, s.Lot, s.Lpn)).Take(60)
        .Select(s => new { id = s.Id, loc = s.Loc, zone = s.Zone, sku = s.Sku, name = s.Name, uom = s.Uom, lot = s.Lot, exp = s.Exp, lpn = s.Lpn, onHand = s.OnHand, alloc = s.Alloc, owner = s.Owner }));

    // ---------------- Counts ----------------
    [HttpGet("Counts")]
    public IActionResult Counts() { ViewBag.WarehouseCode = WhCode; return View("~/Views/Inventory/Counts.cshtml"); }

    private static List<object>? _cc;
    private static List<object> Ccs()
    {
        if (_cc is not null) return _cc;
        var r = new Random(5); var st = Stock().Where(s => s.Zone[0] != 'R').ToList(); var list = new List<object>();
        var defs = new[]
        {
            ("Review", "loc", "ทางเดิน 01-02 ทุกชั้น", true), ("Counting", "abc", "สินค้ากลุ่ม A (หมุนเร็ว) รอบสัปดาห์", true), ("Planned", "sku", "SMP-005, SMP-009 (ใกล้หมดอายุ)", false),
            ("Closed", "loc", "ทางเดิน 03 ชั้น 1-2", true), ("Closed", "random", "สุ่ม 20 ตำแหน่ง", true), ("Cancelled", "loc", "ทางเดิน 05", false),
        };
        for (var i = 0; i < defs.Length; i++)
        {
            var (status, type, scope, blind) = defs[i];
            var pick = st.Skip(i * 3 % st.Count).Take(6 + r.Next(6)).ToList();
            var lines = pick.Select((s, k) =>
            {
                var counted = status is "Planned" or "Cancelled" ? (decimal?)null : status == "Counting" && k > pick.Count / 2 ? null : s.OnHand + (k % 4 == 1 ? -(1 + r.Next(3)) : k % 5 == 3 ? 2 : 0);
                var re = counted is { } c && Math.Abs(c - s.OnHand) > 1 && status != "Counting" ? s.OnHand + (k % 4 == 1 ? -1 : 0) : (decimal?)null;
                var fin = re ?? counted;
                return new { id = $"{i}-{k}", loc = s.Loc, sku = s.Sku, name = s.Name, uom = s.Uom, lot = s.Lot, sys = s.OnHand, c1 = counted, c2 = re, diff = fin is { } v ? v - s.OnHand : (decimal?)null,
                    by = counted is null ? null : k % 2 == 0 ? "สมศรี" : "อรุณ", cost = Skus.First(x => x.Code == s.Sku).Cost };
            }).ToList();
            var cnt = lines.Count(l => l.c1 != null); var vr = lines.Count(l => l.diff is { } d && d != 0);
            list.Add(new
            {
                id = $"CC-2612-{7 - i:0000}", no = $"CC-2612-{7 - i:0000}", status, type, scope, blind, freeze = type == "loc", recountPct = 2, counters = i % 2 == 0 ? "สมศรี, อรุณ" : "วิชัย",
                due = Today.AddDays(i < 3 ? i : -i), lines, total = lines.Count, counted = cnt, variance = vr,
                net = lines.Sum(l => l.diff ?? 0), value = lines.Sum(l => (l.diff ?? 0) * l.cost), adj = status == "Closed" && vr > 0 ? $"ADJ-2612-{8 - i:0000}" : null,
                by = "มานพ (หัวหน้าคลัง)", at = DateTime.UtcNow.AddDays(-i - 1),
            });
        }
        return _cc = list;
    }

    [HttpGet("Counts/Data")]
    public IActionResult CountsData(string? tab, string? q)
    {
        var all = Ccs().Select(x => (dynamic)x).ToList();
        string? want = tab switch { "plan" => "Planned", "run" => "Counting", "review" => "Review", "done" => "Closed", _ => null };
        var rows = all.Where(x => want is null || x.status == want).Where(x => Hit(q, (string)x.no, (string)x.scope));
        var counts = new[] { ("all", all.Count(x => x.status != "Cancelled")), ("plan", all.Count(x => x.status == "Planned")), ("run", all.Count(x => x.status == "Counting")), ("review", all.Count(x => x.status == "Review")), ("done", all.Count(x => x.status == "Closed")) };
        return Json(Page(rows.Select(x => (object)x), counts));
    }

    [HttpGet("Counts/Get/{id}")]
    public IActionResult CountsGet(string id)
    {
        var x = Ccs().Select(a => (dynamic)a).FirstOrDefault(a => a.id == id);
        return x is null ? NotFound(new { error = "ไม่พบรอบนับ" }) : Json(new { id, head = x, lines = x.lines });
    }

    // ---------------- Putaway ----------------
    [HttpGet("Putaway")]
    public IActionResult Putaway() { ViewBag.WarehouseCode = WhCode; return View("~/Views/Inventory/Putaway.cshtml"); }

    private static List<object>? _pa;
    private static List<object> Pas()
    {
        if (_pa is not null) return _pa;
        var r = new Random(3); var list = new List<object>();
        var who = new[] { null, "อรุณ", null, "วิชัย", null, null, "อรุณ", null, null };
        for (var i = 0; i < 9; i++)
        {
            var s = Skus[(i * 5) % Skus.Length]; var age = i * 70 + r.Next(40);
            var stt = i == 7 ? "Done" : who[i] is null ? "Waiting" : "Assigned";
            var sameSku = i % 3 != 2;
            list.Add(new
            {
                id = $"PA-{i + 1}", lpn = $"LPN2409{11 + i}", gr = $"GR-2612-00{50 - i / 2}", sku = s.Code, name = s.Name, uom = s.Uom, owner = i % 4 == 3 ? "SELF" : "SAMPLE",
                lot = s.Lot ? $"L2612{10 + i}-1" : null, exp = s.Lot ? Today.AddDays(200 + i * 13) : (DateTime?)null, qty = 12 * (1 + r.Next(6)), from = i % 2 == 0 ? "RECV-01" : "RECV-02",
                received = DateTime.UtcNow.AddMinutes(-age), age, status = stt, assignee = who[i],
                to = $"0{1 + i % 6}-1{1 + i % 4}-0{1 + i % 3}-01", toFree = 60 + r.Next(35), rule = sameSku ? "same" : "empty",
                done = stt == "Done" ? DateTime.UtcNow.AddMinutes(-20) : (DateTime?)null,
                alts = new[]
                {
                    new { loc = $"0{1 + i % 6}-1{1 + i % 4}-0{1 + i % 3}-01", why = sameSku ? "มี " + s.Code + " อยู่แล้ว · ใกล้ช่องหยิบ" : "ช่องว่าง โซนสำรอง ใกล้ทางเดินหลัก", free = 60 + r.Next(35), dist = 12 + i },
                    new { loc = $"0{2 + i % 5}-1{2 + i % 3}-02-02", why = "ช่องว่าง ขนาดพอดีพาเลท", free = 100, dist = 25 + i },
                    new { loc = $"0{3 + i % 4}-15-03-01", why = "ชั้นบน รับน้ำหนักได้", free = 80, dist = 40 + i },
                },
            });
        }
        return _pa = list;
    }

    [HttpGet("Putaway/Data")]
    public IActionResult PutawayData(string? tab, string? q)
    {
        var all = Pas().Select(x => (dynamic)x).ToList();
        Func<dynamic, bool> f = tab switch
        {
            "wait" => x => x.status != "Done", "late" => x => x.status != "Done" && x.age > 240, "asg" => x => x.status == "Assigned", "done" => x => x.status == "Done", _ => x => x.status != "Done",
        };
        var rows = all.Where(f).Where(x => Hit(q, (string)x.lpn, (string)x.sku, (string)x.name, (string)x.gr, (string)x.to));
        var counts = new[] { ("wait", all.Count(x => x.status != "Done")), ("late", all.Count(x => x.status != "Done" && x.age > 240)), ("asg", all.Count(x => x.status == "Assigned")), ("done", all.Count(x => x.status == "Done") + 23) };
        return Json(Page(rows.Select(x => (object)x), counts));
    }

    [HttpGet("Putaway/Get/{id}")]
    public IActionResult PutawayGet(string id)
    {
        var x = Pas().Select(a => (dynamic)a).FirstOrDefault(a => a.id == id);
        return x is null ? NotFound(new { error = "ไม่พบรายการ" }) : Json(new { id, head = x });
    }
}
