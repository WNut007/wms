using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-17, waiting for Nut007's OK): stock flow screens on the new shell, sample data only.
//   /Inventory/Lots     ล็อต / LPN (lot status hold / release, expiry, split LPN, what is inside an LPN)
//   /Inventory/Moves    ย้ายสต็อก (move docs: one item, whole LPN, replenish pick face, consolidate)
//   /Inventory/History  ความเคลื่อนไหว (stock ledger: every in / out / move with balance after)
// Nothing here writes to the database. Real build reads inventory.Lots / Pallets / StockMovements.
[Authorize]
[Route("Inventory")]
public sealed class InventoryFlowMockController : Controller
{
    private static readonly DateTime Today = DateTime.UtcNow.AddHours(7).Date;

    private static readonly (string Code, string Name, string Uom, string Owner)[] Skus =
    {
        ("SMP-001", "เซรั่มบำรุงผิว 30 ml", "ชิ้น", "SAMPLE"), ("SMP-002", "ครีมกันแดด SPF50", "หลอด", "SAMPLE"),
        ("BEA-0301", "ลิปสติก แมท 3.5 ก.", "แท่ง", "BEA"), ("BEA-0412", "แป้งพัฟ คุมมัน", "ตลับ", "BEA"),
        ("GRN-2040", "น้ำผลไม้รวม 1 ลิตร", "กล่อง", "GRN"), ("GRN-3310", "นมสด พาสเจอร์ไรส์ 2 ลิตร", "ขวด", "GRN"),
        ("SELF-BOX-M", "กล่องไปรษณีย์ ขนาด M", "ใบ", "SELF"), ("SMP-009", "น้ำผึ้งป่า 500 ก.", "ขวด", "SAMPLE"),
    };
    private static readonly string[] People = { "สมชาย ใจดี", "วิไล ศรีสุข", "ธนา รุ่งเรือง", "อรทัย แก้วมณี", "ระบบ" };

