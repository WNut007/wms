using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-16, waiting for Nut007's OK): new stock screens on the WMS shell with sample data only.
//   (/Inventory/Counts, /Balance, /Adjust are real now)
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
