using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.BLL.Strategies.Outbound;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.BLL.Services.Outbound.Picking;

public sealed record WaveRequest(Guid WarehouseId, Guid? StrategyId, string? Method, int? MaxOrders, int? MaxQty, bool? ByCarrier, bool? NoCross,
    string? Channel, string? Carrier, DateTime? ShipByUntil, string? Kind, IReadOnlyCollection<Guid>? Ids, Guid? PickerId, string Source = "manual");

public sealed record WavePreview(int Orders, int Lines, decimal Qty, IReadOnlyList<WavePlan> Plans);

public sealed record WaveCreated(Guid Id, string WaveNumber, int Orders, string Method, string? StrategyCode);

public interface IPickWaveService
{
    Task<WavePreview> PreviewAsync(Guid tenantId, WaveRequest r, CancellationToken ct = default);
    Task<IReadOnlyList<WaveCreated>> CreateAsync(Guid tenantId, WaveRequest r, Guid userId, CancellationToken ct = default);
    Task<int> CancelAsync(Guid tenantId, Guid warehouseId, Guid waveId, string reason, Guid userId, CancellationToken ct = default);
    // Confirm the whole job as fully picked (desktop, when nobody scanned on mobile).
    Task<int> ConfirmAllAsync(Guid tenantId, Guid warehouseId, Guid waveId, Guid userId, CancellationToken ct = default);
    // Send what short picks left open back to allocation (supervisor button, or automatic per strategy).
    Task<int> ReallocateShortAsync(Guid tenantId, Guid warehouseId, Guid waveId, Guid userId, CancellationToken ct = default);
}

// Builds pick jobs from allocated orders with a Picking Strategy (chosen by the person, else the most specific
// assignment for the order's Storer + channel, else the warehouse default, else built-in batch 12 / 60).
public sealed class PickWaveService : IPickWaveService
{
    private readonly IPickWaveRepositoryFactory _waves;
    private readonly IStrategyRepositoryFactory _strategies;
    private readonly IPickTaskService _tasks;
    private readonly IAllocationService _alloc;
    private readonly ILogger<PickWaveService> _logger;

    public PickWaveService(IPickWaveRepositoryFactory waves, IStrategyRepositoryFactory strategies, IPickTaskService tasks,
        IAllocationService alloc, ILogger<PickWaveService> logger)
    {
        _waves = waves; _strategies = strategies; _tasks = tasks; _alloc = alloc; _logger = logger;
    }

    public static readonly ResolvedStrategy<PickStrategySettings> BuiltIn = new(null, "STD", "ค่าเริ่มต้นระบบ", new PickStrategySettings());

    public async Task<WavePreview> PreviewAsync(Guid tenantId, WaveRequest r, CancellationToken ct = default)
    {
        var cands = await _waves.For(tenantId).GetCandidatesAsync(
            new WaveCandidateFilter(r.WarehouseId, r.Channel, r.Carrier, r.ShipByUntil, r.Kind, r.Ids), ct);
        var plans = await PlanAsync(tenantId, r, cands, ct);
        return new WavePreview(cands.Count, cands.Sum(c => c.Lines), cands.Sum(c => c.Qty), plans);
    }

    private async Task<List<WavePlan>> PlanAsync(Guid tenantId, WaveRequest r, IReadOnlyList<WaveCandidate> cands, CancellationToken ct)
    {
        var repo = _strategies.For(tenantId);
        var plans = new List<WavePlan>();
        if (r.StrategyId is { } sid)
        {
            var b = await repo.GetBindingByIdAsync(sid, ct) ?? throw new InvalidOperationException("ไม่พบกลยุทธ์การหยิบที่เลือก");
            plans.AddRange(WaveBuilder.Build(cands, Override(StrategyMatcher.ToResolved<PickStrategySettings>(b)!, r), r.Method));
            return plans;
        }
        // Per order: most specific assignment (Storer + channel). Orders with the same strategy are grouped together.
        var bindings = await repo.GetBindingsAsync("pick", r.WarehouseId, ct);
        foreach (var g in cands.GroupBy(o => StrategyMatcher.Best(bindings, o.OwnerId, o.ChannelId, null, null)?.StrategyId))
        {
            var st = g.Key is null ? BuiltIn : StrategyMatcher.ToResolved<PickStrategySettings>(bindings.First(b => b.StrategyId == g.Key))!;
            plans.AddRange(WaveBuilder.Build(g, Override(st, r), r.Method));
        }
        return plans;
    }

