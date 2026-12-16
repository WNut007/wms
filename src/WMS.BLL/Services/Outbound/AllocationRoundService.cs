using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.BLL.Services.Outbound;

// Batch allocation as server rounds (ALB-yyMM-nnnn). Every batch, from the orders page dialog,
// from a multi-select on the list, or from an automatic rule, becomes a round: the orders are
// fixed when the round is created (in allocation order), a background worker allocates them one
// by one (each SO in its own transaction via IAllocationService), writes the result per order and
// the counters, and checks the stop flag between orders. One running round per warehouse.
public interface IAllocationRoundService
{
    Task<AllocRoundRow> CreateAsync(Guid tenantId, NewRound r, Guid? userId, CancellationToken ct = default);
    // Worker: runs queued rounds of the warehouse until none is left. Returns rounds finished.
    Task<int> RunWarehouseAsync(Guid tenantId, Guid warehouseId, CancellationToken ct = default);
    // Scheduler: starts rounds for rules that are due and moves their next run. Returns rounds queued.
    Task<IReadOnlyList<AllocRoundRow>> RunDueRulesAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct = default);
    Task<Guid> SaveRuleAsync(Guid tenantId, AllocRuleRow rule, Guid? userId, CancellationToken ct = default);
    Task<bool> SetRuleEnabledAsync(Guid tenantId, Guid warehouseId, Guid ruleId, bool enabled, Guid? userId, CancellationToken ct = default);
    Task<AllocRoundRow> RunRuleNowAsync(Guid tenantId, Guid warehouseId, Guid ruleId, Guid? userId, CancellationToken ct = default);
}

// Starts the worker for a warehouse (Hangfire in the web app). The service calls it after a
// round is queued; the worker itself is idempotent (claims under a unique index).
public interface IAllocationRoundQueue
{
    void Kick(Guid tenantId, Guid warehouseId);
}

// Criteria saved on rules / rounds (CriteriaJson). ShipWithinMinutes is relative to the moment
// a rule round starts; ShipByUntil is absolute (manual batch).
public sealed class AllocCriteria
{
    public Guid? OwnerId { get; set; }
    public string? Channel { get; set; }
    public string? Carrier { get; set; }
    public Guid? ShopId { get; set; }
    public string? Province { get; set; }
    public DateTime? ShipByUntil { get; set; }
    public int? ShipWithinMinutes { get; set; }
    public bool OverdueOnly { get; set; }
    public string? OrderType { get; set; }
    public string? Sku { get; set; }
    public int? MinPriority { get; set; }
    public List<Guid>? Ids { get; set; }

    private static readonly JsonSerializerOptions Jso = new(JsonSerializerDefaults.Web);
    public string ToJson() => JsonSerializer.Serialize(this, Jso);
    public static AllocCriteria FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AllocCriteria();
        try { return JsonSerializer.Deserialize<AllocCriteria>(json, Jso) ?? new AllocCriteria(); }
        catch (JsonException) { return new AllocCriteria(); }
    }
}

public sealed record NewRound(Guid WarehouseId, AllocCriteria Criteria, string OrderBy, string FullMode, string Source,
    Guid? RuleId = null, string? Label = null);

public sealed class AllocationRoundService : IAllocationRoundService
{
    public static readonly string[] OrderBys = { "fifo", "shipby", "priority", "small" };
    public static readonly string[] FullModes = { "config", "full", "partial" };
    private static readonly TimeSpan Thai = TimeSpan.FromHours(7);

    private readonly IAllocRoundRepositoryFactory _rounds;
    private readonly ISoDocRepositoryFactory _docs;
    private readonly IAllocationService _alloc;
    private readonly IAllocationRoundQueue? _queue;
    private readonly ILogger<AllocationRoundService> _logger;

    public AllocationRoundService(IAllocRoundRepositoryFactory rounds, ISoDocRepositoryFactory docs, IAllocationService alloc,
        ILogger<AllocationRoundService> logger, IAllocationRoundQueue? queue = null)
    {
        _rounds = rounds; _docs = docs; _alloc = alloc; _logger = logger; _queue = queue;
    }

