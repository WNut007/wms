using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// MOCKUP 2026-12-16: Allocation Strategy + Picking Strategy setup (Nut007: "แล้วต้องทำ strategy มาดีกว่า").
// Named strategy records assigned per warehouse / Storer / channel (most specific wins). Mock data only.
[Authorize]
[Route("Outbound/Strategies")]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed class OutboundStrategiesController : Controller
{
    [HttpGet("Allocation")] public IActionResult Allocation() => Page("alloc");
    [HttpGet("Picking")] public IActionResult Picking() => Page("pick");

    private IActionResult Page(string kind)
    {
        ViewBag.Kind = kind;
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Outbound/Strategies.cshtml");
    }

    private sealed record Asg(string Wh, string? Owner, string? Channel, string? Product);
    private sealed class S
    {
        public Guid Id; public string Kind = ""; public string Code = ""; public string Name = ""; public bool Active = true; public bool Default; public string Note = "";
        public Dictionary<string, object?> V = new(); public List<Asg> Use = new(); public DateTime UpdatedAt; public string UpdatedBy = "";
    }
    private static List<S>? _all;
    private static List<S> All()
    {
        if (_all is not null) return _all;
        var now = DateTime.UtcNow; int n = 0;
        S Mk(string kind, string code, string name, bool def, string note, Dictionary<string, object?> v, params Asg[] use) => new()
        {
            Id = new Guid($"5e000000-0000-4000-8000-{++n:000000000000}"), Kind = kind, Code = code, Name = name, Default = def, Note = note, V = v, Use = use.ToList(),
            UpdatedAt = now.AddHours(-n * 7), UpdatedBy = n % 2 == 0 ? "System Administrator" : "หัวหน้าคลัง",
        };
        _all = new()
        {
            Mk("alloc", "STD-FIFO", "มาตรฐาน FIFO", true, "ใช้กับทุกออเดอร์ที่ไม่มีกลยุทธ์เฉพาะ", new() {
                ["rotation"] = "fifo", ["shelfDays"] = 0, ["lotMix"] = true, ["loc"] = "pickface", ["uom"] = "match", ["keepPallet"] = true, ["order"] = "fifo", ["short"] = "config", ["backorder"] = true },
                new Asg("WH-DM01", null, null, null)),
            Mk("alloc", "FOOD-FEFO", "อาหาร / เครื่องสำอาง FEFO", false, "หมดอายุก่อนออกก่อน · เหลืออายุอย่างน้อย 90 วัน", new() {
                ["rotation"] = "fefo", ["shelfDays"] = 90, ["lotMix"] = false, ["loc"] = "pickface", ["uom"] = "match", ["keepPallet"] = true, ["order"] = "shipby", ["short"] = "partial", ["backorder"] = true },
                new Asg("WH-DM01", "SAMPLE", null, null), new Asg("WH-DM01", null, null, "หมวด: อาหาร")),
            Mk("alloc", "B2B-FULL", "B2B ส่งครบทั้งใบ", false, "ร้านค้าส่ง ต้องได้ครบจึงจอง · ใช้ลังเต็มก่อน", new() {
                ["rotation"] = "fifo", ["shelfDays"] = 30, ["lotMix"] = true, ["loc"] = "reserve", ["uom"] = "largest", ["keepPallet"] = false, ["order"] = "priority", ["short"] = "full", ["backorder"] = false },
                new Asg("WH-DM01", "B2B01", "MANUAL", null)),
            Mk("alloc", "CLEAR-BIN", "เคลียร์ช่องเศษก่อน", false, "ตัดช่องที่เหลือน้อยก่อน คืนพื้นที่", new() {
                ["rotation"] = "fifo", ["shelfDays"] = 0, ["lotMix"] = true, ["loc"] = "smallest", ["uom"] = "base", ["keepPallet"] = true, ["order"] = "small", ["short"] = "partial", ["backorder"] = true }),
            Mk("pick", "STD-BATCH", "มาตรฐาน รวมออเดอร์", true, "ออเดอร์ออนไลน์ทั่วไป", new() {
                ["method"] = "batch", ["smallMax"] = 3, ["maxOrders"] = 12, ["maxQty"] = 60, ["maxLines"] = 40, ["byCarrier"] = true, ["noCross"] = false, ["window"] = 60,
                ["route"] = "sequence", ["tote"] = "one", ["scan"] = "loc_sku", ["short"] = "supervisor", ["altBin"] = true, ["assign"] = "queue", ["release"] = "manual", ["print"] = "batch", ["breakOrder"] = false },
                new Asg("WH-DM01", null, null, null)),
            Mk("pick", "FLASH-SALE", "แฟลชเซล Shopee", false, "วันแคมเปญ ออเดอร์ชิ้นเดียวเยอะ", new() {
                ["method"] = "batch", ["smallMax"] = 1, ["maxOrders"] = 20, ["maxQty"] = 80, ["maxLines"] = 60, ["byCarrier"] = true, ["noCross"] = true, ["window"] = 30,
                ["route"] = "snake", ["tote"] = "one", ["scan"] = "sku", ["short"] = "auto", ["altBin"] = true, ["assign"] = "queue", ["release"] = "auto", ["print"] = "batch", ["breakOrder"] = false },
                new Asg("WH-DM01", null, "SHOPEE", null)),
            Mk("pick", "B2B-SINGLE", "B2B ใบเดียว", false, "ออเดอร์ใหญ่ หยิบทีละใบ ใส่พาเลท", new() {
                ["method"] = "single", ["smallMax"] = 0, ["maxOrders"] = 1, ["maxQty"] = 0, ["maxLines"] = 0, ["byCarrier"] = false, ["noCross"] = false, ["window"] = 0,
                ["route"] = "sequence", ["tote"] = "multi", ["scan"] = "loc_sku_qty", ["short"] = "supervisor", ["altBin"] = false, ["assign"] = "fixed", ["release"] = "manual", ["print"] = "order", ["breakOrder"] = true },
                new Asg("WH-DM01", "B2B01", null, null)),
            Mk("pick", "ZONE-COLD", "แยกโซนห้องเย็น", false, "ห้องเย็นหยิบแยก รวมที่จุดพัก", new() {
                ["method"] = "zone", ["smallMax"] = 0, ["maxOrders"] = 16, ["maxQty"] = 100, ["maxLines"] = 60, ["byCarrier"] = false, ["noCross"] = true, ["window"] = 60,
                ["route"] = "sequence", ["tote"] = "one", ["scan"] = "loc_sku", ["short"] = "pack", ["altBin"] = false, ["assign"] = "zone", ["release"] = "manual", ["print"] = "batch", ["breakOrder"] = true }),
        };
        _all.Last().Active = false;
        return _all;
    }

    private static object Row(S s) => new
    {
        id = s.Id, code = s.Code, name = s.Name, active = s.Active, isDefault = s.Default, note = s.Note, v = s.V,
        uses = s.Use.Count, useText = s.Default ? "ค่าเริ่มต้นของคลัง" : s.Use.Count == 0 ? "ยังไม่ได้ผูก" : string.Join(", ", s.Use.Select(Txt)),
        updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy,
    };
    private static string Txt(Asg a) => a.Product ?? (a.Owner is null && a.Channel is null ? "ทั้งคลัง " + a.Wh : string.Join(" + ", new[] { a.Owner is null ? null : "Storer " + a.Owner, a.Channel is null ? null : "ช่องทาง " + a.Channel }.Where(x => x is not null)));

    // Work bound to this strategy: allocation rounds / auto rules, or pick jobs (each records the strategy it ran with).
    private static object[] Jobs(S s)
    {
        var now = DateTime.UtcNow; var r = new Random(s.Code.Length * 7);
        if (s.Kind == "alloc")
            return new object[]
            {
                new { kind = "rule", no = "รอบอัตโนมัติ", name = s.Code == "STD-FIFO" ? "ทุก 30 นาที · ทุก Storer" : "ก่อน cut-off 120 นาที", at = (DateTime?)null, result = "ผูกไว้ · ใช้ทุกครั้งที่รอบนี้รัน" },
                new { kind = "round", no = "ALB-2612-0012", name = "รอบอัตโนมัติ", at = (DateTime?)now.AddMinutes(-14), result = "ครบ 38 · บางส่วน 4 · ไม่สำเร็จ 1" },
                new { kind = "round", no = "ALB-2612-0009", name = "สั่งเอง · หัวหน้ากะ", at = (DateTime?)now.AddHours(-2), result = "ครบ 21 · บางส่วน 0 · ไม่สำเร็จ 0" },
                new { kind = "round", no = "ALB-2612-0007", name = "รอบอัตโนมัติ", at = (DateTime?)now.AddHours(-3), result = "ครบ 52 · บางส่วน 6 · ไม่สำเร็จ 2" },
            };
        return Enumerable.Range(0, 5).Select(i => (object)new
        {
            kind = "pick", no = $"PK-2612-{114 - i * 3:0000}", name = i % 2 == 0 ? "สร้างจากหน้าหยิบสินค้า" : "สร้างอัตโนมัติหลังรอบจัดสรร",
            at = (DateTime?)now.AddMinutes(-(20 + i * 47)), result = $"{4 + r.Next(9)} ออเดอร์ · {18 + r.Next(30)} ชิ้น · " + (i == 1 ? "หยิบไม่ครบ" : i == 0 ? "กำลังหยิบ" : "หยิบครบ"),
        }).ToArray();
    }

    [HttpGet("Data")]
    public IActionResult Data(string kind, string? q, string? tab)
    {
        var all = All().Where(s => s.Kind == kind).ToList();
        IEnumerable<S> x = all;
        if (tab == "on") x = x.Where(s => s.Active); else if (tab == "off") x = x.Where(s => !s.Active); else if (tab == "def") x = x.Where(s => s.Default); else if (tab == "free") x = x.Where(s => s.Use.Count == 0);
        if (!string.IsNullOrWhiteSpace(q)) x = x.Where(s => s.Code.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        var items = x.ToList();
        var counts = new[] { new { status = "all", count = all.Count }, new { status = "on", count = all.Count(s => s.Active) }, new { status = "def", count = all.Count(s => s.Default) }, new { status = "free", count = all.Count(s => s.Use.Count == 0) }, new { status = "off", count = all.Count(s => !s.Active) } };
        return Json(new { items = items.Select(Row), total = items.Count, page = 1, pageSize = 50, totalPages = 1, counts });
    }

    [HttpGet("Get/{id:guid}")]
    public IActionResult Get(Guid id)
    {
        var s = All().FirstOrDefault(x => x.Id == id);
        if (s is null) return NotFound(new { error = "ไม่พบกลยุทธ์" });
        return Json(new
        {
            id = s.Id, head = Row(s),
            jobs = Jobs(s),
            use = s.Use.Select(a => new { wh = a.Wh, owner = a.Owner ?? "", channel = a.Channel ?? "", product = a.Product ?? "", level = a.Product is not null ? 4 : a.Owner is not null && a.Channel is not null ? 3 : a.Owner is not null || a.Channel is not null ? 2 : 1 }),
        });
    }
}
