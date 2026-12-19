using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Outbound;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Allocation rounds (every batch allocation runs on the server as a round, ALB-yyMM-nnnn) and the
// auto-round rules per warehouse / Storer (Nut007 2026-12-16, mockups 15-19).
//   GET  Rounds, Rounds/Data, Rounds/Get/{id}, Rounds/Live   list / pane / live progress (dialog + top bar)
//   POST Rounds/Create                 batch dialog or selected orders -> new round
//   POST Rounds/Stop/{id}              stop after the current order (queued: cancel at once)
//   POST Rounds/Rerun/{id}             new round with the orders of a round that did not allocate in full
//   GET  Rules, Rules/Data, Rules/Get/{id}; POST Rules/Save, Rules/Enable/{id}, Rules/RunNow/{id}
public sealed partial class OutboundOrdersController
{
    private int LiveThreshold => Math.Max(1, _config.GetValue("Allocation:LiveThreshold", 50));

    private IActionResult? NeedWarehouse(out Guid wh)
    {
        wh = _user.WarehouseId ?? Guid.Empty;
        return wh == Guid.Empty ? BadRequest(new { error = "เลือกคลังก่อน" }) : null;
    }

    private async Task<IActionResult> PageView(string view, CancellationToken ct)
    {
        ViewBag.Lookups = await _docs.For(TenantId).GetLookupsAsync(ct);
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.LiveThreshold = LiveThreshold;
        return View(view);
    }

    [HttpGet("Rounds")]
    public Task<IActionResult> Rounds(CancellationToken ct) => PageView("~/Views/Outbound/AllocRounds.cshtml", ct);

    [HttpGet("Rules")]
    public Task<IActionResult> Rules(CancellationToken ct) => PageView("~/Views/Outbound/AllocRules.cshtml", ct);

    private static object RoundJson(AllocRoundRow r) => new
    {
        id = r.Id, no = r.RoundNumber, status = r.Status, source = r.Source, ruleId = r.RuleId, ruleName = r.RuleName, owner = r.OwnerCode,
        criteria = r.CriteriaText, order = r.OrderBy, fullMode = r.FullMode, strategy = r.StrategyCode, total = r.Total, done = r.Done, ok = r.OkCount, part = r.PartCount,
        fail = r.FailCount, skip = r.SkipCount, cur = r.CurrentSoNumber, stopRequested = r.StopRequested, error = r.Error,
        by = r.Source == "rule" && r.RequestedBy is null ? "ระบบ (รอบอัตโนมัติ)" : r.RequestedByName ?? "",
        createdAt = r.CreatedAt, startedAt = r.StartedAt ?? r.CreatedAt, finishedAt = r.FinishedAt,
        sec = r.StartedAt is { } s ? (int)Math.Max(0, ((r.FinishedAt ?? DateTime.UtcNow) - s).TotalSeconds) : (int?)null,
    };