    private static object Page<T>(IEnumerable<T> rows, IEnumerable<(string Key, int Count)> counts, int page = 1, int size = 0)
    {
        var l = rows.ToList();
        if (size <= 0) size = Math.Max(1, l.Count);
        var pages = Math.Max(1, (int)Math.Ceiling(l.Count / (double)size));
        page = Math.Clamp(page, 1, pages);
        return new { items = l.Skip((page - 1) * size).Take(size), total = l.Count, page, pageSize = size, totalPages = pages, counts = counts.Select(c => new { status = c.Key, count = c.Count }) };
    }
    private static bool Hit(string? q, params string?[] f) => string.IsNullOrWhiteSpace(q) || f.Any(x => x?.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) == true);
    private static string Loc(Random r) => $"0{1 + r.Next(4)}-{1 + r.Next(12):00}-0{1 + r.Next(5)}-0{1 + r.Next(2)}";

    // ---------------- Lots + LPN ----------------
    private sealed record Lot(int Id, string No, int Sku, DateTime Mfg, DateTime? Exp, string Status, decimal Qty, decimal Alloc, int Locs, int Lpns, string Supplier, string Recv, string? Reason);
    private sealed record Lpn(int Id, string No, string Type, string Loc, string Zone, int Skus, decimal Qty, string Status, string? Lot, string Owner, DateTime Created, decimal Kg);

    private static List<Lot>? _lots;
    private static List<Lot> Lots()
    {
        if (_lots is not null) return _lots;
        var r = new Random(11); var l = new List<Lot>(); var id = 1;
        for (var i = 0; i < Skus.Length; i++)
            for (var k = 0; k < 3 + r.Next(3); k++)
            {
                var food = Skus[i].Owner == "GRN"; var mfg = food ? Today.AddDays(-2 - r.Next(k == 3 ? 75 : 40)) : Today.AddDays(-20 - r.Next(300));
                DateTime? exp = Skus[i].Code == "SELF-BOX-M" ? null : mfg.AddDays(food ? 30 + r.Next(40) : 365 + r.Next(400));
                var left = exp is null ? 999 : (exp.Value - Today).Days;
                var st = left < 0 ? "Expired" : id % 11 == 4 ? "Hold" : id % 13 == 6 ? "Quarantine" : "Available";
                var qty = left < 0 ? 12 + r.Next(40) : 48 * (1 + r.Next(30));
                l.Add(new Lot(id++, $"L{mfg:yyMMdd}-{k + 1}", i, mfg, exp, st, qty, st == "Available" ? Math.Round(qty * r.Next(0, 40) / 100m) : 0, 1 + r.Next(5), 1 + r.Next(6),
                    food ? "บจก. กรีนฟาร์ม" : Skus[i].Owner == "BEA" ? "Beauty Lab Co." : "ผู้ผลิตตัวอย่าง", $"GR-{mfg.AddDays(3):yyMMdd}-{r.Next(1, 40):0000}",
                    st == "Hold" ? "รอผล QC จากผู้ผลิต" : st == "Quarantine" ? "บรรจุภัณฑ์บุบ รอตรวจ" : null));
            }
        return _lots = l;
    }
    private static List<Lpn>? _lpns;
    private static List<Lpn> Lpns()
    {
        if (_lpns is not null) return _lpns;
        var r = new Random(12); var l = new List<Lpn>();
        for (var i = 1; i <= 140; i++)
        {
            var lot = Lots()[r.Next(Lots().Count)]; var mixed = i % 9 == 0;
            var type = i % 5 == 0 ? "Carton" : i % 17 == 0 ? "Tote" : "Pallet";
            var st = i % 23 == 0 ? "Hold" : i % 7 == 0 ? "Staged" : i % 29 == 0 ? "InTransit" : "Stored";
            var loc = st == "Staged" ? $"STG-{1 + r.Next(8):00}" : st == "InTransit" ? "IN-TRANSIT" : Loc(r);
            var qty = type == "Pallet" ? 96 * (1 + r.Next(8)) : 6 * (1 + r.Next(10));
            l.Add(new Lpn(i, $"LPN{240100 + i * 7}", type, loc, loc.StartsWith("STG") ? "STG" : loc.StartsWith("IN") ? "—" : loc[..2] == "01" || loc[..2] == "02" ? "A" : "B",
                mixed ? 2 + r.Next(4) : 1, qty, st, mixed ? null : lot.No, Skus[lot.Sku].Owner, Today.AddDays(-r.Next(120)).AddHours(7 + r.Next(10)), Math.Round(qty * 0.42m)));
        }
        return _lpns = l;
    }

    [HttpGet("Lots")] public IActionResult LotsPage() => View("~/Views/Inventory/Lots.cshtml");

    [HttpGet("Lots/Data")]
    public IActionResult LotsData(string view = "lot", string tab = "all", string? q = null, string? owner = null, int page = 1, int size = 50)
    {
        if (view == "lpn")
        {
            var all = Lpns().Where(x => owner is null or "" || x.Owner == owner).ToList();
            var counts = new[] { ("all", all.Count), ("stored", all.Count(x => x.Status == "Stored")), ("staged", all.Count(x => x.Status == "Staged")), ("mixed", all.Count(x => x.Skus > 1)), ("hold", all.Count(x => x.Status is "Hold" or "InTransit")) };
            Func<Lpn, bool> f = tab switch { "stored" => x => x.Status == "Stored", "staged" => x => x.Status == "Staged", "mixed" => x => x.Skus > 1, "hold" => x => x.Status is "Hold" or "InTransit", _ => _ => true };
            return Json(Page(all.Where(f).Where(x => Hit(q, x.No, x.Loc, x.Lot, x.Owner)).Select(x => new
            {
                id = "P:" + x.Id, no = x.No, type = x.Type, loc = x.Loc, zone = x.Zone, skus = x.Skus, qty = x.Qty, status = x.Status, lot = x.Lot, owner = x.Owner, created = x.Created, kg = x.Kg,
            }), counts, page, size));
        }
        var lots = Lots().Where(x => owner is null or "" || Skus[x.Sku].Owner == owner).ToList();
        int Left(Lot x) => x.Exp is null ? 9999 : (x.Exp.Value - Today).Days;
        var c = new[] { ("all", lots.Count), ("avail", lots.Count(x => x.Status == "Available")), ("near", lots.Count(x => x.Status == "Available" && Left(x) <= 30)), ("hold", lots.Count(x => x.Status is "Hold" or "Quarantine")), ("exp", lots.Count(x => x.Status == "Expired")) };
        Func<Lot, bool> lf = tab switch { "avail" => x => x.Status == "Available", "near" => x => x.Status == "Available" && Left(x) <= 30, "hold" => x => x.Status is "Hold" or "Quarantine", "exp" => x => x.Status == "Expired", _ => _ => true };
        return Json(Page(lots.Where(lf).Where(x => Hit(q, x.No, Skus[x.Sku].Code, Skus[x.Sku].Name, Skus[x.Sku].Owner)).OrderBy(x => x.Exp ?? DateTime.MaxValue).Select(x => new
        {
            id = "L:" + x.Id, no = x.No, sku = Skus[x.Sku].Code, name = Skus[x.Sku].Name, uom = Skus[x.Sku].Uom, owner = Skus[x.Sku].Owner, mfg = x.Mfg, exp = x.Exp, left = x.Exp is null ? (int?)null : Left(x),
            status = x.Status, qty = x.Qty, alloc = x.Alloc, free = x.Status == "Available" ? x.Qty - x.Alloc : 0, locs = x.Locs, lpns = x.Lpns,
        }), c, page, size));
    }

    [HttpGet("Lots/Get")]
    public IActionResult LotsGet(string id)
    {
        var r = new Random(id.GetHashCode() & 0xffff);
        if (id.StartsWith("P:"))
        {
            var p = Lpns().FirstOrDefault(x => x.Id.ToString() == id[2..]); if (p is null) return NotFound();
            var lines = Enumerable.Range(0, p.Skus).Select(k => { var lot = Lots()[(p.Id * 3 + k * 5) % Lots().Count]; var s = Skus[lot.Sku]; return new { sku = s.Code, name = s.Name, uom = s.Uom, lot = p.Lot ?? lot.No, exp = lot.Exp, qty = p.Skus == 1 ? p.Qty : Math.Round(p.Qty / p.Skus), alloc = k == 0 && p.Status == "Staged" ? Math.Round(p.Qty / p.Skus) : 0m }; }).ToList();
            return Json(new
            {
                id = "P:" + p.Id, kind = "lpn",
                head = new { code = p.No, type = p.Type, loc = p.Loc, zone = p.Zone, status = p.Status, owner = p.Owner, skus = p.Skus, qty = p.Qty, kg = p.Kg, created = p.Created, parent = p.Type == "Carton" && p.Id % 2 == 0 ? $"LPN{240100 + (p.Id - 1) * 7}" : "", ssc = $"(00) 0885{p.Id:000000}{r.Next(1000, 9999)}", note = "" },
                lines,
                moves = Enumerable.Range(0, 3 + r.Next(3)).Select(k => new { at = p.Created.AddDays(k * 4).AddHours(k), type = k == 0 ? "Receive" : k == 1 ? "Putaway" : "Move", from = k == 0 ? "—" : k == 1 ? "RCV-0" + (1 + r.Next(8)) : Loc(r), to = k == 0 ? "RCV-0" + (1 + r.Next(8)) : Loc(r), doc = k == 0 ? $"GR-{p.Created:yyMMdd}-00{k + 4}" : $"MV-{p.Created.AddDays(k * 4):yyMMdd}-0{10 + k}", by = People[r.Next(4)] }).ToList(),
            });
        }
        var l = Lots().FirstOrDefault(x => x.Id.ToString() == id.Replace("L:", "")); if (l is null) return NotFound();
        var s = Skus[l.Sku];
        return Json(new
        {
            id = "L:" + l.Id, kind = "lot",
            head = new { code = l.No, sku = s.Code, name = s.Name, uom = s.Uom, owner = s.Owner, mfg = l.Mfg, exp = l.Exp, left = l.Exp is null ? (int?)null : (l.Exp.Value - Today).Days, status = l.Status, qty = l.Qty, alloc = l.Alloc, locs = l.Locs, lpns = l.Lpns,
                supplier = l.Supplier, recv = l.Recv, supplierLot = "SUP-" + l.No[1..], coo = s.Owner == "BEA" ? "เกาหลีใต้" : "ไทย", reason = l.Reason ?? "", shelf = s.Owner == "GRN" ? 45 : 720, minShip = s.Owner == "GRN" ? 7 : 90, attr1 = s.Owner == "BEA" ? "สี #04 Rose" : "", note = "" },
            stock = Enumerable.Range(0, l.Locs).Select(k => new { loc = Loc(r), lpn = k < l.Lpns ? $"LPN{240100 + r.Next(140) * 7}" : "—", qty = Math.Round(l.Qty / l.Locs), alloc = k == 0 ? l.Alloc : 0, status = l.Status }).ToList(),
            orders = l.Alloc > 0 ? Enumerable.Range(0, 1 + r.Next(4)).Select(k => new { so = $"SO-{Today.AddDays(-k):yyMMdd}-{r.Next(1, 90):0000}", shop = k % 2 == 0 ? "Shopee · Sample Official" : "Lazada · Sample", qty = Math.Round(l.Alloc / (k + 1)), stage = k == 0 ? "หยิบแล้ว" : "จัดสรรแล้ว" }).ToList<object>() : new List<object>(),
            hist = LotHist(l),
        });
    }

    private sealed record H(DateTime at, string by, string what);
    private static List<H> LotHist(Lot l)
    {
        var h = new List<H> { new(l.Mfg.AddDays(3).AddHours(9), "ระบบ", $"สร้างล็อตจากใบรับ {l.Recv}") };
        if (l.Status is "Hold" or "Quarantine") h.Add(new(Today.AddDays(-2).AddHours(14), People[1], $"เปลี่ยนสถานะ ใช้ได้ → {(l.Status == "Hold" ? "กัก" : "กักตรวจ")} · {l.Reason}"));
        if (l.Status == "Expired") h.Add(new(l.Exp!.Value.AddHours(0), "ระบบ", "หมดอายุ ย้ายออกจากการจัดสรรอัตโนมัติ"));
        return h;
    }
    private static List<H> MvHist(Mv m, int id)
    {
        var h = new List<H> { new(m.Created, m.Type == "replen" ? "ระบบ" : People[id % 4], "สร้างใบย้าย") };
        if (m.Status != "Open") h.Add(new(m.Created.AddMinutes(8), m.Who ?? "", "เริ่มย้าย (สแกนบนมือถือ)"));
        if (m.Done is not null) h.Add(new(m.Done.Value, m.Who ?? "", "ย้ายครบ ปิดใบ"));
        if (m.Status == "Cancelled") h.Add(new(m.Created.AddHours(1), People[0], "ยกเลิก · ของอยู่ช่องเดิมแล้ว"));
        return h;
    }

    // ---------------- Move docs ----------------
    private sealed record Mv(int Id, string No, string Type, string Status, int Lines, decimal Qty, string From, string To, string? Who, DateTime Created, DateTime? Done, string Reason, int Prio);
    private static List<Mv>? _mvs;
    private static List<Mv> Mvs()
    {
        if (_mvs is not null) return _mvs;
        var r = new Random(13); var l = new List<Mv>(); var types = new[] { "item", "lpn", "replen", "replen", "consol" };
        for (var i = 1; i <= 46; i++)
        {
            var t = types[r.Next(types.Length)]; var at = Today.AddDays(-(i / 5)).AddHours(8 + r.Next(9)).AddMinutes(r.Next(60));
            var st = i <= 4 ? "Open" : i <= 9 ? "Doing" : i == 21 ? "Cancelled" : "Done";
            l.Add(new Mv(i, $"MV-{at:yyMMdd}-{100 - i:000}", t, st, t == "lpn" ? 1 + r.Next(3) : 1 + r.Next(8), 12 * (1 + r.Next(40)),
                t == "replen" ? "B" : t == "consol" ? "A" : r.Next(2) == 0 ? "A" : "B", t == "replen" ? "PF" : t == "consol" ? "A" : r.Next(2) == 0 ? "B" : "BULK",
                st == "Open" && i % 2 == 0 ? null : People[r.Next(4)], at, st == "Done" ? at.AddMinutes(20 + r.Next(90)) : null,
                t == "replen" ? "หน้าหยิบต่ำกว่าจุดเติม" : t == "consol" ? "รวมช่องเศษ เพิ่มช่องว่าง" : t == "lpn" ? "จัดโซนใหม่" : "ของวางผิดช่อง", t == "replen" ? 1 : 2));
        }
        return _mvs = l;
    }

    [HttpGet("Moves")] public IActionResult MovesPage() => View("~/Views/Inventory/Moves.cshtml");

    [HttpGet("Moves/Data")]
    public IActionResult MovesData(string tab = "all", string? q = null, string? type = null)
    {
        var all = Mvs().Where(x => type is null or "" || x.Type == type).ToList();
        var counts = new[] { ("all", all.Count), ("open", all.Count(x => x.Status == "Open")), ("doing", all.Count(x => x.Status == "Doing")), ("replen", all.Count(x => x.Type == "replen" && x.Status != "Done" && x.Status != "Cancelled")), ("done", all.Count(x => x.Status == "Done" && x.Done >= Today)) };
        Func<Mv, bool> f = tab switch { "open" => x => x.Status == "Open", "doing" => x => x.Status == "Doing", "replen" => x => x.Type == "replen" && x.Status is "Open" or "Doing", "done" => x => x.Status == "Done" && x.Done >= Today, _ => _ => true };
        return Json(Page(all.Where(f).Where(x => Hit(q, x.No, x.Who, x.From, x.To)).Select(x => new
        {
            id = x.Id, no = x.No, type = x.Type, status = x.Status, lines = x.Lines, qty = x.Qty, from = x.From, to = x.To, who = x.Who, created = x.Created, done = x.Done, reason = x.Reason, prio = x.Prio,
        }), counts));
    }

    [HttpGet("Moves/Get/{id:int}")]
    public IActionResult MovesGet(int id)
    {
        var m = Mvs().FirstOrDefault(x => x.Id == id); if (m is null) return NotFound();
        var r = new Random(id * 31);
        var lines = Enumerable.Range(1, m.Lines).Select(k =>
        {
            var lot = Lots()[(id * 7 + k * 3) % Lots().Count]; var s = Skus[lot.Sku]; var qty = Math.Round(m.Qty / m.Lines);
            var from = m.From == "A" ? $"0{1 + r.Next(2)}-{1 + r.Next(12):00}-0{1 + r.Next(5)}-0{1 + r.Next(2)}" : $"0{3 + r.Next(2)}-{1 + r.Next(12):00}-0{2 + r.Next(4)}-0{1 + r.Next(2)}";
            var to = m.To == "PF" ? $"PF-{1 + r.Next(2):00}-{1 + r.Next(20):00}-0{1 + r.Next(3)}" : m.To == "BULK" ? $"BULK-{1 + r.Next(20):00}" : $"0{1 + r.Next(4)}-{1 + r.Next(12):00}-0{1 + r.Next(5)}-0{1 + r.Next(2)}";
            var st = m.Status == "Done" ? "Done" : m.Status == "Doing" && k <= m.Lines / 2 ? "Done" : m.Status == "Cancelled" ? "Cancelled" : "Open";
            return new { no = k, from, sku = s.Code, name = s.Name, uom = s.Uom, lot = lot.No, lpn = m.Type == "lpn" || k % 3 == 0 ? $"LPN{240100 + r.Next(140) * 7}" : "", qty, avail = qty + 24 * r.Next(0, 5), to, suggest = to, done = st == "Done" ? qty : 0, status = st };
        }).ToList();
        return Json(new
        {
            id = m.Id,
            head = new { code = m.No, type = m.Type, status = m.Status, reason = m.Reason, who = m.Who ?? "", prio = m.Prio, created = m.Created, done = m.Done, by = People[id % 4], from = m.From, to = m.To, note = m.Type == "replen" ? "สร้างอัตโนมัติจากกฎเติมหน้าหยิบ (Min 24 / Max 120)" : "", scan = true },
            lines,
            hist = MvHist(m, id),
        });
    }

    // ---------------- Movement history (ledger) ----------------
    private sealed record Mvt(int Id, DateTime At, string Type, string Doc, int Sku, string? Lot, string? Lpn, string From, string To, decimal Qty, decimal Bal, string By);
    private static List<Mvt>? _mvts;
    private static List<Mvt> Mvts()
    {
        if (_mvts is not null) return _mvts;
        var r = new Random(14); var l = new List<Mvt>(); var bal = new decimal[Skus.Length];
        for (var i = 0; i < Skus.Length; i++) bal[i] = 2000 + r.Next(3000);
        var types = new[] { "Receive", "Putaway", "Pick", "Pick", "Pick", "Ship", "Move", "Replen", "Adjust", "Count", "Return", "Transfer" };
        for (var i = 1; i <= 620; i++)
        {
            var at = DateTime.UtcNow.AddHours(7).AddMinutes(-i * 37 - r.Next(30)); var t = types[r.Next(types.Length)]; var s = r.Next(Skus.Length);
            var lot = Lots().Where(x => x.Sku == s).Select(x => x.No).FirstOrDefault();
            decimal q = t switch { "Receive" => 48 * (1 + r.Next(10)), "Return" => 1 + r.Next(3), "Pick" or "Ship" => -(1 + r.Next(12)), "Adjust" => r.Next(2) == 0 ? -(1 + r.Next(4)) : 1 + r.Next(3), "Count" => -(1 + r.Next(3)), "Transfer" => -(24 * (1 + r.Next(4))), _ => 12 * (1 + r.Next(8)) };
            var internalMove = t is "Putaway" or "Move" or "Replen";
            var from = t switch { "Receive" => "—", "Return" => "—", "Putaway" => $"RCV-0{1 + r.Next(8)}", "Ship" => $"STG-0{1 + r.Next(8)}", "Replen" => Loc(r), _ => Loc(r) };
            var to = t switch { "Pick" => $"TOTE-{r.Next(1, 40):00}", "Ship" => "—", "Transfer" => "IN-TRANSIT", "Receive" => $"RCV-0{1 + r.Next(8)}", "Return" => "RET-01", "Replen" => $"PF-0{1 + r.Next(2)}-{1 + r.Next(20):00}-01", "Adjust" or "Count" => from, _ => Loc(r) };
            if (!internalMove) bal[s] -= q; // walking backwards in time
            var doc = t switch { "Receive" => $"GR-{at:yyMMdd}-{r.Next(1, 40):0000}", "Putaway" => $"PA-{at:yyMMdd}-{r.Next(1, 90):000}", "Pick" => $"PK-{at:yyMMdd}-{r.Next(1, 200):0000}", "Ship" => $"SHP-{at:yyMMdd}-{r.Next(1, 300):0000}", "Adjust" => $"ADJ-{at:yyMMdd}-{r.Next(1, 20):0000}", "Count" => $"CYC-{at:yyMMdd}-{r.Next(1, 9):0000}", "Return" => $"RT-{at:yyMMdd}-{r.Next(1, 40):000}", "Transfer" => $"TRN-{at:yyMMdd}-{r.Next(1, 9):0000}", _ => $"MV-{at:yyMMdd}-{r.Next(1, 99):000}" };
            l.Add(new Mvt(i, at, t, doc, s, lot, t is "Putaway" or "Move" && r.Next(3) == 0 ? $"LPN{240100 + r.Next(140) * 7}" : null, from, to, internalMove ? Math.Abs(q) : q, bal[s] + (internalMove ? 0 : q), t is "Count" or "Replen" && r.Next(2) == 0 ? "ระบบ" : People[r.Next(4)]));
        }
        return _mvts = l;
    }
    private static string Group(string t) => t switch { "Receive" or "Return" => "in", "Pick" or "Ship" or "Transfer" => "out", "Adjust" or "Count" => "adj", _ => "int" };

    [HttpGet("History")] public IActionResult HistoryPage() => View("~/Views/Inventory/History.cshtml");

    [HttpGet("History/Data")]
    public IActionResult HistoryData(string tab = "all", string? q = null, string? type = null, string range = "7", string? owner = null, int page = 1, int size = 50)
    {
        var from = range switch { "0" => Today, "30" => Today.AddDays(-30), "90" => Today.AddDays(-90), _ => Today.AddDays(-7) };
        var all = Mvts().Where(x => x.At >= from).Where(x => type is null or "" || x.Type == type).Where(x => owner is null or "" || Skus[x.Sku].Owner == owner).ToList();
        var counts = new[] { ("all", all.Count), ("in", all.Count(x => Group(x.Type) == "in")), ("out", all.Count(x => Group(x.Type) == "out")), ("int", all.Count(x => Group(x.Type) == "int")), ("adj", all.Count(x => Group(x.Type) == "adj")) };
        return Json(Page(all.Where(x => tab == "all" || Group(x.Type) == tab).Where(x => Hit(q, x.Doc, Skus[x.Sku].Code, Skus[x.Sku].Name, x.Lot, x.Lpn, x.From, x.To)).Select(x => new
        {
            id = x.Id, at = x.At, type = x.Type, grp = Group(x.Type), doc = x.Doc, sku = Skus[x.Sku].Code, name = Skus[x.Sku].Name, uom = Skus[x.Sku].Uom, owner = Skus[x.Sku].Owner,
            lot = x.Lot, lpn = x.Lpn, from = x.From, to = x.To, qty = x.Qty, bal = x.Bal, by = x.By,
        }), counts, page, size));
    }

    [HttpGet("History/Get/{id:int}")]
    public IActionResult HistoryGet(int id)
    {
        var x = Mvts().FirstOrDefault(m => m.Id == id); if (x is null) return NotFound();
        var s = Skus[x.Sku];
        var near = Mvts().Where(m => m.Sku == x.Sku && Math.Abs(m.Id - x.Id) <= 40).OrderByDescending(m => m.At).Take(12).Select(m => new { id = m.Id, at = m.At, type = m.Type, doc = m.Doc, from = m.From, to = m.To, qty = m.Qty, bal = m.Bal, me = m.Id == id }).ToList();
        return Json(new
        {
            id = x.Id,
            head = new { code = x.Doc, at = x.At, type = x.Type, grp = Group(x.Type), sku = s.Code, name = s.Name, uom = s.Uom, owner = s.Owner, lot = x.Lot ?? "—", lpn = x.Lpn ?? "—", from = x.From, to = x.To, qty = x.Qty, bal = x.Bal, by = x.By,
                device = x.By == "ระบบ" ? "งานอัตโนมัติ" : x.Type is "Pick" or "Putaway" or "Move" or "Replen" ? "มือถือ HH-0" + (1 + id % 6) : "หน้าเว็บ", reason = x.Type == "Adjust" ? "ของเสียหายจากการขนย้าย" : x.Type == "Count" ? "ผลต่างจากรอบนับ" : "" },
            near,
        });
    }
}
