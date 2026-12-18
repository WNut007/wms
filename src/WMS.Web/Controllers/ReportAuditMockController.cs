using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-17, waiting for Nut007's OK): reports + audit log on the new shell, sample data only.
//   /Report/Stock /Report/Orders /Report/Kpi   รายงาน (filters, KPI tiles, charts, table, Excel / PDF / schedule)
// Nothing here reads real data. Real build: report queries per tenant. (/System/Audit is real: SystemAuditController.)
public sealed record ReportTile(string Label, string Value, string Unit, string Sub, string Tone);
public sealed record ReportBar(string Label, decimal A, decimal B = 0);
public sealed record ReportChart(string Title, string Sub, string LegendA, string? LegendB, IReadOnlyList<ReportBar> Bars, string Unit);
public sealed record ReportVm(string Kind, string Title, string Sub, IReadOnlyList<ReportTile> Tiles, IReadOnlyList<ReportChart> Charts,
    string TableTitle, IReadOnlyList<(string H, bool Num)> Cols, IReadOnlyList<string[]> Rows, string[]? Foot);

[Authorize]
public sealed class ReportAuditMockController : Controller
{
    private static readonly DateTime Today = DateTime.UtcNow.AddHours(7).Date;
    private static readonly string[] Th = { "อา.", "จ.", "อ.", "พ.", "พฤ.", "ศ.", "ส." };
    private static string N(decimal v) => v.ToString("#,0");

    [HttpGet("/Report/Stock")]
    public IActionResult Stock()
    {
        var r = new Random(21);
        var skus = new[] { ("SMP-001", "เซรั่มบำรุงผิว 30 ml", "SAMPLE", 120m), ("SMP-002", "ครีมกันแดด SPF50", "SAMPLE", 180m), ("BEA-0301", "ลิปสติก แมท 3.5 ก.", "BEA", 95m), ("BEA-0412", "แป้งพัฟ คุมมัน", "BEA", 140m),
            ("GRN-2040", "น้ำผลไม้รวม 1 ลิตร", "GRN", 42m), ("GRN-3310", "นมสด พาสเจอร์ไรส์ 2 ลิตร", "GRN", 89m), ("SELF-BOX-M", "กล่องไปรษณีย์ ขนาด M", "SELF", 6m), ("SMP-009", "น้ำผึ้งป่า 500 ก.", "SAMPLE", 210m),
            ("BEA-0520", "อายไลเนอร์ กันน้ำ", "BEA", 120m), ("SMP-010", "หูฟังบลูทูธ ไร้สาย", "SAMPLE", 450m), ("GRN-1102", "โยเกิร์ต รสธรรมชาติ", "GRN", 25m), ("SMP-012", "ปากกาเจล 0.5 มม.", "SAMPLE", 29m) };
        var rows = skus.Select((s, i) => { var oh = 200 + r.Next(4000); var al = r.Next(oh / 3); var cover = r.Next(3, 120); return (v: oh * s.Item4, row: new[] { s.Item1, s.Item2, s.Item3, N(oh), N(al), N(oh - al), N(oh * s.Item4), cover + " วัน", Today.AddDays(-r.Next(0, 40)).ToString("dd/MM/yy"), "" }); })
            .OrderByDescending(x => x.v).Select((x, i) => { x.row[9] = i < 3 ? "A" : i < 7 ? "B" : "C"; return x.row; }).ToList();
        return View("~/Views/Report/Report.cshtml", new ReportVm("stock", "รายงานสต็อก", "ยอดคงเหลือ มูลค่า อายุสต็อก แยกตาม Storer",
            new[] { new ReportTile("มูลค่าสต็อก", "4.82", "ล้านบาท", "ตามราคาทุน Storer", "acc"), new ReportTile("จำนวนคงเหลือ", "186,420", "ชิ้น", "1,248 SKU มีของ", "ok"),
                new ReportTile("ใช้พื้นที่", "78", "%", "1,086 / 1,434 ช่อง", "info"), new ReportTile("อายุสต็อกเฉลี่ย", "41", "วัน", "นานสุด 380 วัน", "warn"), new ReportTile("ไม่เคลื่อนไหว > 90 วัน", "62", "SKU", "มูลค่า 318,400 บาท", "bad") },
            new[]
            {
                new ReportChart("คงเหลือตาม Storer", "ชิ้น · พันชิ้น", "คงเหลือ", "จองแล้ว", new[] { new ReportBar("SAMPLE", 72, 18), new ReportBar("BEA", 54, 9), new ReportBar("GRN", 41, 12), new ReportBar("SELF", 19, 2) }, "k"),
                new ReportChart("อายุสต็อก", "จำนวน SKU ตามช่วงวันที่อยู่ในคลัง", "SKU", null, new[] { new ReportBar("0-30", 512), new ReportBar("31-60", 338), new ReportBar("61-90", 214), new ReportBar("91-180", 122), new ReportBar("> 180", 62) }, ""),
            },
            "SKU ที่ควรดู (เรียงตามมูลค่า)", new[] { ("SKU", false), ("ชื่อสินค้า", false), ("Storer", false), ("คงเหลือ", true), ("จองแล้ว", true), ("ว่างจ่าย", true), ("มูลค่า (บาท)", true), ("พอขาย", true), ("ออกล่าสุด", false), ("ABC", false) },
            rows, null));
    }