    // Dialog changes (method / size / split) apply on top of the strategy for this run only.
    private static ResolvedStrategy<PickStrategySettings> Override(ResolvedStrategy<PickStrategySettings> st, WaveRequest r)
    {
        if (r.MaxOrders is null && r.MaxQty is null && r.ByCarrier is null && r.NoCross is null) return st;
        var s = StrategyJson.Read<PickStrategySettings>(StrategyJson.Write(st.Settings));
        if (r.MaxOrders is { } mo) s.MaxOrders = mo;
        if (r.MaxQty is { } mq) s.MaxQty = mq;
        if (r.ByCarrier is { } bc) s.ByCarrier = bc;
        if (r.NoCross is { } nc) s.NoCross = nc;
        return st with { Settings = s };
    }

    public async Task<IReadOnlyList<WaveCreated>> CreateAsync(Guid tenantId, WaveRequest r, Guid userId, CancellationToken ct = default)
    {
        var repo = _waves.For(tenantId);
        var cands = await repo.GetCandidatesAsync(new WaveCandidateFilter(r.WarehouseId, r.Channel, r.Carrier, r.ShipByUntil, r.Kind, r.Ids), ct);
        if (cands.Count == 0) throw new InvalidOperationException("ไม่มีออเดอร์ที่จัดสรรแล้วและรอหยิบตามเงื่อนไขนี้");
        var plans = await PlanAsync(tenantId, r, cands, ct);
        var made = new List<WaveCreated>();
        foreach (var p in plans)
        {
            // One job = one transaction: the job, each order's pick task (SO Allocated -> Picking) and the tote.
            using var scope = new TransactionScope(TransactionScopeOption.Required,
                new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);
            var s = p.Strategy.Settings;
            var wave = await repo.CreateAsync(new WaveRow
            {
                WarehouseId = r.WarehouseId, Method = p.Method, Zone = p.Zone, Carrier = p.Carrier, StrategyId = p.Strategy.Id,
                StrategyCode = p.Strategy.Id is null ? null : p.Strategy.Code, ShortMode = Pick(s.Short, "supervisor", "auto", "pack"),
                PrintMode = Pick(s.Print, "batch", "order"), BreakByOrder = s.BreakOrder, Route = Pick(s.Route, "sequence", "snake", "zone"),
                AssignedTo = r.PickerId, Source = r.Source == "round" ? "round" : "manual", CreatedBy = userId == Guid.Empty ? null : userId,
            }, ct);
            var n = 0;
            foreach (var o in p.Orders)
            {
                var t = await _tasks.GenerateAsync(tenantId, o.Id, userId, ct);
                n++;
                var tote = p.Method == "single" || s.Tote == "none" ? null : "T" + n.ToString("00");
                await repo.AttachTaskAsync(t.PickTaskId, wave.Id, tote, ct);
            }
            scope.Complete();
            made.Add(new WaveCreated(wave.Id, wave.WaveNumber, n, p.Method, wave.StrategyCode));
            _logger.LogInformation("Pick job {Wave} ({Method}, {Strategy}) created with {Orders} orders", wave.WaveNumber, p.Method, p.Strategy.Code, n);
        }
        return made;
    }

    private static string Pick(string? v, params string[] allowed) => v is not null && allowed.Contains(v) ? v : allowed[0];

