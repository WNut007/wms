using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-17, waiting for Nut007's OK): new master screens for trading parties, sample data only.
//   /Master/Storers     เจ้าของสินค้า (3PL client / VMI / own stock) + working rules + service rates
//   /Master/Consignees  ผู้รับ (ship-to parties per Storer) + delivery requirements
//   /Master/Suppliers   ผู้ขาย (who ships into the warehouse) + receiving rules + supplier SKU codes
// Nothing here writes to the database. Real build replaces this controller (master.Owners / Customers / new Suppliers).
[Authorize]
[Route("Master")]
public sealed class MasterPartiesMockController : Controller
{
    private static readonly DateTime Today = DateTime.UtcNow.AddHours(7).Date;

    private static object Page<T>(IEnumerable<T> rows, IEnumerable<(string Key, int Count)> counts)
    {
        var l = rows.ToList();
        return new { items = l, total = l.Count, page = 1, pageSize = Math.Max(1, l.Count), totalPages = 1, counts = counts.Select(c => new { status = c.Key, count = c.Count }) };
    }
    private static bool Hit(string? q, params string?[] f) => string.IsNullOrWhiteSpace(q) || f.Any(x => x?.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    private sealed record Addr(string Line, string Zip, string Sub, string District, string Province);

    // ---------------- Storers ----------------
    private sealed record Storer(string Code, string Name, string NameEn, string Kind, string Status, string TaxId, string Business, DateTime Since, DateTime? ContractEnd,
        int Skus, decimal Qty, int Pallets, int OpenSo, int OpenIn, int Shops, int Users, string Contact, string Phone, string Email, Addr A,
        string Rotation, int MinShelf, string Lot, string Serial, decimal TolPct, bool Blind, string Alloc, string AllocMode, bool Video, string DocLang, string Carrier);

    private static readonly Storer[] Storers =
    {
        new("SAMPLE", "ร้านตัวอย่าง", "Sample Shop", "3pl", "Active", "0105561001234", "ร้านออนไลน์ · Shopee / Lazada / TikTok", new(2026, 3, 1), new(2027, 2, 28),
            12, 1842, 38, 46, 2, 3, 4, "คุณมะลิ ใจดี", "081-234-5678", "ops@sample.shop", new("99/9 ถ.พระราม 9", "10310", "ห้วยขวาง", "ห้วยขวาง", "กรุงเทพมหานคร"),
            "FEFO", 90, "lot", "none", 2, true, "schedule", "partial", true, "th", "Flash Express"),
        new("GRN", "บจก. กรีนฟาร์ม ฟู้ดส์", "Green Farm Foods Co., Ltd.", "3pl", "Active", "0105558007788", "อาหารแห้ง เครื่องดื่ม ส่งห้าง", new(2025, 11, 1), new(2026, 12, 31),
            86, 25410, 412, 18, 6, 0, 6, "คุณสมชาย รักษ์ดี", "02-555-0101", "logistics@greenfarm.co.th", new("12 ม.4 ถ.บางนา-ตราด", "10540", "บางพลีใหญ่", "บางพลี", "สมุทรปราการ"),
            "FEFO", 120, "lot", "none", 0, false, "schedule", "full", false, "both", "Kerry Express"),
        new("BEA", "บจก. บิวตี้แล็บ", "Beauty Lab Co., Ltd.", "3pl", "Active", "0105563004411", "เครื่องสำอาง ขายออนไลน์ + ร้านค้า", new(2026, 6, 15), new(2027, 6, 14),
            143, 9820, 96, 122, 1, 4, 3, "คุณพิมพ์ชนก ศรีสุข", "089-777-1212", "wh@beautylab.co.th", new("88 ถ.รัชดาภิเษก", "10400", "ดินแดง", "ดินแดง", "กรุงเทพมหานคร"),
            "FEFO", 180, "lot", "none", 1, true, "instant", "partial", true, "th", "J&T Express"),
        new("ELC", "บจก. อีเลคโทรมาร์ท", "Electromart Co., Ltd.", "3pl", "Onboarding", "0105566009900", "อุปกรณ์ไอที เก็บ Serial ทุกชิ้น", new(2026, 12, 1), new(2027, 11, 30),
            38, 0, 0, 0, 3, 1, 2, "คุณวิทยา ช่างคิด", "02-111-2233", "scm@electromart.co.th", new("555 ถ.วิภาวดีรังสิต", "10900", "จตุจักร", "จตุจักร", "กรุงเทพมหานคร"),
            "FIFO", 0, "none", "both", 0, false, "manual", "full", true, "en", "Kerry Express"),
        new("TXT", "บจก. ไทยเท็กซ์ไทล์", "Thai Textile Co., Ltd.", "3pl", "Suspended", "0105549003322", "เสื้อผ้า ส่งตัวแทนจำหน่าย", new(2024, 5, 1), new(2026, 4, 30),
            64, 3120, 41, 0, 0, 0, 2, "คุณอรุณ แสงทอง", "02-333-4444", "account@thaitextile.co.th", new("7 ถ.เพชรเกษม", "10160", "บางหว้า", "ภาษีเจริญ", "กรุงเทพมหานคร"),
            "FIFO", 0, "none", "none", 3, false, "manual", "full", false, "th", "ส่งเอง"),
        new("SELF", "ของคลังเอง", "Own stock", "own", "Active", "0105560000001", "วัสดุสิ้นเปลือง กล่อง เทป", new(2025, 1, 1), null,
            21, 6400, 12, 0, 0, 0, 0, "ฝ่ายคลัง", "02-000-0000", "wh@shipcode.local", new("1 ถ.ลาดกระบัง", "10520", "ลาดกระบัง", "ลาดกระบัง", "กรุงเทพมหานคร"),
            "FIFO", 0, "none", "none", 0, false, "manual", "partial", false, "th", "—"),
    };

    private static object StorerRow(Storer s) => new
    {
        id = s.Code, code = s.Code, name = s.Name, nameEn = s.NameEn, kind = s.Kind, status = s.Status, business = s.Business, skus = s.Skus, qty = s.Qty, pallets = s.Pallets,
        openSo = s.OpenSo, openIn = s.OpenIn, shops = s.Shops, contractEnd = s.ContractEnd, rotation = s.Rotation,
        daysLeft = s.ContractEnd is { } e ? (int)(e - Today).TotalDays : (int?)null,
    };

    [HttpGet("Storers")]
    public IActionResult Storers_() => View("~/Views/Master/Storers.cshtml");

    [HttpGet("Storers/Data")]
    public IActionResult StorersData(string? tab, string? q)
    {
        bool Near(Storer s) => s.ContractEnd is { } e && (e - Today).TotalDays <= 60;
        Func<Storer, bool> f = tab switch { "active" => s => s.Status == "Active", "onb" => s => s.Status == "Onboarding", "susp" => s => s.Status == "Suspended", "exp" => Near, _ => _ => true };
        var counts = new[] { ("all", Storers.Length), ("active", Storers.Count(s => s.Status == "Active")), ("onb", Storers.Count(s => s.Status == "Onboarding")),
            ("exp", Storers.Count(Near)), ("susp", Storers.Count(s => s.Status == "Suspended")) };
        return Json(Page(Storers.Where(f).Where(s => Hit(q, s.Code, s.Name, s.NameEn, s.TaxId, s.Contact)).Select(StorerRow), counts));
    }

    [HttpGet("Storers/Get/{id}")]
    public IActionResult StorersGet(string id)
    {
        var s = Storers.FirstOrDefault(x => x.Code == id);
        if (s is null) return NotFound(new { error = "ไม่พบเจ้าของสินค้า" });
        var r = new Random(s.Code.GetHashCode() & 0xffff);
        return Json(new
        {
            id = s.Code,
            head = new
            {
                code = s.Code, name = s.Name, nameEn = s.NameEn, kind = s.Kind, status = s.Status, taxId = s.TaxId, branch = "สำนักงานใหญ่", business = s.Business,
                since = s.Since, contractEnd = s.ContractEnd, skus = s.Skus, qty = s.Qty, pallets = s.Pallets, openSo = s.OpenSo, openIn = s.OpenIn, shops = s.Shops, users = s.Users,
                contact = s.Contact, phone = s.Phone, email = s.Email, zip = s.A.Zip, sub = s.A.Sub, district = s.A.District, province = s.A.Province, line = s.A.Line,
                billSame = true, rotation = s.Rotation, minShelf = s.MinShelf, lot = s.Lot, serial = s.Serial, tolPct = s.TolPct, blind = s.Blind, overRecv = false,
                qcHold = s.Code == "BEA", alloc = s.Alloc, allocMode = s.AllocMode, video = s.Video, docLang = s.DocLang, carrier = s.Carrier, cutoff = "15:00",
                lpn = s.Code is "GRN" or "ELC", mixLot = s.Code != "GRN",
            },
            rates = new[]
            {
                new { code = "STO-PLT", name = "ค่าเก็บ ต่อพาเลทต่อวัน", unit = "พาเลท·วัน", rate = s.Code == "GRN" ? 18m : 22m, basis = "นับยอดสิ้นวัน" },
                new { code = "IN-CTN", name = "ค่ารับเข้า ต่อกล่อง", unit = "กล่อง", rate = 6m, basis = "ตามใบรับที่ยืนยัน" },
                new { code = "PICK-LN", name = "ค่าหยิบ ต่อรายการ", unit = "รายการ", rate = 3.5m, basis = "ตามงานหยิบที่ปิดแล้ว" },
                new { code = "PACK-ORD", name = "ค่าแพ็ก ต่อออเดอร์", unit = "ออเดอร์", rate = s.Video ? 12m : 9m, basis = s.Video ? "รวมวิดีโอแพ็ก" : "ไม่รวมวิดีโอ" },
                new { code = "MIN-MTH", name = "ขั้นต่ำต่อเดือน", unit = "เดือน", rate = 15000m, basis = "เก็บส่วนต่างถ้ายอดรวมต่ำกว่า" },
            },
            people = new[]
            {
                new { name = s.Contact, role = "ผู้ติดต่อหลัก", phone = s.Phone, email = s.Email, portal = true, notify = "ทุกเรื่อง" },
                new { name = "ฝ่ายบัญชี " + s.Code, role = "รับใบแจ้งหนี้", phone = "", email = "ar@" + s.Email.Split('@')[1], portal = false, notify = "ใบแจ้งหนี้" },
                new { name = "คลังสินค้า " + s.Code, role = "แจ้งของเข้า (ASN)", phone = "", email = "asn@" + s.Email.Split('@')[1], portal = true, notify = "รับเข้า · ส่วนต่าง" },
            },
            hist = Enumerable.Range(0, 5).Select(k => new { at = Today.AddDays(-k * 9 - r.Next(5)).AddHours(9 + k), by = k % 2 == 0 ? "คุณ" : "admin", what = new[] { "แก้ค่าเก็บต่อพาเลท 20 → 22", "เปิดวิดีโอแพ็ก", "เพิ่มผู้ติดต่อฝ่ายบัญชี", "เปลี่ยนการหมุนเวียนเป็น FEFO", "สร้างเจ้าของสินค้า" }[k] }),
        });
    }

    // ---------------- Consignees ----------------
    private sealed record Consignee(string Code, string Name, string Owner, string Type, string Status, int ShipTos, string Province, string Window, bool Appt, bool Asn,
        int MinShelfPct, string Label, string Pallet, string Carrier, DateTime? Last, int Orders30, string Contact, string Phone);

    private static readonly Consignee[] Consignees =
    {
        new("BIGC-DC", "บิ๊กซี ศูนย์กระจายสินค้า วังน้อย", "GRN", "mt", "Active", 1, "พระนครศรีอยุธยา", "จ-ศ 06:00-14:00", true, true, 75, "SSCC + ฉลากห้าง", "CHEP", "รถคลัง 6 ล้อ", DateTimeOffsetDays(-1), 22, "แผนกรับสินค้า", "035-111-222"),
        new("LOTUS-DC", "โลตัส ศูนย์กระจายสินค้า บางบัวทอง", "GRN", "mt", "Active", 1, "นนทบุรี", "ทุกวัน 22:00-05:00", true, true, 70, "SSCC + ฉลากห้าง", "CHEP", "รถคลัง 6 ล้อ", DateTimeOffsetDays(-2), 18, "Receiving desk", "02-222-3333"),
        new("MAKRO", "แม็คโคร (ส่งตรงสาขา)", "GRN", "mt", "Active", 14, "หลายจังหวัด", "จ-ส 07:00-12:00", true, false, 66, "ฉลากห้าง", "ไม้ 1.0×1.2", "Kerry Express", DateTimeOffsetDays(-3), 31, "ฝ่ายจัดซื้อ", "02-067-8999"),
        new("7ELEVEN", "ซีพี ออลล์ DC บางบัวทอง", "GRN", "mt", "Active", 1, "นนทบุรี", "นัดล่วงหน้า 48 ชม.", true, true, 80, "SSCC", "CHEP", "รถคลัง 6 ล้อ", DateTimeOffsetDays(-4), 9, "DC Inbound", "02-071-1111"),
        new("WATSONS", "วัตสัน ศูนย์กระจายสินค้า", "BEA", "mt", "Active", 1, "สมุทรปราการ", "จ-ศ 08:00-15:00", true, true, 75, "ฉลากห้าง", "CHEP", "รถคลัง 4 ล้อ", DateTimeOffsetDays(-2), 12, "คุณเอก", "02-555-7777"),
        new("BOOTS", "บู๊ทส์ สาขาสยาม", "BEA", "store", "Active", 1, "กรุงเทพมหานคร", "จ-ศ 10:00-16:00", false, false, 60, "—", "—", "Flash Express", DateTimeOffsetDays(-6), 5, "ผู้จัดการร้าน", "02-658-0000"),
        new("BEA-AGENT", "ตัวแทนจำหน่าย บิวตี้แล็บ (ภาคเหนือ)", "BEA", "dist", "Active", 6, "เชียงใหม่ +5", "ทุกวัน", false, false, 50, "—", "—", "J&T Express", DateTimeOffsetDays(-1), 40, "คุณนิด", "053-222-111"),
        new("TXT-NE", "ตัวแทนเท็กซ์ไทล์ อีสาน", "TXT", "dist", "Inactive", 3, "ขอนแก่น +2", "ทุกวัน", false, false, 0, "—", "—", "ส่งเอง", DateTimeOffsetDays(-140), 0, "คุณแดง", "043-111-222"),
        new("SMP-CORP", "ลูกค้าองค์กร (ของขวัญปีใหม่)", "SAMPLE", "b2b", "Active", 2, "กรุงเทพมหานคร", "จ-ศ 09:00-17:00", false, false, 0, "ใบส่งของมีโลโก้ลูกค้า", "—", "Flash Express", DateTimeOffsetDays(-8), 3, "คุณฝน", "02-999-0000"),
        new("ELC-SHOP", "อีเลคโทรมาร์ท หน้าร้าน (ฟอร์จูน)", "ELC", "store", "Active", 1, "กรุงเทพมหานคร", "จ-ส 10:00-18:00", false, false, 0, "ใบส่งของ + Serial", "—", "รถคลัง 4 ล้อ", null, 0, "คุณต้น", "02-641-0000"),
    };
    private static DateTime? DateTimeOffsetDays(int d) => Today.AddDays(d);

    private static readonly Dictionary<string, string> CType = new() { ["mt"] = "ห้าง (Modern Trade)", ["store"] = "ร้านค้า / สาขา", ["dist"] = "ตัวแทนจำหน่าย", ["b2b"] = "ลูกค้าองค์กร" };

    [HttpGet("Consignees")]
    public IActionResult Consignees_() => View("~/Views/Master/Consignees.cshtml");

    [HttpGet("Consignees/Data")]
    public IActionResult ConsigneesData(string? tab, string? q, string? owner)
    {
        var src = Consignees.Where(c => string.IsNullOrEmpty(owner) || c.Owner == owner).ToList();
        bool Idle(Consignee c) => c.Last is null || (Today - c.Last.Value).TotalDays > 90;
        Func<Consignee, bool> f = tab switch { "mt" => c => c.Type == "mt", "dist" => c => c.Type is "dist" or "store" or "b2b", "appt" => c => c.Appt, "idle" => Idle, _ => _ => true };
        var counts = new[] { ("all", src.Count), ("mt", src.Count(c => c.Type == "mt")), ("dist", src.Count(c => c.Type != "mt")), ("appt", src.Count(c => c.Appt)), ("idle", src.Count(Idle)) };
        return Json(Page(src.Where(f).Where(c => Hit(q, c.Code, c.Name, c.Province, c.Contact)).Select(c => new
        {
            id = c.Code, code = c.Code, name = c.Name, owner = c.Owner, type = c.Type, typeText = CType[c.Type], status = c.Status, shipTos = c.ShipTos, province = c.Province,
            window = c.Window, appt = c.Appt, asn = c.Asn, minShelfPct = c.MinShelfPct, last = c.Last, orders30 = c.Orders30,
        }), counts));
    }

    [HttpGet("Consignees/Get/{id}")]
    public IActionResult ConsigneesGet(string id)
    {
        var c = Consignees.FirstOrDefault(x => x.Code == id);
        if (c is null) return NotFound(new { error = "ไม่พบผู้รับ" });
        var r = new Random(c.Code.GetHashCode() & 0xffff);
        var provinces = new[] { ("เชียงใหม่", "50000", "ศรีภูมิ", "เมืองเชียงใหม่"), ("ลำปาง", "52000", "สบตุ๋ย", "เมืองลำปาง"), ("พิษณุโลก", "65000", "ในเมือง", "เมืองพิษณุโลก"),
            ("ขอนแก่น", "40000", "ในเมือง", "เมืองขอนแก่น"), ("ชลบุรี", "20000", "บางปลาสร้อย", "เมืองชลบุรี"), ("นครราชสีมา", "30000", "ในเมือง", "เมืองนครราชสีมา") };
        var tos = Enumerable.Range(0, c.ShipTos).Select(k =>
        {
            var p = c.ShipTos == 1 ? (c.Province, "10000", "—", "—") : provinces[k % provinces.Length];
            return new { code = c.ShipTos == 1 ? "MAIN" : $"BR{k + 1:00}", name = c.ShipTos == 1 ? c.Name : $"{c.Name.Split(' ')[0]} สาขา{p.Item1}", line = $"{10 + r.Next(300)}/{r.Next(9) + 1} ถ.{(k % 2 == 0 ? "มิตรภาพ" : "สุขุมวิท")}",
                zip = p.Item2, sub = p.Item3, district = p.Item4, province = p.Item1, window = c.Window, contact = c.Contact, phone = c.Phone, isDefault = k == 0 };
        }).ToList();
        return Json(new
        {
            id = c.Code,
            head = new { code = c.Code, name = c.Name, owner = c.Owner, type = c.Type, status = c.Status, taxId = c.Type is "mt" or "b2b" ? "0107537000" + r.Next(100, 999) : "", window = c.Window,
                appt = c.Appt, apptLead = c.Appt ? 24 : 0, asn = c.Asn, minShelfPct = c.MinShelfPct, label = c.Label, pallet = c.Pallet, maxHeight = c.Type == "mt" ? 160 : 0,
                carrier = c.Carrier, pod = c.Type == "mt" ? "ลายเซ็น + ตราประทับ" : "ลายเซ็น", docs = c.Type == "mt" ? "ใบส่งของ 3 ชุด + สำเนา PO" : "ใบส่งของ 1 ชุด", singleLot = c.Type == "mt",
                orders30 = c.Orders30, last = c.Last, note = c.Type == "mt" ? "รถต้องมีใบอนุญาตเข้า DC · คนขับใส่รองเท้าเซฟตี้" : "" },
            tos,
            hist = Enumerable.Range(0, 4).Select(k => new { at = Today.AddDays(-k * 11 - r.Next(6)).AddHours(10), by = "คุณ", what = new[] { "แก้ช่วงเวลารับของ", "เพิ่มสาขาปลายทาง", "เปลี่ยนอายุคงเหลือขั้นต่ำ 70 → 75%", "สร้างผู้รับ" }[k] }),
        });
    }

    // ---------------- Suppliers ----------------
    private sealed record Supplier(string Code, string Name, string Owner, string Country, string Status, int Lead, bool Asn, decimal Tol, string Qc, bool Lpn,
        int OpenPo, decimal OnTime, DateTime? Last, string Contact, string Phone, string Email);

    private static readonly Supplier[] Suppliers =
    {
        new("SP-MATCHA", "บจก. มัทฉะ ไทย-เจแปน", "SAMPLE", "TH", "Active", 7, false, 2, "none", false, 1, 96, Today.AddDays(-5), "คุณเคน", "02-777-1234", "sales@matcha.co.th"),
        new("SP-COFFEE", "ไร่กาแฟดอยช้าง จำกัด", "SAMPLE", "TH", "Active", 5, true, 0, "aql", false, 2, 88, Today.AddDays(-2), "คุณแสง", "053-111-999", "order@doichang.co.th"),
        new("SP-PKG", "บจก. ไทยแพ็คเกจจิ้ง", "SELF", "TH", "Active", 3, false, 5, "none", false, 0, 99, Today.AddDays(-12), "คุณวัน", "02-888-0000", "cs@thaipack.co.th"),
        new("SP-GFF", "โรงงานกรีนฟาร์ม (ลำพูน)", "GRN", "TH", "Active", 2, true, 0, "aql", true, 4, 92, Today.AddDays(-1), "ฝ่ายจัดส่งโรงงาน", "053-555-111", "dispatch@greenfarm.co.th"),
        new("SP-BEV", "บจก. เครื่องดื่มสยาม", "GRN", "TH", "Active", 4, true, 1, "aql", true, 1, 74, Today.AddDays(-3), "คุณบี", "02-444-5555", "ship@siambev.co.th"),
        new("SP-KOREA", "K-Beauty Co., Ltd.", "BEA", "KR", "Active", 30, true, 0, "full", false, 2, 81, Today.AddDays(-20), "Ms. Kim", "+82-2-555-0101", "export@kbeauty.kr"),
        new("SP-COSM", "บจก. คอสเมติก แมนูแฟคเจอริ่ง", "BEA", "TH", "Active", 10, false, 2, "aql", false, 0, 95, Today.AddDays(-9), "คุณนุ่น", "02-123-9876", "oem@cosmfg.co.th"),
        new("SP-SZ", "Shenzhen Smart Tech Ltd.", "ELC", "CN", "Active", 25, true, 0, "full", true, 3, 0, null, "Mr. Li", "+86-755-0000", "ops@sztech.cn"),
        new("SP-FAB", "โรงงานทอผ้าสมุทรสาคร", "TXT", "TH", "Inactive", 14, false, 3, "none", false, 0, 70, Today.AddDays(-210), "คุณชัย", "034-111-222", "fab@textile-ss.co.th"),
    };

    [HttpGet("Suppliers")]
    public IActionResult Suppliers_() => View("~/Views/Master/Suppliers.cshtml");

    [HttpGet("Suppliers/Data")]
    public IActionResult SuppliersData(string? tab, string? q, string? owner)
    {
        var src = Suppliers.Where(s => string.IsNullOrEmpty(owner) || s.Owner == owner).ToList();
        Func<Supplier, bool> f = tab switch { "po" => s => s.OpenPo > 0, "asn" => s => s.Asn, "qc" => s => s.Qc != "none", "late" => s => s.Last is not null && s.OnTime < 85, _ => _ => true };
        var counts = new[] { ("all", src.Count), ("po", src.Count(s => s.OpenPo > 0)), ("asn", src.Count(s => s.Asn)), ("qc", src.Count(s => s.Qc != "none")), ("late", src.Count(s => s.Last is not null && s.OnTime < 85)) };
        return Json(Page(src.Where(f).Where(s => Hit(q, s.Code, s.Name, s.Contact, s.Email)).Select(s => new
        {
            id = s.Code, code = s.Code, name = s.Name, owner = s.Owner, country = s.Country, status = s.Status, lead = s.Lead, asn = s.Asn, tol = s.Tol, qc = s.Qc, lpn = s.Lpn,
            openPo = s.OpenPo, onTime = s.Last is null ? (decimal?)null : s.OnTime, last = s.Last,
        }), counts));
    }

    [HttpGet("Suppliers/Get/{id}")]
    public IActionResult SuppliersGet(string id)
    {
        var s = Suppliers.FirstOrDefault(x => x.Code == id);
        if (s is null) return NotFound(new { error = "ไม่พบผู้ขาย" });
        var r = new Random(s.Code.GetHashCode() & 0xffff);
        var skuNames = new[] { ("SMP-001", "ชาเขียวมัทฉะ 100 ก."), ("SMP-002", "กาแฟดริป คั่วกลาง 10 ซอง"), ("SMP-009", "น้ำผึ้งป่า 500 ก."), ("SMP-004", "สบู่สมุนไพร 100 ก."), ("SMP-005", "ครีมกันแดด SPF50 50 มล.") };
        return Json(new
        {
            id = s.Code,
            head = new { code = s.Code, name = s.Name, owner = s.Owner, country = s.Country, status = s.Status, taxId = s.Country == "TH" ? "0105" + r.Next(100000000, 999999999) : "", lead = s.Lead,
                asn = s.Asn, asnLead = s.Asn ? 24 : 0, tol = s.Tol, overRecv = s.Tol > 0, qc = s.Qc, aql = s.Qc == "aql" ? "II · 1.0" : "", lpn = s.Lpn, labelReq = s.Lpn ? "SSCC ทุกพาเลท" : "ไม่บังคับ",
                minShelfPct = s.Owner is "GRN" or "BEA" ? 80 : 0, dock = s.Owner == "GRN" ? "D1-D2" : "", appt = s.Owner is "GRN" or "ELC", incoterm = s.Country == "TH" ? "" : "CIF แหลมฉบัง",
                contact = s.Contact, phone = s.Phone, email = s.Email, line = $"{10 + r.Next(300)} ถ.{(r.Next(2) == 0 ? "เพชรเกษม" : "พหลโยธิน")}", zip = s.Country == "TH" ? "10160" : "", sub = s.Country == "TH" ? "บางหว้า" : "",
                district = s.Country == "TH" ? "ภาษีเจริญ" : "", province = s.Country == "TH" ? "กรุงเทพมหานคร" : (s.Country == "KR" ? "Seoul" : "Shenzhen"),
                openPo = s.OpenPo, onTime = s.OnTime, last = s.Last },
            skus = Enumerable.Range(0, 2 + r.Next(3)).Select(k => { var x = skuNames[(k + r.Next(2)) % skuNames.Length]; return new { supSku = $"{s.Code[3..]}-{1001 + k}", sku = x.Item1, name = x.Item2, uom = k % 2 == 0 ? "ลัง (12)" : "ลัง (24)", moq = 10 * (1 + r.Next(5)), lead = s.Lead + r.Next(3), barcode = "885" + r.Next(1000000, 9999999) + "0" + k }; }).GroupBy(x => x.sku).Select(g => g.First()).ToList(),
            perf = Enumerable.Range(0, 6).Select(k => new { month = Today.AddMonths(-5 + k).ToString("MM/yy"), receipts = r.Next(2, 9), onTime = Math.Min(100, (int)s.OnTime + r.Next(-12, 8)), short_ = r.Next(0, 3), damage = r.Next(0, 2) }),
            hist = Enumerable.Range(0, 4).Select(k => new { at = Today.AddDays(-k * 13 - r.Next(5)).AddHours(11), by = "คุณ", what = new[] { "แก้ % รับเกิน", "เพิ่มรหัสสินค้าของผู้ขาย", "เปิดบังคับ ASN", "สร้างผู้ขาย" }[k] }),
        });
    }
}