    [HttpGet("Rounds/Data")]
    public async Task<IActionResult> RoundsData(string? status, string? src, string? q, int page = 1, int size = 50, CancellationToken ct = default)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var repo = _rounds.For(TenantId);
        var p = await repo.ListRoundsAsync(wh, status is null or "all" ? null : status, src, q, page, size, ct);
        var counts = await repo.CountRoundsAsync(wh, ct);
        return Json(new { items = p.Items.Select(RoundJson), p.Total, p.Page, p.PageSize, p.TotalPages, counts });
    }

    [HttpGet("Rounds/Get/{id:guid}")]
    public async Task<IActionResult> RoundsGet(Guid id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var repo = _rounds.For(TenantId);
        var r = await repo.GetRoundAsync(id, wh, ct);
        if (r is null) return NotFound(new { error = "ไม่พบรอบนี้" });
        var lines = (await repo.GetRoundLinesAsync(id, ct)).Select(l => new
        {
            seq = l.Seq, id = l.SalesOrderId, soNumber = l.SoNumber, customerName = l.CustomerName, channelName = l.ChannelName,
            channelCode = l.ChannelCode, shipByDeadline = l.ShipByDeadline, need = l.Need, fullOnly = l.FullOnly,
            result = l.Result == "queued" && r.Status == "Running" && l.SoNumber == r.CurrentSoNumber ? "now" : l.Result,
            message = l.Message,
        });
        return Json(new { head = RoundJson(r), id = r.Id, lines });
    }

    // Rounds still queued / running in this warehouse (+ the ones asked for by id, e.g. the dialog's own round once it finished).
    [HttpGet("Rounds/Live")]
    public async Task<IActionResult> RoundsLive(Guid? id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var repo = _rounds.For(TenantId);
        var live = (await repo.ListRoundsAsync(wh, "live", null, null, 1, 20, ct)).Items.ToList();
        if (id is { } one && live.All(x => x.Id != one) && await repo.GetRoundAsync(one, wh, ct) is { } r) live.Insert(0, r);
        return Json(new { items = live.Select(RoundJson) });
    }

    public sealed record RoundBody(Guid? OwnerId, string? Channel, string? Carrier, Guid? ShopId, string? Province, DateTime? ShipByUntil,
        bool OverdueOnly, string? OrderType, string? Sku, int? MinPriority, string? Order, string? FullMode, List<Guid>? Ids, Guid? StrategyId = null);

    private static AllocCriteria Criteria(RoundBody b) => new()
    {
        OwnerId = b.OwnerId, Channel = Nz(b.Channel), Carrier = Nz(b.Carrier), ShopId = b.ShopId, Province = Nz(b.Province),
        ShipByUntil = b.ShipByUntil?.ToUniversalTime(), OverdueOnly = b.OverdueOnly, OrderType = Nz(b.OrderType), Sku = Nz(b.Sku),
        MinPriority = b.MinPriority, Ids = b.Ids is { Count: > 0 } ? b.Ids.Distinct().Take(2000).ToList() : null,
    };

    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [HttpPost("Rounds/Create")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RoundsCreate([FromBody] RoundBody b, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var c = Criteria(b);
        var label = await LabelAsync(c, ct);
        var r = await _roundSvc.CreateAsync(TenantId, new NewRound(wh, c, b.Order ?? "fifo", b.FullMode ?? "config", "manual", null, label, b.StrategyId), UserId, ct);
        return Json(new { id = r.Id, no = r.RoundNumber, total = r.Total, live = r.Total <= LiveThreshold, threshold = LiveThreshold });
    }

    // Criteria text with names instead of ids (Storer / shop).
    private async Task<string> LabelAsync(AllocCriteria c, CancellationToken ct)
    {
        var text = AllocationRoundService.Describe(c);
        if (c.Ids is { Count: > 0 } || (c.OwnerId is null && c.ShopId is null)) return text;
        var lk = await _docs.For(TenantId).GetLookupsAsync(ct);
        var head = new List<string>();
        if (c.OwnerId is { } o && lk.Owners.FirstOrDefault(x => x.Id.Equals(o.ToString(), StringComparison.OrdinalIgnoreCase)) is { } ow) head.Add("Storer " + ow.Code);
        if (c.ShopId is { } s && lk.Shops.FirstOrDefault(x => x.Id.Equals(s.ToString(), StringComparison.OrdinalIgnoreCase)) is { } sh) head.Add("ร้าน " + sh.Name);
        return text == "ทุกออเดอร์ที่รอจัดสรร" && head.Count > 0 ? string.Join(" · ", head) : string.Join(" · ", head.Append(text));
    }

    [HttpPost("Rounds/Stop/{id:guid}")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RoundsStop(Guid id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var st = await _rounds.For(TenantId).RequestStopAsync(id, wh, _user.UserId, ct);
        return st is null ? BadRequest(new { error = "รอบนี้จบไปแล้ว" })
            : Json(new { status = st, message = st == "Stopped" ? "ยกเลิกรอบที่รอคิวแล้ว" : "จะหยุดหลังออเดอร์ที่กำลังทำอยู่" });
    }

    [HttpPost("Rounds/Rerun/{id:guid}")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RoundsRerun(Guid id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var repo = _rounds.For(TenantId);
        var r = await repo.GetRoundAsync(id, wh, ct);
        if (r is null) return NotFound(new { error = "ไม่พบรอบนี้" });
        var ids = (await repo.GetRoundLinesAsync(id, ct)).Where(l => l.Result is "part" or "fail" or "skip" or "queued" && l.SoStatus is "Open" or "Allocating")
            .Select(l => l.SalesOrderId).ToList();
        if (ids.Count == 0) return BadRequest(new { error = "ไม่มีออเดอร์ที่ยังรอจัดสรรในรอบนี้" });
        var c = new AllocCriteria { Ids = ids, OwnerId = r.OwnerId };
        var n = await _roundSvc.CreateAsync(TenantId, new NewRound(wh, c, r.OrderBy, r.FullMode, "manual", null,
            $"รันใหม่จาก {r.RoundNumber} · {ids.Count} ใบที่ยังไม่ครบ", r.StrategyId), UserId, ct);
        return Json(new { id = n.Id, no = n.RoundNumber, total = n.Total });
    }

    // ---------- rules ----------

    private static object RuleJson(AllocRuleRow r)
    {
        var c = AllocCriteria.FromJson(r.CriteriaJson);
        return new
        {
            id = r.Id, version = r.Version, name = r.Name, ownerId = r.OwnerId, ownerCode = r.OwnerCode, ownerName = r.OwnerName,
            mode = r.Mode, scheduleType = r.ScheduleType, every = r.EveryMinutes, from = r.FromTime?.ToString(@"hh\:mm"), to = r.ToTime?.ToString(@"hh\:mm"),
            times = AllocationRoundService.ParseTimes(r.Times).Select(t => t.ToString(@"hh\:mm")).ToList(), beforeMin = r.BeforeCutoffMinutes,
            order = r.OrderBy, fullMode = r.FullMode, strategyId = r.StrategyId, strategy = r.StrategyCode, enabled = r.IsEnabled, nextRun = r.NextRunAt, channel = c.Channel,
            criteria = r.Mode == "instant" ? "ทุกออเดอร์ที่เข้าคลัง" : r.Mode == "manual" ? "ไม่มีรอบอัตโนมัติ · ใช้จัดสรรแบบกลุ่มจากหน้าออเดอร์"
                : AllocationRoundService.Describe(new AllocCriteria
                {
                    Channel = c.Channel, Carrier = c.Carrier, Province = c.Province, OverdueOnly = c.OverdueOnly, OrderType = c.OrderType, Sku = c.Sku,
                    MinPriority = c.MinPriority, ShipWithinMinutes = r.ScheduleType == "cutoff" ? r.BeforeCutoffMinutes : c.ShipWithinMinutes,
                }),
            crit = new
            {
                channel = c.Channel ?? "", carrier = c.Carrier ?? "", shopId = c.ShopId?.ToString() ?? "", province = c.Province ?? "",
                shipWithin = c.ShipWithinMinutes?.ToString() ?? "", overdueOnly = c.OverdueOnly, orderType = c.OrderType ?? "", sku = c.Sku ?? "",
                minPriority = c.MinPriority?.ToString() ?? "",
            },
            lastNo = r.LastNumber, lastStatus = r.LastStatus, lastOk = r.LastOk, lastPart = r.LastPart, lastFail = r.LastFail, lastAt = r.LastAt,
        };
    }

    [HttpGet("Rules/Data")]
    public async Task<IActionResult> RulesData(string? mode, string? q, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var all = await _rounds.For(TenantId).ListRulesAsync(wh, q, ct);
        var items = mode is null or "" or "all" ? all : all.Where(r => r.Mode == mode).ToList();
        var counts = all.GroupBy(r => r.Mode).Select(g => new { status = g.Key, count = g.Count() });
        return Json(new { items = items.Select(RuleJson), total = items.Count, page = 1, pageSize = items.Count, totalPages = 1, counts });
    }

    [HttpGet("Rules/Get/{id:guid}")]
    public async Task<IActionResult> RulesGet(Guid id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var repo = _rounds.For(TenantId);
        var r = await repo.GetRuleAsync(id, wh, ct);
        if (r is null) return NotFound(new { error = "ไม่พบรอบอัตโนมัตินี้" });
        var rounds = (await repo.GetRoundsOfRuleAsync(id, 20, ct)).Select(RoundJson);
        return Json(new { head = RuleJson(r), id = r.Id, rounds });
    }

    public sealed record RuleCrit(string? Channel, string? Carrier, Guid? ShopId, string? Province, int? ShipWithin, bool OverdueOnly,
        string? OrderType, string? Sku, int? MinPriority);
    public sealed record RuleBody(Guid? Id, int Version, string Name, Guid? OwnerId, string Mode, string? ScheduleType, int? Every,
        string? From, string? To, List<string>? Times, int? BeforeMin, string Order, string FullMode, bool Enabled, RuleCrit? Crit, Guid? StrategyId = null);

    private static TimeSpan? Hm(string? s) => TimeSpan.TryParse(s, out var t) ? t : null;

    [HttpPost("Rules/Save")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RulesSave([FromBody] RuleBody b, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        var c = b.Crit;
        var rule = new AllocRuleRow
        {
            Id = b.Id ?? Guid.Empty, Version = b.Version, WarehouseId = wh, OwnerId = b.OwnerId, Name = (b.Name ?? "").Trim(), Mode = b.Mode,
            ScheduleType = b.ScheduleType, EveryMinutes = b.Every, FromTime = Hm(b.From), ToTime = Hm(b.To),
            Times = b.Times is null ? null : string.Join(",", b.Times), BeforeCutoffMinutes = b.BeforeMin, OrderBy = b.Order, FullMode = b.FullMode,
            IsEnabled = b.Enabled, StrategyId = b.StrategyId,
            CriteriaJson = new AllocCriteria
            {
                Channel = Nz(c?.Channel), Carrier = Nz(c?.Carrier), ShopId = c?.ShopId, Province = Nz(c?.Province), ShipWithinMinutes = c?.ShipWithin,
                OverdueOnly = c?.OverdueOnly ?? false, OrderType = Nz(c?.OrderType), Sku = Nz(c?.Sku), MinPriority = c?.MinPriority,
            }.ToJson(),
        };
        try
        {
            var id = await _roundSvc.SaveRuleAsync(TenantId, rule, _user.UserId, ct);
            return Json(new { id });
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return BadRequest(new { error = e.Message }); }
    }

    public sealed record EnableBody(bool Enabled);

    [HttpPost("Rules/Enable/{id:guid}")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RulesEnable(Guid id, [FromBody] EnableBody b, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        return await _roundSvc.SetRuleEnabledAsync(TenantId, wh, id, b.Enabled, _user.UserId, ct) ? Json(new { ok = true }) : NotFound(new { error = "ไม่พบรอบอัตโนมัตินี้" });
    }

    [HttpPost("Rules/RunNow/{id:guid}")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> RulesRunNow(Guid id, CancellationToken ct)
    {
        if (NeedWarehouse(out var wh) is { } bad) return bad;
        try
        {
            var r = await _roundSvc.RunRuleNowAsync(TenantId, wh, id, _user.UserId, ct);
            return Json(new { id = r.Id, no = r.RoundNumber, total = r.Total });
        }
        catch (KeyNotFoundException) { return NotFound(new { error = "ไม่พบรอบอัตโนมัตินี้" }); }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }
}