    public async Task<int> CancelAsync(Guid tenantId, Guid warehouseId, Guid waveId, string reason, Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("ระบุเหตุผลที่ยกเลิก");
        var repo = _waves.For(tenantId);
        var w = await repo.GetAsync(waveId, warehouseId, ct) ?? throw new InvalidOperationException("ไม่พบงานหยิบ");
        if (w.Status == "Cancelled") return 0;
        var tasks = await repo.GetTasksAsync(waveId, ct);
        if (tasks.Any(t => t.Status is "Picked" or "PartiallyPicked"))
            throw new InvalidOperationException("มีออเดอร์ในงานนี้หยิบเสร็จแล้ว ยกเลิกทั้งงานไม่ได้ ให้ยกเลิกเฉพาะใบที่ยังไม่หยิบจากหน้าออเดอร์");
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);
        var n = 0;
        foreach (var t in tasks.Where(t => t.Status is "Pending" or "InProgress"))
            if (await _tasks.CancelAsync(tenantId, t.Id, reason.Trim(), userId, ct)) n++;
        await repo.SetCancelledAsync(waveId, warehouseId, reason.Trim(), userId == Guid.Empty ? null : userId, ct);
        scope.Complete();
        return n;
    }

    public async Task<int> ConfirmAllAsync(Guid tenantId, Guid warehouseId, Guid waveId, Guid userId, CancellationToken ct = default)
    {
        var repo = _waves.For(tenantId);
        _ = await repo.GetAsync(waveId, warehouseId, ct) ?? throw new InvalidOperationException("ไม่พบงานหยิบ");
        var lines = await repo.GetLinesAsync(waveId, ct);
        var n = 0;
        foreach (var t in (await repo.GetTasksAsync(waveId, ct)).Where(t => t.Status is "Pending" or "InProgress"))
        {
            var req = new SubmitPickTaskRequest(t.Id, lines.Where(l => l.PickTaskId == t.Id)
                .Select(l => new PickedLineEntry(l.LineId, l.ExpectedQuantity, "Picked", null, null)).ToList());
            await _tasks.SubmitAsync(tenantId, req, userId, ct);
            n++;
        }
        return n;
    }

    public async Task<int> ReallocateShortAsync(Guid tenantId, Guid warehouseId, Guid waveId, Guid userId, CancellationToken ct = default)
    {
        var repo = _waves.For(tenantId);
        _ = await repo.GetAsync(waveId, warehouseId, ct) ?? throw new InvalidOperationException("ไม่พบงานหยิบ");
        var n = 0;
        foreach (var t in (await repo.GetTasksAsync(waveId, ct)).Where(t => t.Status == "PartiallyPicked" && t.SoStatus == "PartiallyPicked"))
        {
            var r = await _alloc.AllocateWithStrategyAsync(tenantId, t.SalesOrderId, null, userId, false, ct);
            if (r.ShortfallByLineId.Count > 0 && !r.SkippedNotFull) n++;
        }
        return n;
    }
}

// After a pick task is submitted short: if its job's strategy says "re-allocate automatically", allocate
// what is still missing right away (the order goes back to Allocated and shows up for a new pick job).
public sealed class PickShortHandler : IPickShortHandler
{
    private readonly IPickWaveRepositoryFactory _waves;
    private readonly IAllocationService _alloc;
    private readonly ILogger<PickShortHandler> _logger;

    public PickShortHandler(IPickWaveRepositoryFactory waves, IAllocationService alloc, ILogger<PickShortHandler> logger)
    {
        _waves = waves; _alloc = alloc; _logger = logger;
    }

    public async Task OnShortPickedAsync(Guid tenantId, Guid pickTaskId, Guid salesOrderId, Guid userId, CancellationToken ct = default)
    {
        var w = await _waves.For(tenantId).GetByTaskAsync(pickTaskId, ct);
        if (w is null || w.ShortMode != "auto") return;
        try { await _alloc.AllocateWithStrategyAsync(tenantId, salesOrderId, null, userId, false, ct); }
        catch (InvalidOperationException ex) { _logger.LogWarning(ex, "Auto re-allocation after short pick failed for SO {So}", salesOrderId); }
    }
}
