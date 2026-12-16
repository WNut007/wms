using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// MOCKUP 2026-12-16: new Pick page (pick jobs = one order or a batch of orders picked in one walk,
// lines in route order, sort to totes). Mock data only; nothing is saved. Real build replaces the
// legacy /PickTasks list + Detail after Nut007 OKs the screens.
[Authorize]
[Route("Outbound/Picks")]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed class OutboundPicksController : Controller
{
    private readonly ICurrentUser _user;
    public OutboundPicksController(ICurrentUser user) => _user = user;

    [HttpGet("")]
    public IActionResult Index()
    {
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Pickers = Pickers;
        return View("~/Views/Outbound/Picks.cshtml");
    }

    // ---------- mock data ----------
    private sealed record Prod(string Code, string Name, string Unit, bool Lot);
    private static readonly Prod[] Prods =
    {
        new("SMP-001", "เสื้อยืดคอกลม สีขาว M", "ตัว", false), new("SMP-002", "เสื้อยืดคอกลม สีดำ L", "ตัว", false),
        new("SMP-003", "กางเกงยีนส์ ขากระบอก 32", "ตัว", false), new("SMP-004", "ครีมกันแดด SPF50 50ml", "หลอด", true),
        new("SMP-005", "เซรั่มวิตามินซี 30ml", "ขวด", true), new("SMP-006", "แก้วเก็บความเย็น 900ml", "ใบ", false),
        new("SMP-007", "หูฟังบลูทูธ รุ่น X2", "ชิ้น", false), new("SMP-008", "สายชาร์จ USB-C 1m", "เส้น", false),
        new("SMP-009", "กาแฟดริป 10 ซอง", "กล่อง", true), new("SMP-010", "ผงซักฟอก 900g", "ถุง", true),
        new("SMP-011", "กระเป๋าผ้าแคนวาส", "ใบ", false), new("SMP-012", "ถุงเท้าข้อสั้น แพ็ก 3", "แพ็ก", false),
    };
    private static readonly (string Code, string Name)[] Channels = { ("SHOPEE", "Shopee"), ("LAZADA", "Lazada"), ("TIKTOK", "TikTok Shop"), ("WEBSTORE", "Webstore"), ("MANUAL", "") };
    private static readonly string[] Carriers = { "Flash Express", "KEX (Kerry)", "J&T Express", "ไปรษณีย์ไทย" };
    private static readonly string[] Pickers = { "สมชาย ใจดี", "วิภา ศรีสุข", "อนันต์ แก้วมณี", "มาลี ทองดี" };
    private static readonly string[] Names = { "Ananya Srisuk", "ณัฐพล วงศ์ใหญ่", "Kanokwan P.", "บริษัท สยามเทรด จำกัด", "ปิยะดา มีสุข", "Tanawat R.", "ศิริพร คงดี", "Chalida K." };

    private sealed class Split { public string Tote = ""; public string So = ""; public decimal Qty; public decimal Picked; }
    private sealed class Line
    {
        public int Seq; public string Loc = ""; public string Zone = ""; public Prod P = Prods[0]; public string? Lot; public DateTime? Exp;
        public decimal Qty; public decimal Picked; public string Status = "Pending"; public string? Reason; public List<Split> Splits = new();
    }
    private sealed class Ord
    {
        public string Tote = ""; public string So = ""; public Guid Id; public (string Code, string Name) Ch; public string Customer = ""; public string Carrier = "";
        public DateTime ShipBy; public int Lines; public decimal Qty; public decimal Picked;
    }
    private sealed class Job
    {
        public Guid Id; public string No = ""; public string Type = "single"; public string Status = "Pending"; public string? Picker; public string Method = "";
        public DateTime CreatedAt; public DateTime? StartedAt; public DateTime? FinishedAt; public List<Line> Lines = new(); public List<Ord> Orders = new();
        public string? Note; public string Strategy = "STD-BATCH";
    }

    private static List<Job>? _jobs;
    private static readonly object Gate = new();

    private static List<Job> Jobs()
    {
        lock (Gate)
        {
            if (_jobs is not null) return _jobs;
            var rnd = new Random(41);
            var now = DateTime.UtcNow;
            var list = new List<Job>();
            var statuses = new[] { "Pending", "Pending", "Pending", "Pending", "Pending", "InProgress", "InProgress", "InProgress", "PartiallyPicked", "Picked", "Picked", "Picked", "Picked", "Picked", "Cancelled" };
            int soNo = 301;
            for (int i = 0; i < 26; i++)
            {
                var type = i % 4 == 0 ? "single" : i % 4 == 3 ? "zone" : "batch";
                var st = statuses[i % statuses.Length];
                var j = new Job
                {
                    Id = new Guid($"7a000000-0000-4000-8000-{i + 1:000000000000}"), No = $"PK-2612-{(120 - i):0000}", Type = type, Status = st,
                    CreatedAt = now.AddMinutes(-(12 + i * 23)),
                    Method = type == "single" ? "ใบเดียว · หยิบแล้วแพ็กต่อเลย" : type == "batch" ? "รวมหลายออเดอร์ · คัดแยกลงตะกร้าขณะหยิบ" : "แยกโซน · รวมที่จุดพักก่อนแพ็ก",
                };
                if (st != "Pending" || i % 3 == 1) j.Picker = Pickers[i % Pickers.Length];
                if (st is "InProgress" or "PartiallyPicked" or "Picked") j.StartedAt = j.CreatedAt.AddMinutes(4 + i % 5);
                if (st is "PartiallyPicked" or "Picked") j.FinishedAt = j.StartedAt!.Value.AddMinutes(9 + i % 13);
                j.Strategy = type == "single" ? "B2B-SINGLE" : type == "zone" ? "ZONE-COLD" : i % 5 == 2 ? "FLASH-SALE" : "STD-BATCH";
                if (st == "Cancelled") j.Note = "ยกเลิก: ลูกค้ายกเลิกออเดอร์ 1 ใบ สร้างงานใหม่แทน";
                var nOrd = type == "single" ? 1 : type == "batch" ? 4 + i % 9 : 6 + i % 7;
                for (int k = 0; k < nOrd; k++)
                {
                    var ch = Channels[(i + k) % Channels.Length];
                    j.Orders.Add(new Ord
                    {
                        Tote = type == "single" ? "" : $"T{k + 1:00}", So = $"SO-2612-{soNo++:0000}", Id = Guid.NewGuid(), Ch = ch, Customer = Names[(i * 3 + k) % Names.Length],
                        Carrier = Carriers[(i + k * 2) % Carriers.Length], ShipBy = now.AddHours(-3 + (i % 6) * 2 + k % 3),
                    });
                }
                // lines: each order 1-3 products at fixed bins; merge same bin+sku across orders (batch)
                var byKey = new Dictionary<string, Line>();
                foreach (var o in j.Orders)
                {
                    var nl = 1 + rnd.Next(3);
                    for (int x = 0; x < nl; x++)
                    {
                        var pi = rnd.Next(Prods.Length);
                        var p = Prods[pi];
                        var zone = type == "zone" ? (i % 2 == 0 ? "A" : "B") : (pi < 6 ? "A" : "B");
                        var aisle = pi < 6 ? 1 : 2;
                        var loc = $"0{aisle}-0{1 + pi % 4}-0{1 + pi % 3}-01";
                        if (type == "zone") loc = $"0{(zone == "A" ? 1 : 2)}-0{1 + pi % 4}-0{1 + pi % 3}-01";
                        var q = 1 + rnd.Next(p.Unit == "ตัว" ? 3 : 2);
                        var key = loc + p.Code;
                        if (!byKey.TryGetValue(key, out var ln))
                        {
                            ln = new Line { Loc = loc, Zone = zone, P = p, Lot = p.Lot ? $"L{2611 + pi % 3}-{10 + pi:00}" : null, Exp = p.Lot ? now.Date.AddDays(120 + pi * 17) : null };
                            byKey[key] = ln;
                        }
                        var sp = ln.Splits.FirstOrDefault(s => s.So == o.So);
                        if (sp is null) ln.Splits.Add(sp = new Split { Tote = o.Tote, So = o.So });
                        sp.Qty += q; ln.Qty += q; o.Qty += q; o.Lines++;
                    }
                }
                j.Lines = byKey.Values.OrderBy(l => l.Loc).ThenBy(l => l.P.Code).ToList();
                for (int s = 0; s < j.Lines.Count; s++)
                {
                    var l = j.Lines[s]; l.Seq = s + 1;
                    var done = st switch { "Picked" => 1, "PartiallyPicked" => s == 1 ? -1 : 1, "InProgress" => s < j.Lines.Count / 2 ? 1 : 0, _ => 0 };
                    if (done == -1) { l.Picked = Math.Max(0, l.Qty - 2); l.Status = l.Picked == 0 ? "Skipped" : "Short"; l.Reason = "ช่องว่าง / ของไม่พอตามระบบ"; }
                    else if (done > 0) { l.Picked = l.Qty; l.Status = "Picked"; }
                    foreach (var sp in l.Splits) sp.Picked = l.Status == "Picked" ? sp.Qty : 0;
                    if (l.Status is "Short" or "Skipped") { var left = l.Picked; foreach (var sp in l.Splits) { sp.Picked = Math.Min(sp.Qty, left); left -= sp.Picked; } }
                }
                foreach (var o in j.Orders) o.Picked = j.Lines.SelectMany(l => l.Splits).Where(sp => sp.So == o.So).Sum(sp => sp.Picked);
                list.Add(j);
            }
            return _jobs = list;
        }
    }

    private static object Row(Job j) => new
    {
        id = j.Id, no = j.No, type = j.Type, status = j.Status, picker = j.Picker, orders = j.Orders.Count, lines = j.Lines.Count,
        qty = j.Lines.Sum(l => l.Qty), picked = j.Lines.Sum(l => l.Picked), locs = j.Lines.Select(l => l.Loc).Distinct().Count(),
        zones = string.Join(",", j.Lines.Select(l => l.Zone).Distinct().OrderBy(z => z)),
        channels = j.Orders.Where(o => o.Ch.Name != "").Select(o => o.Ch.Code).Distinct().Select(c => new { code = c, name = Channels.First(x => x.Code == c).Name }),
        carriers = j.Orders.Select(o => o.Carrier).Distinct().ToList(), shipBy = j.Orders.Min(o => o.ShipBy),
        firstSo = j.Orders[0].So, customer = j.Orders[0].Customer,
        createdAt = j.CreatedAt, startedAt = j.StartedAt, finishedAt = j.FinishedAt,
        short_ = j.Lines.Count(l => l.Status is "Short" or "Skipped"), strategy = j.Strategy, strategyName = StratNames.GetValueOrDefault(j.Strategy),
    };

    private static readonly Dictionary<string, string> StratNames = new() { ["STD-BATCH"] = "มาตรฐาน รวมออเดอร์", ["FLASH-SALE"] = "แฟลชเซล Shopee", ["B2B-SINGLE"] = "B2B ใบเดียว", ["ZONE-COLD"] = "แยกโซนห้องเย็น" };

    // Printable pick sheet. mode=batch: whole job in location sequence (break=1 -> a heading per order);
    // mode=order: one page per order, each in location sequence.
    [HttpGet("Print/{id:guid}")]
    public IActionResult Print(Guid id, string? mode, bool brk = false)
    {
        var j = Jobs().FirstOrDefault(x => x.Id == id);
        if (j is null) return NotFound();
        var lines = j.Lines.SelectMany(l => l.Splits.Select(sp => new PickSheetLine(l.Seq, l.Loc, l.Zone, l.P.Code, l.P.Name, l.P.Unit, l.Lot, l.Exp, sp.Tote, sp.So, sp.Qty))).ToList();
        var sheet = new PickSheet(j.No, mode == "order" ? "order" : "batch", brk, j.Method, j.Strategy + " · " + StratNames.GetValueOrDefault(j.Strategy), j.Picker, j.CreatedAt,
            j.Orders.Select(o => new PickSheetOrder(o.Tote, o.So, o.Ch.Name, o.Customer, o.Carrier, o.ShipBy)).ToList(),
            j.Lines.Select(l => new PickSheetMerged(l.Seq, l.Loc, l.Zone, l.P.Code, l.P.Name, l.P.Unit, l.Lot, l.Exp, l.Qty, string.Join("  ", l.Splits.Select(sp => (sp.Tote == "" ? "" : sp.Tote + " ×") + sp.Qty.ToString("0.##"))))).ToList(),
            lines, User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value);
        return View("~/Views/Outbound/PickSheet.cshtml", sheet);
    }

    private static readonly Dictionary<string, string[]> Tabs = new()
    {
        ["open"] = new[] { "Pending", "InProgress", "PartiallyPicked" }, ["wait"] = new[] { "Pending" }, ["run"] = new[] { "InProgress" },
        ["short"] = new[] { "PartiallyPicked" }, ["done"] = new[] { "Picked" }, ["cancel"] = new[] { "Cancelled" },
    };

    [HttpGet("Data")]
    public IActionResult Data(string? tab, string? q, string? type, string? picker, string? zone, string? sort, int page = 1, int size = 50)
    {
        var all = Jobs();
        IEnumerable<Job> x = all;
        if (tab is not null && Tabs.TryGetValue(tab, out var sts)) x = x.Where(j => sts.Contains(j.Status));
        if (!string.IsNullOrWhiteSpace(q)) x = x.Where(j => j.No.Contains(q, StringComparison.OrdinalIgnoreCase) || j.Orders.Any(o => o.So.Contains(q, StringComparison.OrdinalIgnoreCase)) || j.Lines.Any(l => l.P.Code.Contains(q, StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrEmpty(type)) x = x.Where(j => j.Type == type);
        if (picker == "none") x = x.Where(j => j.Picker is null); else if (!string.IsNullOrEmpty(picker)) x = x.Where(j => j.Picker == picker);
        if (!string.IsNullOrEmpty(zone)) x = x.Where(j => j.Lines.Any(l => l.Zone == zone));
        x = (sort ?? "") switch
        {
            "sb" => x.OrderBy(j => j.Orders.Min(o => o.ShipBy)), "-sb" => x.OrderByDescending(j => j.Orders.Min(o => o.ShipBy)),
            "no" => x.OrderBy(j => j.No), "-no" => x.OrderByDescending(j => j.No), "qty" => x.OrderBy(j => j.Lines.Sum(l => l.Qty)), "-qty" => x.OrderByDescending(j => j.Lines.Sum(l => l.Qty)),
            _ => x.OrderBy(j => j.Status switch { "InProgress" => 0, "Pending" => 1, "PartiallyPicked" => 2, _ => 3 }).ThenBy(j => j.Orders.Min(o => o.ShipBy)),
        };
        var items = x.ToList();
        size = Math.Clamp(size, 10, 200);
        var counts = all.GroupBy(j => j.Status).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items = items.Skip((page - 1) * size).Take(size).Select(Row), total = items.Count, page, pageSize = size, totalPages = Math.Max(1, (items.Count + size - 1) / size), counts, pickers = Pickers });
    }

    [HttpGet("Get/{id:guid}")]
    public IActionResult Get(Guid id)
    {
        var j = Jobs().FirstOrDefault(x => x.Id == id);
        if (j is null) return NotFound(new { error = "ไม่พบงานหยิบ" });
        var ev = new List<object> { new { at = j.CreatedAt, who = "ระบบ (รอบจัดสรร ALB-2612-0007)", what = "สร้างงานหยิบ · " + j.Method } };
        if (j.Picker is not null) ev.Add(new { at = j.CreatedAt.AddMinutes(2), who = "หัวหน้ากะ", what = "มอบหมายให้ " + j.Picker });
        if (j.StartedAt is { } s) ev.Add(new { at = s, who = j.Picker, what = "เริ่มหยิบ (สแกนงานบนมือถือ)" });
        if (j.FinishedAt is { } f) ev.Add(new { at = f, who = j.Picker, what = j.Status == "Picked" ? "หยิบครบ ส่งเข้าสถานีแพ็ก" : "จบงานแบบหยิบไม่ครบ" });
        if (j.Status == "Cancelled") ev.Add(new { at = j.CreatedAt.AddMinutes(30), who = "หัวหน้ากะ", what = j.Note });
        return Json(new
        {
            id = j.Id,
            head = Row(j),
            method = j.Method, note = j.Note,
            lines = j.Lines.Select(l => new
            {
                seq = l.Seq, loc = l.Loc, zone = l.Zone, code = l.P.Code, name = l.P.Name, unit = l.P.Unit, lot = l.Lot, exp = l.Exp,
                qty = l.Qty, picked = l.Picked, status = l.Status, reason = l.Reason,
                splits = l.Splits.Select(sp => new { tote = sp.Tote, so = sp.So, qty = sp.Qty, picked = sp.Picked }),
            }),
            orders = j.Orders.Select(o => new
            {
                tote = o.Tote, so = o.So, channelCode = o.Ch.Code, channelName = o.Ch.Name, customer = o.Customer, carrier = o.Carrier, shipBy = o.ShipBy,
                lines = o.Lines, qty = o.Qty, picked = o.Picked,
            }),
            events = ev.AsEnumerable().Reverse(),
        });
    }

    // Generate dialog preview: how the selected allocated orders would be grouped.
    [HttpGet("Preview")]
    public IActionResult Preview(string? method, int maxOrders = 12, int maxQty = 60, bool byCarrier = false, bool byZone = false)
    {
        const int orders = 46, lines = 83; const decimal qty = 152;
        int jobs = method == "single" ? orders : method == "zone" ? 2 * (int)Math.Ceiling(orders / (double)Math.Max(1, maxOrders)) : (int)Math.Max(Math.Ceiling(orders / (double)Math.Max(1, maxOrders)), Math.Ceiling((double)qty / Math.Max(1, maxQty)));
        if (byCarrier && method != "single") jobs += 3;
        var per = method == "single" ? 1 : (int)Math.Ceiling(orders / (double)jobs);
        var rows = Enumerable.Range(0, Math.Min(jobs, 12)).Select(i =>
        {
            var o = method == "single" ? 1 : Math.Max(1, Math.Min(per, orders - i * per));
            return new
            {
                no = $"(ใหม่) {i + 1}", type = method ?? "batch", orders = o,
                qty = method == "single" ? 2 + i % 4 : (int)Math.Round(o * 3.3m) + i % 3, locs = method == "single" ? 1 + i % 3 : Math.Min(14, 4 + o / 2 + i % 3),
                zones = method == "zone" ? (i % 2 == 0 ? "A" : "B") : byZone ? (i % 2 == 0 ? "A" : "B") : "A,B", carrier = byCarrier ? Carriers[i % Carriers.Length] : "หลายขนส่ง",
            };
        });
        return Json(new { orders, lines, qty, jobs, rows });
    }
}

public sealed record PickSheet(string No, string Mode, bool Break, string Method, string Strategy, string? Picker, DateTime CreatedAt,
    List<PickSheetOrder> Orders, List<PickSheetMerged> Merged, List<PickSheetLine> Lines, string? Wh);
public sealed record PickSheetOrder(string Tote, string So, string Channel, string Customer, string Carrier, DateTime ShipBy);
public sealed record PickSheetMerged(int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, DateTime? Exp, decimal Qty, string Totes);
public sealed record PickSheetLine(int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, DateTime? Exp, string Tote, string So, decimal Qty);