    public async Task<AllocRoundRow> CreateAsync(Guid tenantId, NewRound r, Guid? userId, CancellationToken ct = default)
    {
        var orderBy = OrderBys.Contains(r.OrderBy) ? r.OrderBy : "fifo";
        var fullMode = FullModes.Contains(r.FullMode) ? r.FullMode : "config";
        var c = r.Criteria;
        var until = c.ShipByUntil ?? (c.ShipWithinMinutes is { } m ? DateTime.UtcNow.AddMinutes(m) : null);
        var preview = await _docs.For(tenantId).PreviewBatchAsync(new SoBatchCriteria(r.WarehouseId, c.OwnerId, c.Channel, c.Carrier, until,
            c.OverdueOnly, c.OrderType, c.Sku, c.MinPriority, orderBy, fullMode == "full", 2000, c.ShopId, c.Province, fullMode, c.Ids), ct);
        var lines = preview.Rows.Select((x, i) => new AllocRoundLineRow(i + 1, x.Id, x.SoNumber, x.Need, x.FullOnly)).ToList();
        var round = await _rounds.For(tenantId).CreateRoundAsync(new AllocRoundRow
        {
            WarehouseId = r.WarehouseId, RuleId = r.RuleId, Source = r.Source == "rule" ? "rule" : "manual", OwnerId = c.OwnerId,
            CriteriaJson = c.ToJson(), CriteriaText = r.Label ?? Describe(c), OrderBy = orderBy, FullMode = fullMode,
            Status = lines.Count == 0 ? "Done" : "Queued", RequestedBy = userId,
        }, lines, ct);
        if (lines.Count == 0)
            await _rounds.For(tenantId).FinishAsync(round.Id, "Done", "ไม่มีออเดอร์ที่ตรงเงื่อนไข", ct);
        else
            _queue?.Kick(tenantId, r.WarehouseId);
        return round;
    }

