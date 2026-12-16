using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// MOCKUP 2026-12-16: Shipping (one shipment per packed order: label/tracking, cartons, handover, tracking events)
// + Loading (truck trips per carrier/route at a dock: scan cartons onto the truck, close, print manifest, hand over).
// Mock data only; nothing is saved. Real build replaces legacy /Shipments after Nut007 OKs the screens.
[Authorize]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed class OutboundShippingController : Controller
{
    private string? Wh => User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;

    [HttpGet("Outbound/Shipments")]
    public IActionResult Shipments() { ViewBag.WarehouseCode = Wh; return View("~/Views/Outbound/Shipments.cshtml"); }

    [HttpGet("Outbound/Loads")]
    public IActionResult Loads() { ViewBag.WarehouseCode = Wh; return View("~/Views/Outbound/Loads.cshtml"); }

    [HttpGet("Outbound/Loads/Scan/{id:guid}")]
    public IActionResult Scan(Guid id)
    {
        var l = Data().Loads.FirstOrDefault(x => x.Id == id);
        if (l is null) return NotFound();
        ViewBag.WarehouseCode = Wh;
        ViewBag.Load = System.Text.Json.JsonSerializer.Serialize(LoadDetail(l));
        return View("~/Views/Outbound/LoadScan.cshtml");
    }

    [HttpGet("Outbound/Loads/Manifest/{id:guid}")]
    public IActionResult Manifest(Guid id)
    {
        var d = Data(); var l = d.Loads.FirstOrDefault(x => x.Id == id);
        if (l is null) return NotFound();
        var ships = d.Ships.Where(s => s.LoadId == l.Id).OrderBy(s => s.So).ToList();
        var m = new LoadManifest(l.No, Wh, l.Dock, l.Carrier, l.Plate, l.Driver, l.Phone, l.Seal, l.CutOff, l.ClosedAt ?? DateTime.UtcNow,
            ships.SelectMany(s => s.Cartons.Select(c => new LoadManifestLine(c.No, s.So, s.Tracking ?? "", s.Customer, s.Province, c.Weight, s.Cod, c.LoadedAt != null))).ToList());
        return View("~/Views/Outbound/LoadManifest.cshtml", m);
    }

    // ---------- mock data ----------
    private sealed class Ctn { public string No = ""; public string Box = ""; public decimal Weight; public string Dims = ""; public DateTime? LoadedAt; public string? LoadedBy; }
    private sealed class Ship
    {
        public Guid Id; public string No = ""; public string So = ""; public (string Code, string Name) Ch; public string Customer = ""; public string Province = "";
        public string Carrier = ""; public string Service = "ส่งด่วน"; public string? Tracking; public bool Label; public decimal Cod; public string Status = "Packed";
        public DateTime PackedAt; public DateTime ShipBy; public DateTime? ShippedAt; public DateTime? DeliveredAt; public string? Problem;
        public List<Ctn> Cartons = new(); public Guid? LoadId; public string? LoadNo;
    }
    private sealed class Load
    {
        public Guid Id; public string No = ""; public string Dock = ""; public string Carrier = ""; public string Plate = ""; public string Driver = ""; public string Phone = "";
        public string? Seal; public string Status = "Planned"; public DateTime CutOff; public DateTime CreatedAt; public DateTime? StartedAt; public DateTime? ClosedAt; public DateTime? DepartedAt;
        public string Kind = "carrier"; public string? Route;
    }
    private sealed record Store(List<Ship> Ships, List<Load> Loads);
    private static Store? _d; private static readonly object Gate = new();

    private static readonly (string Code, string Name)[] Chs = { ("SHOPEE", "Shopee"), ("LAZADA", "Lazada"), ("TIKTOK", "TikTok Shop"), ("WEBSTORE", "Webstore"), ("MANUAL", "") };
    private static readonly string[] Carriers = { "Flash Express", "KEX (Kerry)", "J&T Express", "ไปรษณีย์ไทย" };
    private static readonly string[] Names = { "Ananya Srisuk", "ณัฐพล วงศ์ใหญ่", "Kanokwan P.", "บริษัท สยามเทรด จำกัด", "ปิยะดา มีสุข", "Tanawat R.", "ศิริพร คงดี", "Chalida K.", "สมพร ใจงาม", "Kittipong S." };
    private static readonly string[] Provinces = { "กรุงเทพมหานคร", "นนทบุรี", "ปทุมธานี", "เชียงใหม่", "ขอนแก่น", "ชลบุรี", "ภูเก็ต", "สมุทรปราการ", "นครราชสีมา", "สงขลา" };
    private static readonly string[] Boxes = { "A (20×14×6)", "B (25×18×10)", "C (30×22×15)", "D (40×30×20)" };
    private static readonly string[] Staff = { "สมชาย ใจดี", "วิภา ศรีสุข", "อนันต์ แก้วมณี", "มาลี ทองดี" };
    private static readonly string[] Pref = { "TH", "KEX", "JNT", "EF" };

    private static Store Data()
    {
        lock (Gate)
        {
            if (_d is not null) return _d;
            var rnd = new Random(7); var now = DateTime.UtcNow;
            var loads = new List<Load>();
            var lst = new[] { "Departed", "Departed", "Departed", "Closed", "Loading", "Loading", "Planned", "Planned", "Planned", "Cancelled" };
            for (int i = 0; i < lst.Length; i++)
            {
                var own = i == 7;
                var l = new Load
                {
                    Id = new Guid($"7c000000-0000-4000-8000-{i + 1:000000000000}"), No = $"LD-2612-{(31 - i):0000}", Status = lst[i],
                    Carrier = own ? "รถบริษัท" : Carriers[i % 4], Kind = own ? "route" : "carrier", Route = own ? "สายเหนือ: นนทบุรี · ปทุมธานี" : null,
                    Dock = "D" + (1 + i % 4), Plate = new[] { "1ฒณ-4821", "3กข-1290", "70-4412", "2ขพ-8810", "1กท-5530", "4ฒช-2071", "83-1955", "6กข-3388", "2ฒฒ-1043", "1งง-7777" }[i],
                    Driver = new[] { "ประยุทธ ส.", "สมศักดิ์ ม.", "วิชัย ก.", "ธนพล ร.", "บุญมี ท.", "ชาตรี พ.", "นพดล อ.", "สุรชัย ค.", "อำนาจ บ.", "เกียรติ ศ." }[i],
                    Phone = $"08{1 + i}-{340 + i * 7:000}-{1000 + i * 113:0000}",
                    CreatedAt = now.AddHours(-(10 - i)), CutOff = now.Date.AddHours(new[] { 9, 11, 13, 14, 16, 16, 17, 18, 19, 15 }[i]).AddHours(-7),
                };
                if (l.Status is "Loading" or "Closed" or "Departed") l.StartedAt = l.CreatedAt.AddMinutes(20);
                if (l.Status is "Closed" or "Departed") { l.ClosedAt = l.StartedAt!.Value.AddMinutes(35); l.Seal = $"S{550120 + i * 37}"; }
                if (l.Status == "Departed") l.DepartedAt = l.ClosedAt!.Value.AddMinutes(12);
                loads.Add(l);
            }
            var ships = new List<Ship>();
            var sst = new[] { "Packed", "Packed", "Ready", "Ready", "Ready", "Ready", "Loading", "Loaded", "Shipped", "Shipped", "Shipped", "Delivered", "Delivered", "Problem" };
            for (int i = 0; i < 64; i++)
            {
                var ch = Chs[i % Chs.Length]; var car = Carriers[(i * 3) % 4];
                var s = new Ship
                {
                    Id = new Guid($"7b000000-0000-4000-8000-{i + 1:000000000000}"), No = $"SH-2612-{(480 - i):0000}", So = $"SO-2612-{(330 - i):0000}", Ch = ch,
                    Customer = Names[i % Names.Length], Province = Provinces[(i * 7) % Provinces.Length], Carrier = car, Status = sst[i % sst.Length],
                    Cod = i % 4 == 1 ? 290 + i * 13 : 0, PackedAt = now.AddMinutes(-(15 + i * 19)), ShipBy = now.AddHours(-2 + (i % 9) * 3),
                };
                if (ch.Code == "MANUAL" && i % 10 == 4) { s.Carrier = "รถบริษัท"; s.Service = "รถบริษัท สายเหนือ"; s.Province = "นนทบุรี"; }
                var n = s.Ch.Code == "MANUAL" ? 3 + i % 4 : 1 + (i % 7 == 0 ? 1 : 0);
                for (int k = 0; k < n; k++)
                {
                    var bx = rnd.Next(Boxes.Length);
                    s.Cartons.Add(new Ctn { No = $"CTN-2612-{(9100 - i * 5 - k):0000}", Box = Boxes[bx], Weight = Math.Round(0.3m + bx * 0.9m + (decimal)rnd.NextDouble(), 2), Dims = Boxes[bx].Split(' ')[1].Trim('(', ')') });
                }
                if (s.Status != "Packed") { s.Label = true; s.Tracking = s.Carrier == "รถบริษัท" ? null : Pref[Array.IndexOf(Carriers, s.Carrier)] + (6640012300L + i * 7919).ToString(); }
                if (s.Status == "Packed" && i % 2 == 1) s.Tracking = Pref[Array.IndexOf(Carriers, s.Carrier)] + (6640012300L + i * 7919);
                if (s.Status == "Problem") { s.Problem = "ขนส่งแจ้งที่อยู่ไม่ครบ · พัสดุกลับคลัง"; s.ShippedAt = now.AddDays(-1); }
                ships.Add(s);
            }
            // attach shipments to loads by carrier
            foreach (var l in loads.Where(x => x.Status != "Cancelled"))
            {
                var want = l.Status switch { "Departed" => new[] { "Shipped", "Delivered" }, "Closed" => new[] { "Loaded" }, "Loading" => new[] { "Loading", "Ready" }, _ => new[] { "Ready" } };
                var pick = ships.Where(s => s.LoadId == null && want.Contains(s.Status) && (l.Kind == "route" ? s.Carrier == "รถบริษัท" || s.Ch.Code == "MANUAL" : s.Carrier == l.Carrier)).Take(l.Status == "Planned" ? 2 : l.Status == "Loading" ? 4 : 6).ToList();
                if (l.Kind == "route") foreach (var s in pick) { s.Carrier = "รถบริษัท"; s.Service = "รถบริษัท สายเหนือ"; s.Tracking = null; }
                int c = 0;
                foreach (var s in pick)
                {
                    s.LoadId = l.Id; s.LoadNo = l.No;
                    if (l.Status == "Loading" && s.Status == "Ready") s.Status = "Loading";
                    foreach (var ct in s.Cartons)
                    {
                        var loaded = l.Status is "Closed" or "Departed" || (l.Status == "Loading" && c++ % 2 == 0);
                        if (loaded) { ct.LoadedAt = (l.StartedAt ?? now).AddMinutes(c * 2); ct.LoadedBy = Staff[c % Staff.Length]; }
                    }
                    if (l.Status == "Departed") s.ShippedAt = l.DepartedAt;
                    if (s.Status == "Delivered") s.DeliveredAt = l.DepartedAt!.Value.AddHours(20);
                }
            }
            foreach (var s in ships.Where(s => s.LoadId == null && s.Status is "Loading" or "Loaded" or "Shipped" or "Delivered")) s.Status = "Ready";
            return _d = new Store(ships, loads);
        }
    }

    private static object ShipRow(Ship s) => new
    {
        id = s.Id, no = s.No, so = s.So, channelCode = s.Ch.Code, channelName = s.Ch.Name, customer = s.Customer, province = s.Province, carrier = s.Carrier, service = s.Service,
        tracking = s.Tracking, label = s.Label, cod = s.Cod, status = s.Status, packedAt = s.PackedAt, shipBy = s.ShipBy, shippedAt = s.ShippedAt, deliveredAt = s.DeliveredAt,
        problem = s.Problem, cartons = s.Cartons.Count, loaded = s.Cartons.Count(c => c.LoadedAt != null), weight = s.Cartons.Sum(c => c.Weight), loadId = s.LoadId, loadNo = s.LoadNo,
    };

    private static readonly Dictionary<string, string[]> STabs = new()
    {
        ["open"] = new[] { "Packed", "Ready", "Loading", "Loaded" }, ["label"] = new[] { "Packed" }, ["ready"] = new[] { "Ready" }, ["truck"] = new[] { "Loading", "Loaded" },
        ["shipped"] = new[] { "Shipped", "Delivered" }, ["problem"] = new[] { "Problem" },
    };

    [HttpGet("Outbound/Shipments/Data")]
    public IActionResult ShipData(string? tab, string? q, string? carrier, string? load, string? sort, int page = 1, int size = 50)
    {
        var all = Data().Ships; IEnumerable<Ship> x = all;
        if (tab is not null && STabs.TryGetValue(tab, out var st)) x = x.Where(s => st.Contains(s.Status));
        if (!string.IsNullOrWhiteSpace(q)) x = x.Where(s => s.No.Contains(q, StringComparison.OrdinalIgnoreCase) || s.So.Contains(q, StringComparison.OrdinalIgnoreCase) || (s.Tracking ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || s.Cartons.Any(c => c.No.Contains(q, StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrEmpty(carrier)) x = x.Where(s => s.Carrier == carrier);
        if (load == "none") x = x.Where(s => s.LoadId == null); else if (load == "any") x = x.Where(s => s.LoadId != null);
        x = (sort ?? "") switch
        {
            "no" => x.OrderBy(s => s.So), "-no" => x.OrderByDescending(s => s.So), "-sb" => x.OrderByDescending(s => s.ShipBy), _ => x.OrderBy(s => s.ShipBy),
        };
        var items = x.ToList(); size = Math.Clamp(size, 10, 200);
        var counts = all.GroupBy(s => s.Status).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items = items.Skip((page - 1) * size).Take(size).Select(ShipRow), total = items.Count, page, pageSize = size, totalPages = Math.Max(1, (items.Count + size - 1) / size), counts });
    }

    [HttpGet("Outbound/Shipments/Get/{id:guid}")]
    public IActionResult ShipGet(Guid id)
    {
        var s = Data().Ships.FirstOrDefault(x => x.Id == id);
        if (s is null) return NotFound(new { error = "ไม่พบการจัดส่ง" });
        var ev = new List<object> { new { at = s.PackedAt, who = "สถานีแพ็ก PK-01", what = "แพ็กเสร็จ " + s.Cartons.Count + " กล่อง · สร้างการจัดส่ง" } };
        if (s.Tracking != null) ev.Add(new { at = s.PackedAt.AddMinutes(1), who = "ระบบ", what = "ขอเลขพัสดุจาก " + s.Carrier + " ได้ " + s.Tracking });
        if (s.Label) ev.Add(new { at = s.PackedAt.AddMinutes(3), who = "สถานีแพ็ก PK-01", what = "พิมพ์ป้ายจ่าหน้า " + s.Cartons.Count + " ใบ" });
        if (s.LoadNo != null) ev.Add(new { at = s.PackedAt.AddMinutes(30), who = "หัวหน้าลานโหลด", what = "เพิ่มเข้ารอบรถ " + s.LoadNo });
        foreach (var c in s.Cartons.Where(c => c.LoadedAt != null)) ev.Add(new { at = c.LoadedAt!.Value, who = c.LoadedBy, what = "สแกน " + c.No + " ขึ้นรถ" });
        if (s.ShippedAt is { } sh) ev.Add(new { at = sh, who = "คนขับ", what = "เซ็นรับของ ส่งมอบให้ขนส่งแล้ว" });
        var trk = new List<object>();
        if (s.Status is "Shipped" or "Delivered" or "Problem")
        {
            var t0 = s.ShippedAt ?? DateTime.UtcNow.AddHours(-20);
            trk.Add(new { at = t0.AddHours(1), text = "รับพัสดุเข้าระบบ · ศูนย์คัดแยกบางนา" });
            trk.Add(new { at = t0.AddHours(6), text = "ออกจากศูนย์คัดแยก ไปยังสาขาปลายทาง" });
            trk.Add(new { at = t0.AddHours(14), text = "สาขา " + s.Province + " · กำลังนำส่ง" });
            if (s.Status == "Delivered") trk.Add(new { at = s.DeliveredAt ?? t0.AddHours(20), text = "นำส่งสำเร็จ · ผู้รับเซ็นรับ" });
            if (s.Status == "Problem") trk.Add(new { at = t0.AddHours(18), text = "นำส่งไม่สำเร็จ: ที่อยู่ไม่ครบ · ตีกลับต้นทาง" });
        }
        return Json(new
        {
            id = s.Id, head = ShipRow(s), address = "99/12 หมู่ 4 ต.บางพูด อ.ปากเกร็ด " + s.Province + " 11120", phone = "089-xxx-4521",
            cartons = s.Cartons.Select(c => new { no = c.No, box = c.Box, weight = c.Weight, dims = c.Dims, loadedAt = c.LoadedAt, loadedBy = c.LoadedBy }),
            events = ev.OrderBy(e => ((dynamic)e).at), tracking = trk,
        });
    }

    private object LoadRow(Load l)
    {
        var sh = Data().Ships.Where(s => s.LoadId == l.Id).ToList();
        return new
        {
            id = l.Id, no = l.No, status = l.Status, dock = l.Dock, carrier = l.Carrier, kind = l.Kind, route = l.Route, plate = l.Plate, driver = l.Driver, phone = l.Phone, seal = l.Seal,
            cutOff = l.CutOff, createdAt = l.CreatedAt, startedAt = l.StartedAt, closedAt = l.ClosedAt, departedAt = l.DepartedAt,
            ships = sh.Count, cartons = sh.Sum(s => s.Cartons.Count), loaded = sh.Sum(s => s.Cartons.Count(c => c.LoadedAt != null)), weight = sh.Sum(s => s.Cartons.Sum(c => c.Weight)),
            cod = sh.Sum(s => s.Cod),
        };
    }

    private object LoadDetail(Load l)
    {
        var sh = Data().Ships.Where(s => s.LoadId == l.Id).OrderBy(s => s.So).ToList();
        var ev = new List<object> { new { at = l.CreatedAt, who = "หัวหน้าลานโหลด", what = "สร้างรอบรถ · ช่องโหลด " + l.Dock + " · " + l.Carrier } };
        if (l.StartedAt is { } st) ev.Add(new { at = st, who = Staff[0], what = "เริ่มสแกนโหลดขึ้นรถ " + l.Plate });
        if (l.ClosedAt is { } cl) ev.Add(new { at = cl, who = Staff[1], what = "ปิดรถ · ซีล " + l.Seal + " · พิมพ์ใบส่งมอบ" });
        if (l.DepartedAt is { } dp) ev.Add(new { at = dp, who = l.Driver + " (คนขับ)", what = "เซ็นรับของ รถออกจากคลัง" });
        return new
        {
            id = l.Id, head = LoadRow(l),
            ships = sh.Select(ShipRow),
            cartons = sh.SelectMany(s => s.Cartons.Select(c => new { no = c.No, so = s.So, tracking = s.Tracking, customer = s.Customer, province = s.Province, weight = c.Weight, box = c.Box, loadedAt = c.LoadedAt, loadedBy = c.LoadedBy })),
            events = ev,
        };
    }

    private static readonly Dictionary<string, string[]> LTabs = new()
    {
        ["today"] = new[] { "Planned", "Loading", "Closed", "Departed" }, ["plan"] = new[] { "Planned" }, ["run"] = new[] { "Loading" }, ["closed"] = new[] { "Closed" },
        ["gone"] = new[] { "Departed" }, ["cancel"] = new[] { "Cancelled" },
    };

    [HttpGet("Outbound/Loads/Data")]
    public IActionResult LoadData(string? tab, string? q, string? carrier, string? dock, int page = 1, int size = 50)
    {
        var all = Data().Loads; IEnumerable<Load> x = all;
        if (tab is not null && LTabs.TryGetValue(tab, out var st)) x = x.Where(l => st.Contains(l.Status));
        if (!string.IsNullOrWhiteSpace(q)) x = x.Where(l => l.No.Contains(q, StringComparison.OrdinalIgnoreCase) || l.Plate.Contains(q) || Data().Ships.Any(s => s.LoadId == l.Id && (s.So.Contains(q, StringComparison.OrdinalIgnoreCase) || (s.Tracking ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))));
        if (!string.IsNullOrEmpty(carrier)) x = x.Where(l => l.Carrier == carrier);
        if (!string.IsNullOrEmpty(dock)) x = x.Where(l => l.Dock == dock);
        var items = x.OrderBy(l => l.Status switch { "Loading" => 0, "Closed" => 1, "Planned" => 2, _ => 3 }).ThenBy(l => l.CutOff).ToList();
        size = Math.Clamp(size, 10, 200);
        var counts = all.GroupBy(l => l.Status).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items = items.Skip((page - 1) * size).Take(size).Select(LoadRow), total = items.Count, page, pageSize = size, totalPages = Math.Max(1, (items.Count + size - 1) / size), counts });
    }

    [HttpGet("Outbound/Loads/Get/{id:guid}")]
    public IActionResult LoadGet(Guid id)
    {
        var l = Data().Loads.FirstOrDefault(x => x.Id == id);
        return l is null ? NotFound(new { error = "ไม่พบรอบรถ" }) : Json(LoadDetail(l));
    }

    // Create-load dialog preview: ready shipments for a carrier (or own-truck route) not yet on a load.
    [HttpGet("Outbound/Loads/Preview")]
    public IActionResult LoadPreview(string? carrier, string? route)
    {
        var x = Data().Ships.Where(s => s.Status == "Ready" && s.LoadId == null && (string.IsNullOrEmpty(carrier) || s.Carrier == carrier)).ToList();
        return Json(new { ships = x.Count, cartons = x.Sum(s => s.Cartons.Count), weight = x.Sum(s => s.Cartons.Sum(c => c.Weight)), cod = x.Sum(s => s.Cod), rows = x.Take(12).Select(ShipRow) });
    }
}

public sealed record LoadManifest(string No, string? Wh, string Dock, string Carrier, string Plate, string Driver, string Phone, string? Seal, DateTime CutOff, DateTime ClosedAt, List<LoadManifestLine> Lines);
public sealed record LoadManifestLine(string Carton, string So, string Tracking, string Customer, string Province, decimal Weight, decimal Cod, bool Loaded);
