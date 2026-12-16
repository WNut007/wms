using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-16, waiting for Nut007's OK): allocation rounds (background batch runs) and
// per-Storer auto allocation rules. Data below is generated from real orders in the warehouse so
// the screens look real; nothing is stored yet. Real build = outbound.AllocationRounds/RoundLines
// + outbound.AllocationRules + a Hangfire job per round.
public sealed partial class OutboundOrdersController
{
    [HttpGet("Rounds")]
    public async Task<IActionResult> Rounds(CancellationToken ct)
    {
        ViewBag.Lookups = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Outbound/AllocRounds.cshtml");
    }

    [HttpGet("Rules")]
    public async Task<IActionResult> Rules(CancellationToken ct)
    {
        ViewBag.Lookups = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Outbound/AllocRules.cshtml");
    }

    private async Task<List<SoListRow>> MockOrders(CancellationToken ct)
    {
        var r = await _docs.For(TenantId).GetPagedAsync(new SoFilter(null, "active", null, null, null, null, _user.WarehouseId, 1, 200, null), ct);
        return r.Items.ToList();
    }

    private sealed record MockRound(Guid Id, string No, string Status, string Source, string? RuleName, string Owner, string Criteria,
        string Order, bool FullOnly, int Total, int Done, int Ok, int Part, int Fail, string? Cur, string By, DateTime StartedAt,
        DateTime? FinishedAt, int Sec);

    private static List<MockRound> BuildRounds()
    {
        var now = DateTime.UtcNow;
        var rows = new List<MockRound>();
        var spec = new (string st, string src, string? rule, string owner, string crit, string ord, bool full, int tot, int ok, int part, int fail, int ago, int sec, string by)[]
        {
            ("Running", "rule", "Shopee รอบเช้า-บ่าย", "SAMPLE", "ช่องทาง Shopee · ส่งภายใน ≤ วันนี้ 14:00", "shipby", true, 42, 17, 0, 1, 2, 0, "ระบบ (รอบอัตโนมัติ)"),
            ("Queued", "manual", null, "SAMPLE", "Storer SAMPLE · ขนส่ง Flash Express", "priority", false, 12, 0, 0, 0, 0, 0, "System Administrator"),
            ("Done", "rule", "Shopee รอบเช้า-บ่าย", "SAMPLE", "ช่องทาง Shopee · ส่งภายใน ≤ วันนี้ 14:00", "shipby", true, 63, 58, 0, 5, 32, 41, "ระบบ (รอบอัตโนมัติ)"),
            ("Done", "rule", "ก่อน cut-off ขนส่ง", "SAMPLE", "ทุกช่องทาง · ส่งภายใน ≤ 60 นาทีข้างหน้า", "shipby", false, 21, 18, 2, 1, 75, 14, "ระบบ (รอบอัตโนมัติ)"),
            ("Stopped", "manual", null, "SAMPLE", "ช่องทาง Lazada · ออเดอร์ชิ้นเดียว", "fifo", true, 80, 31, 0, 0, 140, 22, "System Administrator"),
            ("Done", "manual", null, "SAMPLE", "Storer SAMPLE · ลูกค้าสำคัญ ≥ 5", "priority", false, 9, 9, 0, 0, 200, 6, "System Administrator"),
            ("Failed", "rule", "TikTok ทุก 30 นาที", "SAMPLE", "ช่องทาง TikTok Shop", "small", true, 15, 3, 0, 0, 260, 3, "ระบบ (รอบอัตโนมัติ)"),
            ("Done", "rule", "TikTok ทุก 30 นาที", "SAMPLE", "ช่องทาง TikTok Shop", "small", true, 27, 24, 0, 3, 290, 18, "ระบบ (รอบอัตโนมัติ)"),
        };
        var n = 12;
        foreach (var s in spec)
        {
            var started = now.AddMinutes(-s.ago - Math.Max(1, s.sec / 60));
            var done = s.st == "Queued" ? 0 : s.ok + s.part + s.fail;
            rows.Add(new MockRound(new Guid($"00000000-0000-0000-0000-{n:D12}"), $"ALB-2612-{n:D4}", s.st, s.src, s.rule, s.owner, s.crit, s.ord, s.full,
                s.tot, done, s.ok, s.part, s.fail, s.st == "Running" ? "SO-2612-0113" : null, s.by,
                s.st == "Queued" ? now : started, s.st is "Running" or "Queued" ? null : started.AddSeconds(s.sec), s.st == "Running" ? 38 : s.sec));
            n--;
        }
        return rows;
    }

