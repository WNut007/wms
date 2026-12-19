using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Allocation rounds (batch allocation run by the server, ALB-yyMM-nnnn) and the saved
// auto-round rules per warehouse / Storer. Tables: outbound.AllocationRules / AllocationRounds /
// AllocationRoundLines (migration 20261216_044). Every warehouse-scoped read filters by WarehouseId;
// the scheduler / worker reads (due rules, queued rounds) are tenant-wide by design.
public interface IAllocRoundRepository
{
    // rules
    Task<IReadOnlyList<AllocRuleRow>> ListRulesAsync(Guid warehouseId, string? search, CancellationToken ct = default);
    Task<AllocRuleRow?> GetRuleAsync(Guid id, Guid warehouseId, CancellationToken ct = default);
    Task<Guid> SaveRuleAsync(AllocRuleRow r, Guid? userId, CancellationToken ct = default);
    Task<bool> SetRuleEnabledAsync(Guid id, Guid warehouseId, bool enabled, DateTime? nextRunAt, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<AllocRuleRow>> GetDueRulesAsync(DateTime nowUtc, CancellationToken ct = default);
    Task SetRuleScheduleAsync(Guid id, DateTime? nextRunAt, DateTime? lastRunAt, CancellationToken ct = default);
    Task SetOwnerAutoAllocateAsync(Guid ownerId, bool autoAllocate, Guid? userId, CancellationToken ct = default);

    // rounds
    Task<AllocRoundRow> CreateRoundAsync(AllocRoundRow r, IReadOnlyList<AllocRoundLineRow> lines, CancellationToken ct = default);
    Task<PagedResult<AllocRoundRow>> ListRoundsAsync(Guid warehouseId, string? status, string? source, string? search, int page, int size, CancellationToken ct = default);
    Task<IReadOnlyList<SoStatusCount>> CountRoundsAsync(Guid warehouseId, CancellationToken ct = default);
    Task<AllocRoundRow?> GetRoundAsync(Guid id, Guid? warehouseId, CancellationToken ct = default);
    Task<IReadOnlyList<AllocRoundLineView>> GetRoundLinesAsync(Guid roundId, CancellationToken ct = default);
    Task<IReadOnlyList<AllocRoundRow>> GetRoundsOfRuleAsync(Guid ruleId, int top, CancellationToken ct = default);
    Task<bool> HasOpenRoundForRuleAsync(Guid ruleId, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetWarehousesWithQueuedRoundsAsync(CancellationToken ct = default);
    // Oldest queued round of the warehouse -> Running, unless one is running already. Null = nothing to do.
    Task<AllocRoundRow?> ClaimNextAsync(Guid warehouseId, CancellationToken ct = default);
    Task SetCurrentAsync(Guid roundId, string soNumber, CancellationToken ct = default);
    Task SetLineResultAsync(Guid roundId, int seq, string result, string? message, CancellationToken ct = default);
    Task<bool> IsStopRequestedAsync(Guid roundId, CancellationToken ct = default);
    Task FinishAsync(Guid roundId, string status, string? error, CancellationToken ct = default);
    // Running -> StopRequested; Queued -> Stopped at once. Returns the round status after the call.
    Task<string?> RequestStopAsync(Guid roundId, Guid warehouseId, Guid? userId, CancellationToken ct = default);
    // Rounds left Running by a server restart: back to Queued so the worker picks them up again.
    Task<int> RequeueStaleAsync(TimeSpan olderThan, CancellationToken ct = default);
}

public interface IAllocRoundRepositoryFactory
{
    IAllocRoundRepository For(Guid tenantId);
}

public sealed class AllocRoundRepositoryFactory : IAllocRoundRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public AllocRoundRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IAllocRoundRepository For(Guid tenantId) => new AllocRoundRepository(_cf.CreateConnection(tenantId));
}

public sealed class AllocRuleRow
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string? OwnerName { get; set; }
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "schedule";           // instant | schedule | manual
    public string? ScheduleType { get; set; }                // every | times | cutoff
    public int? EveryMinutes { get; set; }
    public TimeSpan? FromTime { get; set; }
    public TimeSpan? ToTime { get; set; }
    public string? Times { get; set; }                       // "09:00,11:30"
    public int? BeforeCutoffMinutes { get; set; }
    public string CriteriaJson { get; set; } = "{}";
    public string OrderBy { get; set; } = "fifo";
    public string FullMode { get; set; } = "config";
    public bool IsEnabled { get; set; } = true;
    public Guid? StrategyId { get; set; }                    // null = per order from strategy assignments
    public string? StrategyCode { get; set; }
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public int Version { get; set; }
    public string? LastNumber { get; set; }
    public string? LastStatus { get; set; }
    public int LastOk { get; set; }
    public int LastPart { get; set; }
    public int LastFail { get; set; }
    public DateTime? LastAt { get; set; }
}