    [HttpGet("/Report/Orders")]
    public IActionResult Orders()
    {
        var r = new Random(22);
        var days = Enumerable.Range(0, 14).Select(i => Today.AddDays(i - 13)).Select(d => { var inn = 280 + r.Next(260) + (d.DayOfWeek == DayOfWeek.Monday ? 180 : 0); return new ReportBar($"{Th[(int)d.DayOfWeek]} {d.Day}", inn, inn - r.Next(-20, 40)); }).ToList();
        var shops = new[] { ("SAMPLE", "Shopee · Sample Official"), ("SAMPLE", "Lazada · Sample"), ("SAMPLE", "TikTok Shop · Sample"), ("BEA", "Shopee · Beauty Lab"), ("BEA", "เว็บไซต์ beautylab.co"), ("GRN", "LINE MyShop · Green Farm"), ("GRN", "B2B · ร้านค้าส่ง"), ("SELF", "ขายหน้าร้าน") };
        var rows = shops.Select(s => { var o = 120 + r.Next(1400); var late = r.Next(o / 25); var can = r.Next(o / 40); return new[] { s.Item1, s.Item2, N(o), N(o * (1 + r.Next(3))), N(o * (2 + r.Next(4))), ((o - late) * 100m / o).ToString("0.0") + "%", N(late), N(can), (8 + r.Next(30)) / 10m + " ชม." }; }).ToList();
        return View("~/Views/Report/Report.cshtml", new ReportVm("orders", "รายงานออเดอร์", "ออเดอร์เข้า-ส่งออก ส่งทันรอบ ค้างส่ง แยกตามร้าน",
            new[] { new ReportTile("ออเดอร์เข้า", "6,214", "ออเดอร์", "14 วันล่าสุด", "acc"), new ReportTile("ส่งทันรอบ", "97.4", "%", "เป้า 98%", "warn"), new ReportTile("ค้างส่ง", "126", "ออเดอร์", "เกินรอบ 18", "bad"),
                new ReportTile("ยกเลิก", "84", "ออเดอร์", "1.4% ของทั้งหมด", "info"), new ReportTile("เฉลี่ยต่อออเดอร์", "2.6", "ชิ้น", "1.8 บรรทัด", "ok") },
            new[]
            {
                new ReportChart("ออเดอร์รายวัน", "เข้า เทียบ ส่งออก · 14 วัน", "เข้า", "ส่งออก", days, ""),
                new ReportChart("ตามช่องทาง", "ออเดอร์ · 14 วัน", "ออเดอร์", null, new[] { new ReportBar("Shopee", 2410), new ReportBar("Lazada", 1380), new ReportBar("TikTok", 1120), new ReportBar("เว็บไซต์", 540), new ReportBar("LINE", 410), new ReportBar("B2B", 354) }, ""),
            },
            "สรุปตามร้าน", new[] { ("Storer", false), ("ร้าน / ช่องทาง", false), ("ออเดอร์", true), ("บรรทัด", true), ("ชิ้น", true), ("ส่งทันรอบ", true), ("ส่งช้า", true), ("ยกเลิก", true), ("เวลาเฉลี่ยถึงแพ็ก", true) },
            rows, new[] { "", "รวม", N(rows.Sum(x => decimal.Parse(x[2].Replace(",", "")))), "", "", "97.4%", "", "", "" }));
    }

