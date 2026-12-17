using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-17, waiting for Nut007's OK): warehouse + zones / locations on the new shell, sample data only.
//   /Master/Warehouses  คลังสินค้า (address, hours + cutoffs, zones summary, docks, Storers stored here)
//   /Master/Locations   โซนและตำแหน่ง (zones view + locations view, generate locations 03-12-04-02, capacity, block)
// Nothing here writes to the database. Real build replaces this controller (master.Warehouses / Zones / Locations).
[Authorize]
[Route("Master")]
public sealed class MasterSiteMockController : Controller
{
    private static readonly DateTime Today = DateTime.UtcNow.AddHours(7).Date;

    private static object Page<T>(IEnumerable<T> rows, IEnumerable<(string Key, int Count)> counts, int page = 1, int size = 0)
    {
        var l = rows.ToList();
        if (size <= 0) size = Math.Max(1, l.Count);
        var pages = Math.Max(1, (int)Math.Ceiling(l.Count / (double)size));
        page = Math.Clamp(page, 1, pages);
        return new { items = l.Skip((page - 1) * size).Take(size), total = l.Count, page, pageSize = size, totalPages = pages, counts = counts.Select(c => new { status = c.Key, count = c.Count }) };
    }
    private static bool Hit(string? q, params string?[] f) => string.IsNullOrWhiteSpace(q) || f.Any(x => x?.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    // ---------------- Warehouses ----------------
    private sealed record Wh(string Code, string Name, string NameEn, string Type, string Status, string Line, string Zip, string Sub, string District, string Province,
        int Floors, decimal AreaSqm, int Zones, int Locs, int UsedPct, int Docks, int Storers, int Staff, string Manager, string Phone, string Hours, string Cutoff, bool Default);

    private static readonly Wh[] Whs =
    {
        new("WH-BKK1", "คลังบางนา (หลัก)", "Bangna DC", "dc", "Active", "88/8 ม.6 ถ.บางนา-ตราด กม.18", "10540", "บางโฉลง", "บางพลี", "สมุทรปราการ", 1, 12400, 10, 2184, 78, 8, 5, 42, "คุณธนา รุ่งเรือง", "02-750-1188", "จ-ส 07:00-22:00", "15:00", true),
        new("WH-LKB", "คลังลาดกระบัง", "Lat Krabang WH", "dc", "Active", "1 ถ.ฉลองกรุง", "10520", "ลำปลาทิว", "ลาดกระบัง", "กรุงเทพมหานคร", 1, 6800, 7, 1260, 64, 4, 3, 18, "คุณสุดา มีทรัพย์", "02-326-0011", "จ-ศ 08:00-18:00", "14:00", false),
        new("WH-CHL", "ห้องเย็นบางพลี", "Bang Phli Cold Store", "cold", "Active", "55 ม.9 ถ.กิ่งแก้ว", "10540", "ราชาเทวะ", "บางพลี", "สมุทรปราการ", 1, 2200, 4, 336, 91, 2, 1, 9, "คุณกิตติ เย็นใจ", "02-312-4455", "ทุกวัน 24 ชม.", "13:00", false),
        new("WH-HKG", "Kwai Chung Hub (3 ชั้น)", "Kwai Chung Hub", "dc", "Onboarding", "Unit 5, 18/F, Kwai Chung Rd", "00000", "Kwai Chung", "Kwai Tsing", "Hong Kong", 3, 5400, 6, 960, 12, 3, 1, 6, "Mr. Wong", "+852 2400 1234", "Mon-Sat 09:00-19:00", "16:00", false),
        new("WH-CNX", "คลังเชียงใหม่", "Chiang Mai WH", "small", "Inactive", "9 ถ.เชียงใหม่-ลำปาง", "50300", "ช้างเผือก", "เมืองเชียงใหม่", "เชียงใหม่", 1, 900, 3, 144, 0, 1, 0, 0, "—", "053-111-222", "ปิดชั่วคราว", "—", false),
    };

    [HttpGet("Warehouses")]
    public IActionResult Warehouses() => View("~/Views/Master/Warehouses.cshtml");

    [HttpGet("Warehouses/Data")]
    public IActionResult WarehousesData(string? tab, string? q)
    {
        Func<Wh, bool> f = tab switch { "active" => w => w.Status == "Active", "onb" => w => w.Status == "Onboarding", "full" => w => w.UsedPct >= 85, "off" => w => w.Status == "Inactive", _ => _ => true };
        var counts = new[] { ("all", Whs.Length), ("active", Whs.Count(w => w.Status == "Active")), ("onb", Whs.Count(w => w.Status == "Onboarding")), ("full", Whs.Count(w => w.UsedPct >= 85)), ("off", Whs.Count(w => w.Status == "Inactive")) };
        return Json(Page(Whs.Where(f).Where(w => Hit(q, w.Code, w.Name, w.NameEn, w.Province)).Select(w => new
        {
            id = w.Code, code = w.Code, name = w.Name, type = w.Type, status = w.Status, province = w.Province, floors = w.Floors, area = w.AreaSqm, zones = w.Zones,
            locs = w.Locs, used = w.UsedPct, docks = w.Docks, storers = w.Storers, staff = w.Staff, hours = w.Hours, cutoff = w.Cutoff, isDefault = w.Default,
        }), counts));
    }

    [HttpGet("Warehouses/Get/{id}")]
    public IActionResult WarehousesGet(string id)
    {
        var w = Whs.FirstOrDefault(x => x.Code == id);
        if (w is null) return NotFound(new { error = "ไม่พบคลังสินค้า" });
        var zs = ZonesOf(w.Code);
        return Json(new
        {
            id = w.Code,
            head = new
            {
                code = w.Code, name = w.Name, nameEn = w.NameEn, type = w.Type, status = w.Status, line = w.Line, zip = w.Zip, sub = w.Sub, district = w.District, province = w.Province,
                floors = w.Floors, area = w.AreaSqm, zones = w.Zones, locs = w.Locs, used = w.UsedPct, docks = w.Docks, storers = w.Storers, staff = w.Staff, manager = w.Manager, phone = w.Phone,
                tz = w.Province == "Hong Kong" ? "Asia/Hong_Kong (UTC+8)" : "Asia/Bangkok (UTC+7)", isDefault = w.Default, cutoff = w.Cutoff, lat = 13.6, lng = 100.7,
                transitLoc = "IN-TRANSIT", recvZone = "RCV", shipZone = "STG", returnZone = "RET", qcZone = "QC", codePattern = "AA-RR-LL-PP",
                video = w.Type != "small", temp = w.Type == "cold" ? "2-8 °C" : "อุณหภูมิห้อง",
            },
            hours = new[] { "จันทร์", "อังคาร", "พุธ", "พฤหัสบดี", "ศุกร์", "เสาร์", "อาทิตย์" }.Select((d, i) => new
            {
                day = d, open = w.Type == "cold" || i < 6, from = w.Type == "cold" ? "00:00" : "07:00", to = w.Type == "cold" ? "23:59" : i == 5 ? "17:00" : "22:00",
                cutoff = i < 5 ? w.Cutoff : i == 5 ? "12:00" : "—", rounds = i < 5 ? "10:30 · 15:00 · 18:30" : i == 5 ? "11:00" : "—",
            }),
            holidays = new[] { new { date = new DateTime(Today.Year, 12, 31), name = "วันสิ้นปี", note = "ปิดรับเข้า เปิดส่งออกถึง 12:00" }, new { date = new DateTime(Today.Year + 1, 1, 1), name = "วันขึ้นปีใหม่", note = "ปิดทั้งคลัง" } },
            zones = zs.Select(z => new { z.Code, z.Name, z.Type, locs = z.Locs, used = z.Used }),
            docks = Enumerable.Range(1, w.Docks).Select(i => new { code = "D" + i.ToString("00"), kind = i <= w.Docks / 2 ? "in" : "out", leveller = i % 3 != 0, truck = i % 2 == 0 ? "10 ล้อ" : "6 ล้อ", status = i == 3 ? "Maintenance" : "Active" }),
            storers = new[] { ("SAMPLE", "ร้านตัวอย่าง", 38, 1842m), ("GRN", "กรีนฟาร์ม ฟู้ดส์", 412, 25410m), ("BEA", "บิวตี้แล็บ", 96, 9820m), ("ELC", "อีเลคโทรมาร์ท", 0, 0m), ("SELF", "ของคลังเอง", 12, 6400m) }
                .Take(Math.Max(w.Storers, 0)).Select(s => new { code = s.Item1, name = s.Item2, pallets = s.Item3, qty = s.Item4, zones = s.Item1 == "GRN" ? "A, B, CHL" : "A, PF" }),
            hist = new[] { "เพิ่มประตู D08", "เปลี่ยนรอบตัด 14:00 → 15:00", "เพิ่มโซน CHL ห้องเย็น", "สร้างคลังสินค้า" }.Select((t, k) => new { at = Today.AddDays(-k * 23 - 2).AddHours(10), by = k % 2 == 0 ? "admin" : "คุณธนา", what = t }),
        });
    }

    // ---------------- Zones + locations ----------------
    private sealed record Zone(string Code, string Name, string Type, string Temp, int Aisles, int Racks, int Levels, int Pos, int Locs, int Used, int Blocked, string Storers, int PickSeq, string Rotation, bool MixSku, decimal MaxKg);

    private static Zone[] ZonesOf(string wh) => new Zone[]
    {
        new("RCV", "รับเข้า", "Receiving", "ห้อง", 1, 8, 1, 1, 8, 5, 0, "ทุกราย", 0, "—", true, 0),
        new("A", "ชั้นวาง A (Selective)", "Storage", "ห้อง", 4, 12, 5, 2, 480, 402, 3, "ทุกราย", 2, "ตาม Storer", false, 1000),
        new("B", "ชั้นวาง B (Selective)", "Storage", "ห้อง", 3, 12, 5, 2, 360, 248, 1, "GRN, SELF", 3, "ตาม Storer", false, 1000),
        new("PF", "หน้าหยิบ (Pick face)", "Picking", "ห้อง", 2, 20, 3, 4, 480, 371, 0, "SAMPLE, BEA", 1, "FEFO", false, 30),
        new("CHL", "ห้องเย็น 2-8 °C", "Storage", "2-8 °C", 1, 8, 4, 2, 64, 59, 0, "GRN", 4, "FEFO", false, 800),
        new("BULK", "พื้นวางกอง", "Storage", "ห้อง", 1, 20, 1, 1, 20, 14, 0, "GRN", 5, "FIFO", true, 2500),
        new("QC", "กักตรวจ QC", "Quarantine", "ห้อง", 1, 4, 1, 1, 4, 2, 0, "ทุกราย", 0, "—", true, 0),
        new("PACK", "สถานีแพ็ก", "Packing", "ห้อง", 1, 6, 1, 1, 6, 6, 0, "ทุกราย", 0, "—", true, 0),
        new("STG", "พักรอส่ง", "Staging", "ห้อง", 1, 8, 1, 1, 8, 3, 0, "ทุกราย", 0, "—", true, 0),
        new("RET", "รับคืน", "Returns", "ห้อง", 1, 4, 1, 1, 4, 1, 0, "ทุกราย", 0, "—", true, 0),
    };

    private sealed record Loc(string Id, string Code, string Zone, string ZoneType, string Kind, string Status, int Aisle, int Rack, int Level, int Pos,
        string? Sku, string? Name, string? Owner, decimal Qty, int MaxQty, int Lpn, int MaxLpn, decimal Kg, decimal MaxKg, int FillPct, string? Lot, DateTime? LastMove, int Rank);

    private static List<Loc>? _locs;
    private static List<Loc> Locs()
    {
        if (_locs is not null) return _locs;
        var r = new Random(7);
        string[][] skus =
        {
            new[] { "SMP-001", "เซรั่มบำรุงผิว 30 ml", "SAMPLE" }, new[] { "SMP-002", "ครีมกันแดด SPF50", "SAMPLE" }, new[] { "GRN-1001", "ข้าวหอมมะลิ 5 กก.", "GRN" },
            new[] { "GRN-2040", "น้ำผลไม้รวม 1 ลิตร", "GRN" }, new[] { "BEA-0301", "ลิปสติก แมท 3.5 ก.", "BEA" }, new[] { "BEA-0412", "แป้งพัฟ คุมมัน", "BEA" },
            new[] { "GRN-3310", "นมสด พาสเจอร์ไรส์ 2 ลิตร", "GRN" }, new[] { "SELF-BOX-M", "กล่องไปรษณีย์ ขนาด M", "SELF" },
        };
        var l = new List<Loc>();
        foreach (var z in ZonesOf("WH-BKK1"))
        {
            var kind = z.Type switch { "Storage" when z.Code == "BULK" => "floor", "Storage" => "rack", "Picking" => "shelf", "Receiving" or "Staging" or "Returns" or "Quarantine" => "lane", "Packing" => "station", _ => "rack" };
            int startAisle = z.Code switch { "A" => 1, "B" => 5, "PF" => 8, "CHL" => 10, "BULK" => 11, _ => 0 };
            for (var a = 0; a < z.Aisles; a++)
                for (var rk = 1; rk <= z.Racks; rk++)
                    for (var lv = 1; lv <= z.Levels; lv++)
                        for (var p = 1; p <= z.Pos; p++)
                        {
                            var code = startAisle == 0 ? $"{z.Code}-{rk:00}" : $"{startAisle + a:00}-{rk:00}-{lv:00}-{p:00}";
                            var full = r.NextDouble() < (z.Used / (double)Math.Max(1, z.Locs));
                            var s = full ? skus[(z.Code == "CHL" ? 6 : z.Code == "B" || z.Code == "BULK" ? 2 + r.Next(2) : r.Next(skus.Length))] : null;
                            var maxQty = z.Type == "Picking" ? 120 : z.Code == "BULK" ? 4000 : 960;
                            var qty = s is null ? 0 : Math.Round((decimal)(r.Next(10, 100) / 100.0 * maxQty));
                            var st = z.Blocked > 0 && rk == z.Racks && lv == z.Levels && p == 1 && a < z.Blocked ? "Blocked" : (z.Code == "A" && a == 2 && rk == 7 && lv == 1 && p == 2 ? "Maintenance" : "Active");
                            var maxLpn = z.Type == "Storage" ? (z.Code == "BULK" ? 6 : 1) : 4;
                            l.Add(new Loc(code, code, z.Code, z.Type, kind, st, startAisle + a, rk, lv, p, s?[0], s?[1], s?[2], qty, maxQty, s is null || maxLpn == 0 ? 0 : (z.Code == "BULK" ? r.Next(1, 6) : 1), maxLpn,
                                Math.Round(qty * 0.4m), z.MaxKg == 0 ? 2000 : z.MaxKg, s is null ? 0 : (int)(qty * 100 / maxQty), s is null ? null : "L" + (2600 + r.Next(40)), s is null ? null : Today.AddDays(-r.Next(0, 70)).AddHours(r.Next(7, 20)),
                                z.PickSeq * 1000 + (startAisle + a) * 100 + rk));
                        }
        }
        return _locs = l;
    }

    [HttpGet("Locations")]
    public IActionResult Locations() => View("~/Views/Master/Locations.cshtml");

    [HttpGet("Locations/Data")]
    public IActionResult LocationsData(string? view, string? tab, string? q, string? zone, string? kind, int page = 1, int size = 50)
    {
        if (view == "zone")
        {
            var zs = ZonesOf("WH-BKK1");
            Func<Zone, bool> zf = tab switch { "store" => z => z.Type is "Storage" or "Picking", "flow" => z => z.Type is "Receiving" or "Staging" or "Packing" or "Returns", "hold" => z => z.Type == "Quarantine", "full" => z => z.Used * 100 / Math.Max(1, z.Locs) >= 85, _ => _ => true };
            var zc = new[] { ("all", zs.Length), ("store", zs.Count(z => z.Type is "Storage" or "Picking")), ("flow", zs.Count(z => z.Type is "Receiving" or "Staging" or "Packing" or "Returns")), ("full", zs.Count(z => z.Used * 100 / Math.Max(1, z.Locs) >= 85)), ("hold", zs.Count(z => z.Type == "Quarantine")) };
            return Json(Page(zs.Where(zf).Where(z => Hit(q, z.Code, z.Name)).Select(z => new
            {
                id = "Z:" + z.Code, code = z.Code, name = z.Name, type = z.Type, temp = z.Temp, locs = z.Locs, used = z.Used, blocked = z.Blocked, fill = z.Used * 100 / Math.Max(1, z.Locs),
                storers = z.Storers, pickSeq = z.PickSeq, rotation = z.Rotation, layout = z.Aisles > 1 || z.Levels > 1 ? $"{z.Aisles} ทางเดิน × {z.Racks} แร็ก × {z.Levels} ชั้น × {z.Pos} ช่อง" : $"{z.Racks} ช่อง",
            }), zc));
        }
        var all = Locs();
        Func<Loc, bool> f = tab switch { "empty" => x => x.Sku is null && x.Status == "Active", "used" => x => x.Sku is not null, "full" => x => x.FillPct >= 90, "blocked" => x => x.Status != "Active", _ => _ => true };
        var counts = new[] { ("all", all.Count), ("empty", all.Count(x => x.Sku is null && x.Status == "Active")), ("used", all.Count(x => x.Sku is not null)), ("full", all.Count(x => x.FillPct >= 90)), ("blocked", all.Count(x => x.Status != "Active")) };
        var rows = all.Where(f).Where(x => string.IsNullOrEmpty(zone) || x.Zone == zone).Where(x => string.IsNullOrEmpty(kind) || x.Kind == kind)
            .Where(x => Hit(q, x.Code, x.Sku, x.Name, x.Owner, x.Lot)).Select(x => new
            {
                id = "L:" + x.Code, code = x.Code, zone = x.Zone, zoneType = x.ZoneType, kind = x.Kind, status = x.Status, sku = x.Sku, name = x.Name, owner = x.Owner, qty = x.Qty, maxQty = x.MaxQty,
                lpn = x.Lpn, maxLpn = x.MaxLpn, kg = x.Kg, maxKg = x.MaxKg, fill = x.FillPct, lot = x.Lot, lastMove = x.LastMove, rank = x.Rank, level = x.Level,
            });
        return Json(Page(rows, counts, page, size));
    }

    [HttpGet("Locations/Get")]
    public IActionResult LocationsGet(string id)
    {
        if (id.StartsWith("Z:"))
        {
            var z = ZonesOf("WH-BKK1").FirstOrDefault(x => x.Code == id[2..]);
            if (z is null) return NotFound(new { error = "ไม่พบโซน" });
            var ls = Locs().Where(x => x.Zone == z.Code).ToList();
            return Json(new
            {
                id, kind = "zone",
                head = new
                {
                    code = z.Code, name = z.Name, type = z.Type, temp = z.Temp, locs = z.Locs, used = z.Used, blocked = z.Blocked, fill = z.Used * 100 / Math.Max(1, z.Locs), storers = z.Storers,
                    pickSeq = z.PickSeq, rotation = z.Rotation, mixSku = z.MixSku, mixLot = z.Code != "CHL", maxKg = z.MaxKg, allowPick = z.Type is "Storage" or "Picking", allowPutaway = z.Type is "Storage" or "Picking",
                    replenFrom = z.Code == "PF" ? "A, B" : "", minMax = z.Code == "PF", aisles = z.Aisles, racks = z.Racks, levels = z.Levels, pos = z.Pos, floor = 1, camera = z.Code == "CHL" ? "CAM-07" : "CAM-0" + (z.PickSeq + 1),
                    sensor = z.Code == "CHL" ? "TMP-02 · 4.1 °C" : "", abc = z.Code == "PF" ? "A" : z.Code == "A" ? "B" : "C",
                },
                levels = Enumerable.Range(1, z.Levels).Select(lv => new { level = lv.ToString("00"), locs = ls.Count(x => x.Level == lv), used = ls.Count(x => x.Level == lv && x.Sku != null), maxKg = lv == 1 ? z.MaxKg * 1.5m : z.MaxKg, height = lv == 1 ? 1.6m : 1.4m }),
                hist = new[] { "เปลี่ยนลำดับหยิบ 3 → 2", "บล็อก 3 ช่อง (ซ่อมคาน)", "สร้างโซน + 480 ช่อง" }.Select((t, k) => new { at = Today.AddDays(-k * 17 - 1).AddHours(14), by = "admin", what = t }),
            });
        }
        var l = Locs().FirstOrDefault(x => "L:" + x.Code == id);
        if (l is null) return NotFound(new { error = "ไม่พบตำแหน่ง" });
        var rr = new Random(l.Code.GetHashCode() & 0xffff);
        return Json(new
        {
            id, kind = "loc",
            head = new
            {
                code = l.Code, zone = l.Zone, zoneType = l.ZoneType, kind = l.Kind, status = l.Status, aisle = l.Aisle == 0 ? "—" : l.Aisle.ToString("00"), rack = l.Rack.ToString("00"), level = l.Level.ToString("00"), pos = l.Pos.ToString("00"),
                barcode = l.Code.Replace("-", ""), check = (l.Code.GetHashCode() & 0x3f).ToString("00"), maxQty = l.MaxQty, maxLpn = l.MaxLpn, maxKg = l.MaxKg, w = 120, d = 100, h = l.Level == 1 ? 160 : 140,
                qty = l.Qty, kg = l.Kg, fill = l.FillPct, lpn = l.Lpn, singleSku = l.ZoneType is "Storage" && l.Zone != "BULK", mixLot = l.Zone != "CHL", rank = l.Rank, pickSeq = l.Rank, abc = l.Zone == "PF" ? "A" : "B",
                blockReason = l.Status == "Blocked" ? "คานแร็กบุบ รอซ่อม" : l.Status == "Maintenance" ? "ตรวจสภาพประจำปี" : "", owner = l.Owner, lastMove = l.LastMove, lastCount = Today.AddDays(-rr.Next(5, 60)),
                x = Math.Round(2 + l.Rack * 1.25, 2), y = Math.Round(4 + l.Aisle * 3.2, 2), z = Math.Round((l.Level - 1) * 1.5, 2),
            },
            stock = l.Sku is null ? Array.Empty<object>() : new object[]
            {
                new { sku = l.Sku, name = l.Name, owner = l.Owner, lot = l.Lot, exp = Today.AddDays(rr.Next(20, 400)), lpn = l.MaxLpn > 0 ? "LPN" + (100000 + rr.Next(9999)) : null, qty = l.Qty, alloc = Math.Round(l.Qty * 0.2m), status = "Available" },
            },
            moves = l.Sku is null ? Array.Empty<object>() : Enumerable.Range(0, 4).Select(k => (object)new
            {
                at = (l.LastMove ?? Today).AddDays(-k * 6).AddHours(-k), type = new[] { "Pick", "Putaway", "Pick", "Receive" }[k], qty = new[] { -24m, l.Qty, -12m, l.Qty }[k],
                doc = new[] { "PK-2612-0418", "PA-2612-0102", "PK-2612-0377", "GR-2612-0051" }[k], by = new[] { "สมชาย", "อนันต์", "สมชาย", "มานพ" }[k],
            }).ToArray(),
        });
    }
}