    [HttpGet("Rounds/Data")]
    public IActionResult RoundsData(string? status)
    {
        var all = BuildRounds();
        var items = string.IsNullOrEmpty(status) || status == "all" ? all : all.Where(r => r.Status.Equals(status, StringComparison.OrdinalIgnoreCase) || (status == "live" && r.Status is "Running" or "Queued")).ToList();
        var counts = all.GroupBy(r => r.Status).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items, total = items.Count, page = 1, pageSize = 50, totalPages = 1, counts });
    }

    [HttpGet("Rounds/Get/{id:guid}")]
    public async Task<IActionResult> RoundsGet(Guid id, CancellationToken ct)
    {
        var r = BuildRounds().FirstOrDefault(x => x.Id == id);
        if (r is null) return NotFound();
        var so = await MockOrders(ct);
        var lines = new List<object>();
        for (var i = 0; i < r.Total; i++)
        {
            var o = so.Count > 0 ? so[i % so.Count] : null;
            string res; string? msg;
            if (i < r.Ok) { res = "ok"; msg = "จัดสรรครบ"; }
            else if (i < r.Ok + r.Part) { res = "part"; msg = "จัดสรรได้ 1/2 รายการ · ขาด SMP-012 24 EA"; }
            else if (i < r.Ok + r.Part + r.Fail) { res = "fail"; msg = r.Status == "Failed" ? "เชื่อมต่อฐานข้อมูลไม่ได้ (timeout) · ระบบจะลองใหม่รอบถัดไป" : r.FullOnly ? "ข้าม: สต็อกไม่พอทั้งใบ (SMP-012 ขาด 40 EA)" : "สต็อกไม่พอ (SMP-012 ขาด 40 EA)"; }
            else if (r.Status == "Running" && i == r.Done) { res = "now"; msg = null; }
            else if (r.Status == "Stopped") { res = "skip"; msg = "หยุดก่อนถึงคิว"; }
            else { res = "queued"; msg = null; }
            lines.Add(new
            {
                seq = i + 1, soNumber = o?.SoNumber ?? $"SO-2612-{i + 1:D4}", customerName = o?.CustomerName, channelName = o?.ChannelName, channelCode = o?.ChannelCode,
                shipByDeadline = o?.ShipByDeadline, need = o?.Ordered ?? 1, result = res, message = msg, id = o?.Id
            });
        }
        return Json(new { head = r, id = r.Id, lines });
    }

    private sealed record MockRule(Guid Id, string OwnerCode, string OwnerName, string Name, string Mode, string? Channel, string Criteria,
        string ScheduleType, int Every, string From, string To, string[] Times, int BeforeMin, string Order, bool FullOnly, bool Enabled,
        DateTime? NextRun, string? LastNo, int LastOk, int LastPart, int LastFail, DateTime? LastAt);

    private static List<MockRule> BuildRules(SoLookups lk)
    {
        var now = DateTime.UtcNow;
        var owners = lk.Owners.Count > 0 ? lk.Owners : new List<SoLookupItem>();
        string Code(int i) => owners.Count > i ? owners[i].Code : $"OWN{i + 1}";
        string Name(int i) => owners.Count > i ? owners[i].Name : $"Storer {i + 1}";
        return new List<MockRule>
        {
            new(new Guid("00000000-0000-0000-0001-000000000001"), Code(0), Name(0), "Shopee รอบเช้า-บ่าย", "schedule", "SHOPEE", "ช่องทาง Shopee · ส่งภายใน ≤ รอบตัด", "times", 0, "", "", new[] { "09:00", "11:30", "14:00", "16:30" }, 0, "shipby", true, true, now.AddMinutes(18), "ALB-2612-0010", 58, 0, 5, now.AddMinutes(-32)),
            new(new Guid("00000000-0000-0000-0001-000000000002"), Code(0), Name(0), "TikTok ทุก 30 นาที", "schedule", "TIKTOK", "ช่องทาง TikTok Shop", "every", 30, "08:00", "20:00", Array.Empty<string>(), 0, "small", true, true, now.AddMinutes(9), "ALB-2612-0006", 24, 0, 3, now.AddMinutes(-290)),
            new(new Guid("00000000-0000-0000-0001-000000000003"), Code(0), Name(0), "ก่อน cut-off ขนส่ง", "schedule", null, "ทุกช่องทาง · ส่งภายใน ≤ 60 นาทีข้างหน้า", "cutoff", 0, "", "", Array.Empty<string>(), 60, "shipby", false, true, now.AddMinutes(44), "ALB-2612-0009", 18, 2, 1, now.AddMinutes(-75)),
            new(new Guid("00000000-0000-0000-0001-000000000004"), Code(1), Name(1), "จัดสรรทันทีที่ออเดอร์เข้า", "instant", null, "ทุกออเดอร์ของ Storer นี้", "", 0, "", "", Array.Empty<string>(), 0, "fifo", false, true, null, null, 0, 0, 0, null),
            new(new Guid("00000000-0000-0000-0001-000000000005"), Code(2), Name(2), "คลังกดเอง", "manual", null, "ไม่มีรอบอัตโนมัติ · ใช้จัดสรรแบบกลุ่มจากหน้าออเดอร์", "", 0, "", "", Array.Empty<string>(), 0, "shipby", true, true, null, null, 0, 0, 0, null),
            new(new Guid("00000000-0000-0000-0001-000000000006"), Code(0), Name(0), "Lazada สิ้นวัน (ปิดไว้)", "schedule", "LAZADA", "ช่องทาง Lazada", "times", 0, "", "", new[] { "18:00" }, 0, "fifo", false, false, null, null, 0, 0, 0, null),
        };
    }

    [HttpGet("Rules/Data")]
    public async Task<IActionResult> RulesData(string? mode, CancellationToken ct)
    {
        var all = BuildRules(await _docs.For(TenantId).GetLookupsAsync(ct));
        var items = string.IsNullOrEmpty(mode) || mode == "all" ? all : all.Where(r => r.Mode == mode).ToList();
        var counts = all.GroupBy(r => r.Mode).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items, total = items.Count, page = 1, pageSize = 50, totalPages = 1, counts });
    }

    [HttpGet("Rules/Get/{id:guid}")]
    public async Task<IActionResult> RulesGet(Guid id, CancellationToken ct)
    {
        var r = BuildRules(await _docs.For(TenantId).GetLookupsAsync(ct)).FirstOrDefault(x => x.Id == id);
        if (r is null) return NotFound();
        var rounds = BuildRounds().Where(x => x.RuleName == r.Name).ToList();
        return Json(new { head = r, id = r.Id, rounds });
    }
}