    [HttpGet("/Report/Kpi")]
    public IActionResult Kpi()
    {
        var r = new Random(23);
        var hours = Enumerable.Range(7, 13).Select(h => new ReportBar($"{h:00}:00", h is 12 ? 220 : 380 + r.Next(320), h is 12 ? 120 : 160 + r.Next(160))).ToList();
        var staff = new[] { ("สมชาย ใจดี", "หยิบ"), ("วิไล ศรีสุข", "หยิบ"), ("ธนา รุ่งเรือง", "รถยก / จัดเก็บ"), ("อรทัย แก้วมณี", "แพ็ก"), ("ประยุทธ มั่นคง", "แพ็ก"), ("กมล ทองดี", "รับสินค้า"), ("นภา สายใจ", "หยิบ"), ("เอกชัย พรหมมา", "นับสต็อก") };
        var rows = staff.Select(s => { var work = 6 + r.Next(3); var lines = 300 + r.Next(900); var err = r.Next(6); return new[] { s.Item1, s.Item2, work + " ชม.", N(lines), N(lines / work), err.ToString(), ((lines - err) * 100m / lines).ToString("0.00") + "%", (r.Next(80, 100)) + "%" }; }).ToList();
        return View("~/Views/Report/Report.cshtml", new ReportVm("kpi", "KPI งานคลัง", "ผลงานต่อชั่วโมง ความแม่นยำ เวลาจากรับเข้าถึงพร้อมขาย",
            new[] { new ReportTile("หยิบ / ชั่วโมง", "142", "บรรทัด", "ต่อคน · เป้า 130", "ok"), new ReportTile("แพ็ก / ชั่วโมง", "64", "กล่อง", "ต่อโต๊ะ · เป้า 70", "warn"), new ReportTile("ความแม่นยำหยิบ", "99.86", "%", "ผิด 9 จาก 6,402 บรรทัด", "acc"),
                new ReportTile("รับเข้าถึงพร้อมขาย", "3.4", "ชม.", "Dock-to-stock เป้า 4 ชม.", "info"), new ReportTile("ส่งทันเวลา", "97.4", "%", "ตัดรอบ 15:00", "warn") },
            new[]
            {
                new ReportChart("งานรายชั่วโมง วันนี้", "บรรทัดที่หยิบ เทียบ กล่องที่แพ็ก", "หยิบ", "แพ็ก", hours, ""),
                new ReportChart("ความแม่นยำรายสัปดาห์", "% บรรทัดที่หยิบถูก", "แม่นยำ", null, new[] { new ReportBar("ส.48", 99.71m), new ReportBar("ส.49", 99.78m), new ReportBar("ส.50", 99.81m), new ReportBar("ส.51", 99.86m) }, "%"),
            },
            "ผลงานรายคน · วันนี้", new[] { ("พนักงาน", false), ("งาน", false), ("เวลาทำงาน", true), ("บรรทัด", true), ("ต่อชั่วโมง", true), ("ผิด", true), ("แม่นยำ", true), ("เวลาทำงานจริง", true) },
            rows, null));
    }
}