    public async Task<int> RunWarehouseAsync(Guid tenantId, Guid warehouseId, CancellationToken ct = default)
    {
        var repo = _rounds.For(tenantId);
        var finished = 0;
        while (!ct.IsCancellationRequested && await repo.ClaimNextAsync(warehouseId, ct) is { } round)
        {
            try
            {
                var stopped = await RunRoundAsync(tenantId, round, ct);
                await repo.FinishAsync(round.Id, stopped ? "Stopped" : "Done", null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Allocation round {Round} failed", round.RoundNumber);
                await repo.FinishAsync(round.Id, "Failed", ex.Message, CancellationToken.None);
            }
            finished++;
        }
        return finished;
    }

    private async Task<bool> RunRoundAsync(Guid tenantId, AllocRoundRow round, CancellationToken ct)
    {
        var repo = _rounds.For(tenantId);
        var userId = round.RequestedBy ?? Guid.Empty;
        foreach (var l in (await repo.GetRoundLinesAsync(round.Id, ct)).Where(x => x.Result == "queued"))
        {
            if (await repo.IsStopRequestedAsync(round.Id, ct)) return true;
            ct.ThrowIfCancellationRequested();
            await repo.SetCurrentAsync(round.Id, l.SoNumber, ct);
            string result, message;
            if (l.SoStatus is not ("Open" or "Allocating"))
            {
                (result, message) = ("skip", l.SoStatus == "Allocated" ? "จัดสรรครบไปแล้วก่อนถึงคิว" : $"ออเดอร์อยู่สถานะ {l.SoStatus} แล้ว");
            }
            else
            {
                try
                {
                    var r = l.FullOnly
                        ? await _alloc.AllocateAsync(tenantId, l.SalesOrderId, null, userId, true, ct)
                        : await _alloc.AllocateAsync(tenantId, l.SalesOrderId, null, userId, ct);
                    var short_ = r.ShortfallByLineId.Values.Sum();
                    (result, message) = r.SkippedNotFull ? ("skip", "สต็อกไม่พอทั้งใบ (ตั้งค่าให้จัดสรรเฉพาะใบที่ได้ครบ)")
                        : r.IsFullyAllocated ? ("ok", "จัดสรรครบ")
                        : short_ >= l.Need ? ("fail", "ไม่มีสต็อกว่าง")
                        : ("part", $"ได้ {r.FullyAllocatedLineCount}/{r.LineCount} รายการ · ขาด {short_.ToString("0.##", CultureInfo.InvariantCulture)} ชิ้น");
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    (result, message) = ("fail", ex.Message);
                }
            }
            await repo.SetLineResultAsync(round.Id, l.Seq, result, message, ct);
        }
        return false;
    }

    public async Task<IReadOnlyList<AllocRoundRow>> RunDueRulesAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct = default)
    {
        var repo = _rounds.For(tenantId);
        var started = new List<AllocRoundRow>();
        foreach (var rule in await repo.GetDueRulesAsync(nowUtc, ct))
        {
            try
            {
                if (!await repo.HasOpenRoundForRuleAsync(rule.Id, ct))
                    started.Add(await StartRuleRoundAsync(tenantId, rule, null, ct));
                await repo.SetRuleScheduleAsync(rule.Id, NextRun(rule, nowUtc), nowUtc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Allocation rule {Rule} could not start", rule.Name);
                await repo.SetRuleScheduleAsync(rule.Id, NextRun(rule, nowUtc), null, CancellationToken.None);
            }
        }
        return started;
    }

    private Task<AllocRoundRow> StartRuleRoundAsync(Guid tenantId, AllocRuleRow rule, Guid? userId, CancellationToken ct)
    {
        var c = AllocCriteria.FromJson(rule.CriteriaJson);
        c.OwnerId = rule.OwnerId;
        c.Ids = null;
        if (rule.ScheduleType == "cutoff" && rule.BeforeCutoffMinutes is { } before) c.ShipWithinMinutes = before;
        return CreateAsync(tenantId, new NewRound(rule.WarehouseId, c, rule.OrderBy, rule.FullMode, "rule", rule.Id), userId, ct);
    }

    public async Task<AllocRoundRow> RunRuleNowAsync(Guid tenantId, Guid warehouseId, Guid ruleId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _rounds.For(tenantId);
        var rule = await repo.GetRuleAsync(ruleId, warehouseId, ct) ?? throw new KeyNotFoundException();
        if (await repo.HasOpenRoundForRuleAsync(ruleId, ct))
            throw new InvalidOperationException("รอบนี้กำลังรันหรือรอคิวอยู่แล้ว");
        return await StartRuleRoundAsync(tenantId, rule, userId, ct);
    }

    public async Task<Guid> SaveRuleAsync(Guid tenantId, AllocRuleRow rule, Guid? userId, CancellationToken ct = default)
    {
        Validate(rule);
        rule.NextRunAt = rule.IsEnabled && rule.Mode == "schedule" ? NextRun(rule, DateTime.UtcNow) : null;
        var repo = _rounds.For(tenantId);
        var id = await repo.SaveRuleAsync(rule, userId, ct);
        await SyncOwnerAutoAllocateAsync(repo, rule, userId, ct);
        return id;
    }

    public async Task<bool> SetRuleEnabledAsync(Guid tenantId, Guid warehouseId, Guid ruleId, bool enabled, Guid? userId, CancellationToken ct = default)
    {
        var repo = _rounds.For(tenantId);
        var rule = await repo.GetRuleAsync(ruleId, warehouseId, ct);
        if (rule is null) return false;
        rule.IsEnabled = enabled;
        var ok = await repo.SetRuleEnabledAsync(ruleId, warehouseId, enabled,
            enabled && rule.Mode == "schedule" ? NextRun(rule, DateTime.UtcNow) : null, userId, ct);
        if (ok) await SyncOwnerAutoAllocateAsync(repo, rule, userId, ct);
        return ok;
    }

    // Nut007 2026-12-16: a Storer on scheduled / manual rounds must not also be auto-allocated by
    // OMS as soon as orders arrive (the two would compete for stock). "instant" turns it back on.
    private static async Task SyncOwnerAutoAllocateAsync(IAllocRoundRepository repo, AllocRuleRow rule, Guid? userId, CancellationToken ct)
    {
        if (rule.OwnerId is not { } owner || !rule.IsEnabled) return;
        await repo.SetOwnerAutoAllocateAsync(owner, rule.Mode == "instant", userId, ct);
    }

    public static void Validate(AllocRuleRow r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) throw new ArgumentException("ใส่ชื่อรอบ");
        if (r.Mode is not ("instant" or "schedule" or "manual")) throw new ArgumentException("โหมดไม่ถูกต้อง");
        if (!OrderBys.Contains(r.OrderBy)) throw new ArgumentException("ลำดับไม่ถูกต้อง");
        if (!FullModes.Contains(r.FullMode)) throw new ArgumentException("ตัวเลือกสต็อกไม่พอไม่ถูกต้อง");
        if (r.Mode != "schedule" && r.OwnerId is null) throw new ArgumentException("โหมดทันที / คลังกดเอง ต้องเลือก Storer (ใช้เปิด-ปิดจัดสรรอัตโนมัติของ OMS)");
        if (r.Mode != "schedule") { r.ScheduleType = null; return; }
        switch (r.ScheduleType)
        {
            case "every":
                if (r.EveryMinutes is not (>= 5 and <= 1440)) throw new ArgumentException("ทุก N นาที ต้องอยู่ระหว่าง 5 ถึง 1440");
                break;
            case "times":
                if (ParseTimes(r.Times).Count == 0) throw new ArgumentException("ใส่เวลาอย่างน้อย 1 เวลา");
                r.Times = string.Join(",", ParseTimes(r.Times).Select(t => t.ToString(@"hh\:mm")));
                break;
            case "cutoff":
                if (r.BeforeCutoffMinutes is not (>= 10 and <= 1440)) throw new ArgumentException("ก่อนเวลาส่งภายใน ต้องอยู่ระหว่าง 10 ถึง 1440 นาที");
                break;
            default: throw new ArgumentException("เลือกแบบตารางเวลา");
        }
    }

    public static List<TimeSpan> ParseTimes(string? times) =>
        (times ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => TimeSpan.TryParseExact(t, @"h\:mm", CultureInfo.InvariantCulture, out var v) ? v : (TimeSpan?)null)
            .Where(t => t is { } v && v >= TimeSpan.Zero && v < TimeSpan.FromDays(1)).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

    // Next run in UTC, computed on Thai wall-clock time.
    //   every  : next slot From + k*N inside the From-To window (else next day's From)
    //   times  : the next listed time
    //   cutoff : every 10 minutes (:00, :10, ...); each round takes orders due within BeforeCutoffMinutes
    public static DateTime? NextRun(AllocRuleRow r, DateTime nowUtc)
    {
        if (r.Mode != "schedule") return null;
        var now = nowUtc + Thai;
        DateTime next;
        switch (r.ScheduleType)
        {
            case "every":
            {
                // Slots on a fixed grid from From (08:00, 08:30, ...) so the times shown stay stable.
                var step = Math.Max(1, r.EveryMinutes ?? 30);
                var from = r.FromTime ?? TimeSpan.Zero;
                var to = r.ToTime ?? new TimeSpan(23, 59, 0);
                var nowMin = (int)now.TimeOfDay.TotalMinutes;
                var fromMin = (int)from.TotalMinutes;
                var cand = nowMin < fromMin ? now.Date + from : now.Date + from + TimeSpan.FromMinutes(((nowMin - fromMin) / step + 1) * step);
                if (cand.TimeOfDay > to || cand.Date > now.Date) cand = now.Date.AddDays(1) + from;
                next = cand;
                break;
            }
            case "times":
            {
                var times = ParseTimes(r.Times);
                if (times.Count == 0) return null;
                var t = times.FirstOrDefault(x => now.Date + x > now, TimeSpan.MinValue);
                next = t == TimeSpan.MinValue ? now.Date.AddDays(1) + times[0] : now.Date + t;
                break;
            }
            case "cutoff":
                next = now.Date.AddMinutes(((int)now.TimeOfDay.TotalMinutes / 10 + 1) * 10);
                break;
            default: return null;
        }
        return DateTime.SpecifyKind(next - Thai, DateTimeKind.Utc);
    }

    private static readonly Dictionary<string, string> TypeText = new() { ["single"] = "ชิ้นเดียว", ["multi"] = "หลายชิ้น" };

    public static string Describe(AllocCriteria c)
    {
        if (c.Ids is { Count: > 0 }) return $"เลือกจากรายการ {c.Ids.Count} ใบ";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(c.Channel)) parts.Add("ช่องทาง " + c.Channel);
        if (!string.IsNullOrEmpty(c.Carrier)) parts.Add("ขนส่ง " + c.Carrier);
        if (!string.IsNullOrEmpty(c.Province)) parts.Add("จังหวัด " + c.Province);
        if (c.ShipByUntil is { } u) parts.Add("ส่งภายใน ≤ " + (u + Thai).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture));
        if (c.ShipWithinMinutes is { } m) parts.Add($"ส่งภายใน ≤ {m} นาทีข้างหน้า");
        if (c.OverdueOnly) parts.Add("เฉพาะที่เลยกำหนด");
        if (c.OrderType is { } t && TypeText.TryGetValue(t, out var tt)) parts.Add("ออเดอร์" + tt);
        if (!string.IsNullOrEmpty(c.Sku)) parts.Add("มี SKU " + c.Sku);
        if (c.MinPriority is { } p) parts.Add($"ลูกค้าสำคัญ ≥ {p}");
        return parts.Count == 0 ? "ทุกออเดอร์ที่รอจัดสรร" : string.Join(" · ", parts);
    }
}