public sealed class AllocRoundRow
{
    public Guid Id { get; set; }
    public string RoundNumber { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public string? WarehouseCode { get; set; }
    public Guid? RuleId { get; set; }
    public string? RuleName { get; set; }
    public string Source { get; set; } = "manual";
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string CriteriaJson { get; set; } = "{}";
    public string? CriteriaText { get; set; }
    public string OrderBy { get; set; } = "fifo";
    public string FullMode { get; set; } = "config";
    public Guid? StrategyId { get; set; }
    public string? StrategyCode { get; set; }
    public string Status { get; set; } = "Queued";
    public int Total { get; set; }
    public int Done { get; set; }
    public int OkCount { get; set; }
    public int PartCount { get; set; }
    public int FailCount { get; set; }
    public int SkipCount { get; set; }
    public string? CurrentSoNumber { get; set; }
    public bool StopRequested { get; set; }
    public string? Error { get; set; }
    public Guid? RequestedBy { get; set; }
    public string? RequestedByName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed record AllocRoundLineRow(int Seq, Guid SalesOrderId, string SoNumber, decimal Need, bool FullOnly);

public sealed class AllocRoundLineView
{
    public int Seq { get; set; }
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public decimal Need { get; set; }
    public bool FullOnly { get; set; }
    public string Result { get; set; } = "queued";
    public string? Message { get; set; }
    public DateTime? DoneAt { get; set; }
    public string? CustomerName { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string? SoStatus { get; set; }
}

internal sealed class AllocRoundRepository : IAllocRoundRepository
{
    private readonly IDbConnection _db;
    public AllocRoundRepository(IDbConnection db) => _db = db;

    private const string RuleSelect = @"
        SELECT r.Id, r.WarehouseId, r.OwnerId, o.Code AS OwnerCode, o.Name AS OwnerName, r.Name, r.Mode, r.ScheduleType,
               r.EveryMinutes, r.FromTime, r.ToTime, r.Times, r.BeforeCutoffMinutes, r.CriteriaJson, r.OrderBy, r.FullMode,
               r.IsEnabled, r.NextRunAt, r.LastRunAt, r.Version, r.StrategyId, st.Code AS StrategyCode,
               lr.RoundNumber AS LastNumber, lr.Status AS LastStatus, ISNULL(lr.OkCount, 0) AS LastOk, ISNULL(lr.PartCount, 0) AS LastPart,
               ISNULL(lr.FailCount, 0) AS LastFail, lr.CreatedAt AS LastAt
        FROM outbound.AllocationRules r
        LEFT JOIN master.Owners o ON o.Id = r.OwnerId
        LEFT JOIN outbound.Strategies st ON st.Id = r.StrategyId
        OUTER APPLY (SELECT TOP 1 x.RoundNumber, x.Status, x.OkCount, x.PartCount, x.FailCount, x.CreatedAt
                     FROM outbound.AllocationRounds x WHERE x.RuleId = r.Id ORDER BY x.CreatedAt DESC) lr";

    public async Task<IReadOnlyList<AllocRuleRow>> ListRulesAsync(Guid warehouseId, string? search, CancellationToken ct = default)
    {
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        return (await _db.QueryAsync<AllocRuleRow>(new CommandDefinition(RuleSelect + @"
            WHERE r.WarehouseId = @warehouseId AND (@q IS NULL OR r.Name LIKE @like OR o.Code LIKE @like OR o.Name LIKE @like)
            ORDER BY r.IsEnabled DESC, r.Name", new { warehouseId, q, like = $"%{q}%" }, cancellationToken: ct))).AsList();
    }

    public Task<AllocRuleRow?> GetRuleAsync(Guid id, Guid warehouseId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<AllocRuleRow?>(new CommandDefinition(RuleSelect + " WHERE r.Id = @id AND r.WarehouseId = @warehouseId",
            new { id, warehouseId }, cancellationToken: ct));

    public async Task<Guid> SaveRuleAsync(AllocRuleRow r, Guid? userId, CancellationToken ct = default)
    {
        var args = new
        {
            r.Id, r.WarehouseId, r.OwnerId, r.Name, r.Mode, r.ScheduleType, r.EveryMinutes, r.FromTime, r.ToTime, r.Times,
            r.BeforeCutoffMinutes, r.CriteriaJson, r.OrderBy, r.FullMode, r.IsEnabled, r.NextRunAt, r.Version, userId, r.StrategyId,
        };
        if (r.Id == Guid.Empty)
        {
            // Id made here: the table has an audit trigger, so INSERT ... OUTPUT (without INTO) is not allowed.
            var newId = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT outbound.AllocationRules (Id, WarehouseId, OwnerId, Name, Mode, ScheduleType, EveryMinutes, FromTime, ToTime, Times,
                    BeforeCutoffMinutes, CriteriaJson, OrderBy, FullMode, IsEnabled, NextRunAt, CreatedBy, StrategyId)
                VALUES (@newId, @WarehouseId, @OwnerId, @Name, @Mode, @ScheduleType, @EveryMinutes, @FromTime, @ToTime, @Times,
                    @BeforeCutoffMinutes, @CriteriaJson, @OrderBy, @FullMode, @IsEnabled, @NextRunAt, @userId, @StrategyId);",
                new { newId, r.WarehouseId, r.OwnerId, r.Name, r.Mode, r.ScheduleType, r.EveryMinutes, r.FromTime, r.ToTime, r.Times,
                    r.BeforeCutoffMinutes, r.CriteriaJson, r.OrderBy, r.FullMode, r.IsEnabled, r.NextRunAt, userId, r.StrategyId }, cancellationToken: ct));
            return newId;
        }
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE outbound.AllocationRules SET OwnerId = @OwnerId, Name = @Name, Mode = @Mode, ScheduleType = @ScheduleType,
                EveryMinutes = @EveryMinutes, FromTime = @FromTime, ToTime = @ToTime, Times = @Times, BeforeCutoffMinutes = @BeforeCutoffMinutes,
                CriteriaJson = @CriteriaJson, OrderBy = @OrderBy, FullMode = @FullMode, IsEnabled = @IsEnabled, NextRunAt = @NextRunAt,
                StrategyId = @StrategyId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @Id AND WarehouseId = @WarehouseId AND Version = @Version", args, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("รอบนี้ถูกแก้ไขโดยคนอื่นแล้ว โหลดใหม่แล้วลองอีกครั้ง");
        return r.Id;
    }

    public async Task<bool> SetRuleEnabledAsync(Guid id, Guid warehouseId, bool enabled, DateTime? nextRunAt, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE outbound.AllocationRules SET IsEnabled = @enabled, NextRunAt = @nextRunAt,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND WarehouseId = @warehouseId", new { id, warehouseId, enabled, nextRunAt, userId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<AllocRuleRow>> GetDueRulesAsync(DateTime nowUtc, CancellationToken ct = default) =>
        (await _db.QueryAsync<AllocRuleRow>(new CommandDefinition(RuleSelect + @"
            WHERE r.IsEnabled = 1 AND r.Mode = 'schedule' AND r.NextRunAt IS NOT NULL AND r.NextRunAt <= @nowUtc
            ORDER BY r.NextRunAt", new { nowUtc }, cancellationToken: ct))).AsList();

    public Task SetRuleScheduleAsync(Guid id, DateTime? nextRunAt, DateTime? lastRunAt, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE outbound.AllocationRules SET NextRunAt = @nextRunAt, LastRunAt = COALESCE(@lastRunAt, LastRunAt) WHERE Id = @id",
            new { id, nextRunAt, lastRunAt }, cancellationToken: ct));

    public Task SetOwnerAutoAllocateAsync(Guid ownerId, bool autoAllocate, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            MERGE oms.OwnerSettings WITH (HOLDLOCK) AS t
            USING (SELECT @ownerId AS OwnerId) AS src ON t.OwnerId = src.OwnerId
            WHEN MATCHED AND t.AutoAllocate <> @autoAllocate THEN UPDATE SET AutoAllocate = @autoAllocate,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = t.Version + 1
            WHEN NOT MATCHED THEN INSERT (OwnerId, AutoAllocate, CreatedBy) VALUES (@ownerId, @autoAllocate, @userId);",
            new { ownerId, autoAllocate, userId }, cancellationToken: ct));

    private const string RoundSelect = @"
        SELECT a.Id, a.RoundNumber, a.WarehouseId, w.Code AS WarehouseCode, a.RuleId, r.Name AS RuleName, a.Source, a.OwnerId, o.Code AS OwnerCode,
               a.CriteriaJson, a.CriteriaText, a.OrderBy, a.FullMode, a.Status, a.Total, a.Done, a.OkCount, a.PartCount, a.FailCount, a.SkipCount,
               a.CurrentSoNumber, a.StopRequested, a.Error, a.RequestedBy, COALESCE(u.FullName, u.Email) AS RequestedByName,
               a.CreatedAt, a.StartedAt, a.FinishedAt, a.StrategyId, st.Code AS StrategyCode
        FROM outbound.AllocationRounds a
        LEFT JOIN outbound.Strategies st ON st.Id = a.StrategyId
        JOIN master.Warehouses w ON w.Id = a.WarehouseId
        LEFT JOIN outbound.AllocationRules r ON r.Id = a.RuleId
        LEFT JOIN master.Owners o ON o.Id = a.OwnerId
        LEFT JOIN security.Users u ON u.Id = a.RequestedBy";

    public async Task<AllocRoundRow> CreateRoundAsync(AllocRoundRow r, IReadOnlyList<AllocRoundLineRow> lines, CancellationToken ct = default)
    {
        var wasClosed = _db.State != ConnectionState.Open;
        if (wasClosed) _db.Open();
        try
        {
            using var tx = _db.BeginTransaction();
            // ALB-yyMM-nnnn, numbered per month (Thai time); UPDLOCK keeps two creators from taking the same number.
            var prefix = "ALB-" + DateTime.UtcNow.AddHours(7).ToString("yyMM") + "-";
            var last = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
                SELECT TOP 1 RoundNumber FROM outbound.AllocationRounds WITH (UPDLOCK, HOLDLOCK)
                WHERE RoundNumber LIKE @p ORDER BY RoundNumber DESC", new { p = prefix + "%" }, tx, cancellationToken: ct));
            var next = last is not null && int.TryParse(last[prefix.Length..], out var n) ? n + 1 : 1;
            r.RoundNumber = prefix + next.ToString("D4");
            r.Total = lines.Count;
            r.Id = await _db.ExecuteScalarAsync<Guid>(new CommandDefinition(@"
                INSERT outbound.AllocationRounds (RoundNumber, WarehouseId, RuleId, Source, OwnerId, CriteriaJson, CriteriaText, OrderBy, FullMode,
                    Status, Total, RequestedBy, StrategyId)
                OUTPUT inserted.Id
                VALUES (@RoundNumber, @WarehouseId, @RuleId, @Source, @OwnerId, @CriteriaJson, @CriteriaText, @OrderBy, @FullMode,
                    @Status, @Total, @RequestedBy, @StrategyId);", r, tx, cancellationToken: ct));
            if (lines.Count > 0)
                await _db.ExecuteAsync(new CommandDefinition(@"
                    INSERT outbound.AllocationRoundLines (RoundId, Seq, SalesOrderId, SoNumber, Need, FullOnly) VALUES (@roundId, @Seq, @SalesOrderId, @SoNumber, @Need, @FullOnly)",
                    lines.Select(l => new { roundId = r.Id, l.Seq, l.SalesOrderId, l.SoNumber, l.Need, l.FullOnly }), tx, cancellationToken: ct));
            tx.Commit();
            return r;
        }
        finally { if (wasClosed) _db.Close(); }
    }

    private static readonly Dictionary<string, string[]> StatusSets = new()
    {
        ["live"] = new[] { "Queued", "Running" },
        ["Done"] = new[] { "Done" },
        ["Stopped"] = new[] { "Stopped" },
        ["Failed"] = new[] { "Failed" },
        ["Running"] = new[] { "Running" },
        ["Queued"] = new[] { "Queued" },
    };

    public async Task<PagedResult<AllocRoundRow>> ListRoundsAsync(Guid warehouseId, string? status, string? source, string? search, int page, int size,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        size = Math.Clamp(size, 1, 200);
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var sts = status is not null && StatusSets.TryGetValue(status, out var s) ? s : null;
        var where = @" WHERE a.WarehouseId = @warehouseId
            AND (@src IS NULL OR a.Source = @src)
            AND (@q IS NULL OR a.RoundNumber LIKE @like OR r.Name LIKE @like
                 OR EXISTS (SELECT 1 FROM outbound.AllocationRoundLines l WHERE l.RoundId = a.Id AND l.SoNumber LIKE @like))"
            + (sts is null ? "" : " AND a.Status IN @sts");
        var args = new { warehouseId, src = source is "manual" or "rule" ? source : null, q, like = $"%{q}%", sts, skip = (page - 1) * size, take = size };
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) FROM outbound.AllocationRounds a LEFT JOIN outbound.AllocationRules r ON r.Id = a.RuleId {where};
            {RoundSelect} {where}
            ORDER BY CASE a.Status WHEN 'Running' THEN 0 WHEN 'Queued' THEN 1 ELSE 2 END, a.CreatedAt DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<AllocRoundRow>()).AsList();
        return new PagedResult<AllocRoundRow> { Items = items, Total = total, Page = page, PageSize = size, TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)) };
    }

    // KPI strip counts: today's rounds (Thai day) by status.
    public async Task<IReadOnlyList<SoStatusCount>> CountRoundsAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<SoStatusCount>(new CommandDefinition(@"
            SELECT Status, COUNT(*) AS Count FROM outbound.AllocationRounds
            WHERE WarehouseId = @warehouseId
              AND (Status IN ('Queued','Running') OR CreatedAt >= DATEADD(HOUR, -7, CAST(CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE) AS DATETIME2)))
            GROUP BY Status", new { warehouseId }, cancellationToken: ct))).AsList();

    public Task<AllocRoundRow?> GetRoundAsync(Guid id, Guid? warehouseId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<AllocRoundRow?>(new CommandDefinition(RoundSelect + " WHERE a.Id = @id AND (@warehouseId IS NULL OR a.WarehouseId = @warehouseId)",
            new { id, warehouseId }, cancellationToken: ct));

    public async Task<IReadOnlyList<AllocRoundLineView>> GetRoundLinesAsync(Guid roundId, CancellationToken ct = default) =>
        (await _db.QueryAsync<AllocRoundLineView>(new CommandDefinition(@"
            SELECT l.Seq, l.SalesOrderId, l.SoNumber, l.Need, l.FullOnly, l.Result, l.Message, l.DoneAt,
                   c.Name AS CustomerName, so.ShipByDeadline, so.Status AS SoStatus, x.ChannelCode, x.ChannelName
            FROM outbound.AllocationRoundLines l
            JOIN outbound.SalesOrders so ON so.Id = l.SalesOrderId
            LEFT JOIN master.Customers c ON c.Id = so.CustomerId
            OUTER APPLY (SELECT TOP 1 ch.Code AS ChannelCode, ch.Name AS ChannelName
                         FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                         LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId WHERE fo.SalesOrderId = so.Id) x
            WHERE l.RoundId = @roundId ORDER BY l.Seq", new { roundId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<AllocRoundRow>> GetRoundsOfRuleAsync(Guid ruleId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<AllocRoundRow>(new CommandDefinition($"SELECT TOP (@top) * FROM ({RoundSelect} WHERE a.RuleId = @ruleId) z ORDER BY z.CreatedAt DESC",
            new { ruleId, top }, cancellationToken: ct))).AsList();

    public async Task<bool> HasOpenRoundForRuleAsync(Guid ruleId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM outbound.AllocationRounds WHERE RuleId = @ruleId AND Status IN ('Queued','Running')",
            new { ruleId }, cancellationToken: ct)) > 0;

    public async Task<IReadOnlyList<Guid>> GetWarehousesWithQueuedRoundsAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<Guid>(new CommandDefinition(
            "SELECT DISTINCT WarehouseId FROM outbound.AllocationRounds WHERE Status = 'Queued'", cancellationToken: ct))).AsList();

    public async Task<AllocRoundRow?> ClaimNextAsync(Guid warehouseId, CancellationToken ct = default)
    {
        try
        {
            var id = await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(@"
                UPDATE a SET Status = 'Running', StartedAt = ISNULL(a.StartedAt, SYSUTCDATETIME())
                OUTPUT inserted.Id
                FROM outbound.AllocationRounds a
                WHERE a.Id = (SELECT TOP 1 q.Id FROM outbound.AllocationRounds q WITH (UPDLOCK, READPAST)
                              WHERE q.WarehouseId = @warehouseId AND q.Status = 'Queued' ORDER BY q.CreatedAt)
                  AND NOT EXISTS (SELECT 1 FROM outbound.AllocationRounds r WHERE r.WarehouseId = @warehouseId AND r.Status = 'Running');",
                new { warehouseId }, cancellationToken: ct));
            return id is null ? null : await GetRoundAsync(id.Value, null, ct);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            return null; // another worker started a round for this warehouse at the same moment
        }
    }

    public Task SetCurrentAsync(Guid roundId, string soNumber, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition("UPDATE outbound.AllocationRounds SET CurrentSoNumber = @soNumber WHERE Id = @roundId",
            new { roundId, soNumber }, cancellationToken: ct));

    public Task SetLineResultAsync(Guid roundId, int seq, string result, string? message, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE outbound.AllocationRoundLines SET Result = @result, Message = LEFT(@message, 300), DoneAt = SYSUTCDATETIME()
            WHERE RoundId = @roundId AND Seq = @seq AND Result = 'queued';
            IF @@ROWCOUNT = 1
                UPDATE outbound.AllocationRounds SET Done = Done + 1,
                    OkCount = OkCount + CASE @result WHEN 'ok' THEN 1 ELSE 0 END,
                    PartCount = PartCount + CASE @result WHEN 'part' THEN 1 ELSE 0 END,
                    FailCount = FailCount + CASE @result WHEN 'fail' THEN 1 ELSE 0 END,
                    SkipCount = SkipCount + CASE @result WHEN 'skip' THEN 1 ELSE 0 END
                WHERE Id = @roundId;", new { roundId, seq, result, message }, cancellationToken: ct));

    public async Task<bool> IsStopRequestedAsync(Guid roundId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT StopRequested FROM outbound.AllocationRounds WHERE Id = @roundId",
            new { roundId }, cancellationToken: ct));

    public Task FinishAsync(Guid roundId, string status, string? error, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE outbound.AllocationRounds SET Status = @status, Error = LEFT(@error, 1000), FinishedAt = SYSUTCDATETIME(), CurrentSoNumber = NULL
            WHERE Id = @roundId AND Status IN ('Queued','Running')", new { roundId, status, error }, cancellationToken: ct));

    public Task<string?> RequestStopAsync(Guid roundId, Guid warehouseId, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            UPDATE outbound.AllocationRounds
            SET StopRequested = 1, StoppedBy = @userId,
                Status = CASE WHEN Status = 'Queued' THEN 'Stopped' ELSE Status END,
                FinishedAt = CASE WHEN Status = 'Queued' THEN SYSUTCDATETIME() ELSE FinishedAt END
            OUTPUT inserted.Status
            WHERE Id = @roundId AND WarehouseId = @warehouseId AND Status IN ('Queued','Running');",
            new { roundId, warehouseId, userId }, cancellationToken: ct));

    public Task<int> RequeueStaleAsync(TimeSpan olderThan, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE a SET Status = 'Queued'
            FROM outbound.AllocationRounds a
            WHERE a.Status = 'Running' AND NOT EXISTS (SELECT 1 FROM outbound.AllocationRoundLines l
                    WHERE l.RoundId = a.Id AND l.DoneAt > DATEADD(SECOND, -@sec, SYSUTCDATETIME()))
              AND a.StartedAt < DATEADD(SECOND, -@sec, SYSUTCDATETIME())",
            new { sec = (int)olderThan.TotalSeconds }, cancellationToken: ct));
}
