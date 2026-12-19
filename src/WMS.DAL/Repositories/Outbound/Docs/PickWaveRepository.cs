using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Pick jobs (outbound.PickWaves, migration 20261216_045): one order or many orders picked in one walk.
// Each order keeps its own pick task (outbound.PickTasks, WaveId + Tote); the job status is derived from
// its tasks. Every read filters by WarehouseId.
public interface IPickWaveRepository
{
    Task<IReadOnlyList<WaveCandidate>> GetCandidatesAsync(WaveCandidateFilter f, CancellationToken ct = default);
    Task<WaveRow> CreateAsync(WaveRow w, CancellationToken ct = default);
    Task AttachTaskAsync(Guid pickTaskId, Guid waveId, string? tote, CancellationToken ct = default);
    Task<PagedResult<WaveRow>> ListAsync(WaveListFilter f, CancellationToken ct = default);
    Task<IReadOnlyList<SoStatusCount>> CountAsync(Guid warehouseId, CancellationToken ct = default);
    // One pass: page + total for the filter, and per-state counts for the whole warehouse (tab badges).
    Task<(PagedResult<WaveRow> Page, IReadOnlyList<SoStatusCount> Counts)> ListWithCountsAsync(WaveListFilter f, CancellationToken ct = default);
    Task<WaveRow?> GetAsync(Guid id, Guid warehouseId, CancellationToken ct = default);
    Task<WaveRow?> GetByTaskAsync(Guid pickTaskId, CancellationToken ct = default);
    Task<IReadOnlyList<WaveTaskRow>> GetTasksAsync(Guid waveId, CancellationToken ct = default);
    Task<IReadOnlyList<WaveLineRow>> GetLinesAsync(Guid waveId, CancellationToken ct = default);
    Task<int> AssignAsync(IReadOnlyCollection<Guid> waveIds, Guid warehouseId, Guid? pickerId, CancellationToken ct = default);
    Task<bool> SetCancelledAsync(Guid waveId, Guid warehouseId, string reason, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<PickerItem>> GetPickersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetZonesAsync(Guid warehouseId, CancellationToken ct = default);
}

public interface IPickWaveRepositoryFactory { IPickWaveRepository For(Guid tenantId); }

public sealed class PickWaveRepositoryFactory : IPickWaveRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public PickWaveRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IPickWaveRepository For(Guid tenantId) => new PickWaveRepository(_cf.CreateConnection(tenantId));
}

public sealed record WaveCandidateFilter(Guid WarehouseId, string? Channel, string? Carrier, DateTime? ShipByUntil, string? Kind,
    IReadOnlyCollection<Guid>? Ids, int Take = 1000);

// An allocated order that has no pick task yet.
public sealed class WaveCandidate
{
    public Guid Id { get; set; }
    public string SoNumber { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public Guid? ChannelId { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public string? Carrier { get; set; }
    public string? CustomerName { get; set; }
    public DateTime? ShipBy { get; set; }
    public int Lines { get; set; }       // pick points (allocations)
    public decimal Qty { get; set; }
    public string? Zones { get; set; }   // distinct zone codes, comma separated, sorted
}

public sealed class WaveRow
{
    public Guid Id { get; set; }
    public string WaveNumber { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public string Method { get; set; } = "batch";
    public string? Zone { get; set; }
    public string? Carrier { get; set; }
    public Guid? StrategyId { get; set; }
    public string? StrategyCode { get; set; }
    public string? StrategyName { get; set; }
    public string ShortMode { get; set; } = "supervisor";
    public string PrintMode { get; set; } = "batch";
    public bool BreakByOrder { get; set; }
    public string Route { get; set; } = "sequence";
    public Guid? AssignedTo { get; set; }
    public string? AssignedName { get; set; }
    public string Status { get; set; } = "Open";        // stored: Open | Cancelled
    public string State { get; set; } = "Pending";      // derived: Pending | InProgress | PartiallyPicked | Picked | Cancelled
    public string Source { get; set; } = "manual";
    public DateTime CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime? AssignedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    public int Orders { get; set; }
    public int Lines { get; set; }
    public int Locs { get; set; }
    public decimal Qty { get; set; }
    public decimal Picked { get; set; }
    public int ShortLines { get; set; }
    public string? Zones { get; set; }
    public string? Channels { get; set; }   // code|name;code|name
    public string? Carriers { get; set; }
    public DateTime? ShipBy { get; set; }
    public string? FirstSo { get; set; }
    public string? Customer { get; set; }
}

public sealed record WaveListFilter(Guid WarehouseId, string? Tab, string? Search, string? Method, string? Picker, string? Zone,
    string? Sort, int Page, int Size);

public sealed class WaveTaskRow
{
    public Guid Id { get; set; }
    public string PickNumber { get; set; } = "";
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Tote { get; set; }
    public string? SoStatus { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public string? Customer { get; set; }
    public string? Carrier { get; set; }
    public DateTime? ShipBy { get; set; }
    public int Lines { get; set; }
    public decimal Qty { get; set; }
    public decimal Picked { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CompletedByName { get; set; }
}

public sealed class WaveLineRow
{
    public Guid LineId { get; set; }
    public Guid PickTaskId { get; set; }
    public int LineNumber { get; set; }
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public string? Tote { get; set; }
    public Guid LocationId { get; set; }
    public string LocationCode { get; set; } = "";
    public int? PickSequence { get; set; }
    public string? Aisle { get; set; }
    public int? Bay { get; set; }
    public int? Level { get; set; }
    public string? ZoneCode { get; set; }
    public Guid ProductId { get; set; }
    public Guid? OwnerId { get; set; }                // Storer of the product (per-Storer print form)
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string? ProductNameEn { get; set; }
    public string DocLanguage { get; set; } = "th";   // Storer setting oms.OwnerSettings.DocLanguage
    public string? UomCode { get; set; }
    public Guid? LotId { get; set; }
    public string? LotNumber { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public decimal ExpectedQuantity { get; set; }
    public decimal? PickedQuantity { get; set; }
    public string LineStatus { get; set; } = "Pending";
    public string? ShortPickReason { get; set; }
}

public sealed class PickerItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

internal sealed class PickWaveRepository : IPickWaveRepository
{
    private readonly IDbConnection _db;
    public PickWaveRepository(IDbConnection db) => _db = db;

    // Allocated SOs of the warehouse with no Pending/InProgress pick task. Seeks IX_SalesOrders (WarehouseId, Status);
    // allocations via SalesOrderLines -> OrderAllocations (Active) -> Stock -> Locations -> Zones by key.
    public async Task<IReadOnlyList<WaveCandidate>> GetCandidatesAsync(WaveCandidateFilter f, CancellationToken ct = default) =>
        (await _db.QueryAsync<WaveCandidate>(new CommandDefinition(@"
SELECT TOP (@take) so.Id, so.SoNumber, x.OwnerId, x.ChannelId, x.ChannelCode, x.ChannelName, x.Carrier, c.Name AS CustomerName,
       COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) AS ShipBy, al.Lines, al.Qty, al.Zones
FROM outbound.SalesOrders so
LEFT JOIN master.Customers c ON c.Id = so.CustomerId
OUTER APPLY (SELECT TOP 1 COALESCE(fo.OwnerId, (SELECT TOP 1 l.OwnerId FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = so.Id)) AS OwnerId,
                    co.ChannelId, ch.Code AS ChannelCode, ch.Name AS ChannelName, COALESCE(fo.CarrierName, co.PlatformCarrierName) AS Carrier
             FROM (SELECT 1 AS one) d
             LEFT JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = so.Id
             LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
             LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
             ORDER BY fo.CreatedAt DESC) x
CROSS APPLY (SELECT COUNT(*) AS Lines, SUM(oa.AllocatedQuantity) AS Qty,
                    (SELECT STRING_AGG(z2.Code, ',') WITHIN GROUP (ORDER BY z2.Code) FROM (
                        SELECT DISTINCT z.Code FROM outbound.SalesOrderLines l3
                        JOIN outbound.OrderAllocations oa3 ON oa3.SalesOrderLineId = l3.Id AND oa3.Status = 'Active'
                        JOIN inventory.Stock s3 ON s3.Id = oa3.StockId JOIN master.Locations lc ON lc.Id = s3.LocationId
                        JOIN master.Zones z ON z.Id = lc.ZoneId WHERE l3.SalesOrderId = so.Id) z2) AS Zones
             FROM outbound.SalesOrderLines l JOIN outbound.OrderAllocations oa ON oa.SalesOrderLineId = l.Id AND oa.Status = 'Active'
             WHERE l.SalesOrderId = so.Id) al
WHERE so.WarehouseId = @wh AND so.Status = 'Allocated' AND al.Lines > 0
  AND NOT EXISTS (SELECT 1 FROM outbound.PickTasks t WHERE t.SalesOrderId = so.Id AND t.Status IN ('Pending','InProgress'))
  AND (@channel IS NULL OR x.ChannelCode = @channel)
  AND (@carrier IS NULL OR x.Carrier = @carrier)
  AND (@until IS NULL OR COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) <= @until)
  AND (@kind IS NULL OR (@kind = 'single' AND al.Lines = 1 AND al.Qty = 1) OR (@kind = 'multi' AND (al.Lines > 1 OR al.Qty > 1)))
  AND (@hasIds = 0 OR so.Id IN @ids)
ORDER BY COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2), '9999-12-31'), so.OrderDate, so.SoNumber;",
            new
            {
                take = f.Take, wh = f.WarehouseId, channel = Nz(f.Channel), carrier = Nz(f.Carrier), until = f.ShipByUntil, kind = Nz(f.Kind),
                hasIds = f.Ids is { Count: > 0 } ? 1 : 0, ids = f.Ids is { Count: > 0 } ? f.Ids : new[] { Guid.Empty },
            }, cancellationToken: ct))).AsList();

    public async Task<WaveRow> CreateAsync(WaveRow w, CancellationToken ct = default)
    {
        // PK-yyMM-nnnn per month (Thai time); UPDLOCK keeps two creators off the same number. Audited table -> Id made here.
        var prefix = "PK-" + DateTime.UtcNow.AddHours(7).ToString("yyMM") + "-";
        if (w.Id == Guid.Empty) w.Id = Guid.NewGuid();
        var ambient = Transaction.Current is not null;
        if (!ambient && _db.State != ConnectionState.Open) _db.Open();
        using var tx = ambient ? null : _db.BeginTransaction();
        var last = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
SELECT TOP 1 WaveNumber FROM outbound.PickWaves WITH (UPDLOCK, HOLDLOCK) WHERE WaveNumber LIKE @p ORDER BY WaveNumber DESC",
            new { p = prefix + "%" }, tx, cancellationToken: ct));
        var next = last is not null && int.TryParse(last[prefix.Length..], out var n) ? n + 1 : 1;
        w.WaveNumber = prefix + next.ToString("D4");
        await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO outbound.PickWaves (Id, WaveNumber, WarehouseId, Method, Zone, Carrier, StrategyId, StrategyCode, ShortMode, PrintMode,
    BreakByOrder, Route, AssignedTo, AssignedAt, Source, CreatedBy)
VALUES (@Id, @WaveNumber, @WarehouseId, @Method, @Zone, @Carrier, @StrategyId, @StrategyCode, @ShortMode, @PrintMode,
    @BreakByOrder, @Route, @AssignedTo, CASE WHEN @AssignedTo IS NULL THEN NULL ELSE SYSUTCDATETIME() END, @Source, @CreatedBy);", w, tx, cancellationToken: ct));
        tx?.Commit();
        return w;
    }

    public Task AttachTaskAsync(Guid pickTaskId, Guid waveId, string? tote, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            "UPDATE outbound.PickTasks SET WaveId = @waveId, Tote = @tote, UpdatedAt = SYSUTCDATETIME() WHERE Id = @pickTaskId",
            new { pickTaskId, waveId, tote }, cancellationToken: ct));

    // Per job aggregates from its tasks; seeks IX_PickWaves_Wh_Created then IX_PickTasks_Wave.
    private const string WaveSelect = @"
SELECT w.Id, w.WaveNumber, w.WarehouseId, w.Method, w.Zone, w.Carrier, w.StrategyId, COALESCE(st.Code, w.StrategyCode) AS StrategyCode, st.Name AS StrategyName,
       w.ShortMode, w.PrintMode, w.BreakByOrder, w.Route, w.AssignedTo, COALESCE(pu.FullName, pu.Email) AS AssignedName, w.Status, w.Source,
       w.CreatedAt, w.CreatedBy, COALESCE(cu.FullName, cu.Email) AS CreatedByName, w.AssignedAt, w.CancelledAt, w.CancelReason,
       CASE WHEN w.Status = 'Cancelled' THEN 'Cancelled'
            WHEN agg.Active = 0 AND agg.Tasks > 0 THEN CASE WHEN agg.Partial > 0 THEN 'PartiallyPicked' ELSE 'Picked' END
            WHEN agg.Started > 0 OR agg.Done > 0 THEN 'InProgress' ELSE 'Pending' END AS State,
       agg.StartedAt, CASE WHEN agg.Active = 0 THEN agg.FinishedAt END AS FinishedAt,
       agg.Tasks AS Orders, ln.Lines, ln.Locs, ln.Qty, ln.Picked, ln.ShortLines, ln.Zones,
       agg.Channels, agg.Carriers, agg.ShipBy, agg.FirstSo, agg.Customer
FROM outbound.PickWaves w
LEFT JOIN outbound.Strategies st ON st.Id = w.StrategyId
LEFT JOIN security.Users pu ON pu.Id = w.AssignedTo
LEFT JOIN security.Users cu ON cu.Id = w.CreatedBy
OUTER APPLY (
    SELECT COUNT(*) AS Tasks,
           SUM(CASE WHEN t.Status IN ('Pending','InProgress') THEN 1 ELSE 0 END) AS Active,
           SUM(CASE WHEN t.Status = 'InProgress' THEN 1 ELSE 0 END) AS Started,
           SUM(CASE WHEN t.Status IN ('Picked','PartiallyPicked') THEN 1 ELSE 0 END) AS Done,
           SUM(CASE WHEN t.Status = 'PartiallyPicked' THEN 1 ELSE 0 END) AS Partial,
           MIN(t.StartedAt) AS StartedAt, MAX(t.CompletedAt) AS FinishedAt,
           MIN(COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2))) AS ShipBy,
           MIN(so.SoNumber) AS FirstSo, MIN(c.Name) AS Customer,
           (SELECT STRING_AGG(v.x, ';') FROM (SELECT DISTINCT ch.Code + '|' + ch.Name AS x FROM outbound.PickTasks t2
                JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = t2.SalesOrderId JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                JOIN master.Channels ch ON ch.Id = co.ChannelId WHERE t2.WaveId = w.Id AND t2.Status <> 'Cancelled') v) AS Channels,
           (SELECT STRING_AGG(v.x, ';') FROM (SELECT DISTINCT COALESCE(fo.CarrierName, co.PlatformCarrierName) AS x FROM outbound.PickTasks t2
                JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = t2.SalesOrderId JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                WHERE t2.WaveId = w.Id AND t2.Status <> 'Cancelled' AND COALESCE(fo.CarrierName, co.PlatformCarrierName) IS NOT NULL) v) AS Carriers
    FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId LEFT JOIN master.Customers c ON c.Id = so.CustomerId
    WHERE t.WaveId = w.Id AND (t.Status <> 'Cancelled' OR w.Status = 'Cancelled')) agg
OUTER APPLY (
    SELECT COUNT(*) AS Lines, COUNT(DISTINCT pl.LocationId) AS Locs, ISNULL(SUM(pl.ExpectedQuantity), 0) AS Qty,
           ISNULL(SUM(ISNULL(pl.PickedQuantity, 0)), 0) AS Picked,
           SUM(CASE WHEN pl.LineStatus = 'Skipped' OR (pl.LineStatus = 'Picked' AND pl.PickedQuantity < pl.ExpectedQuantity) THEN 1 ELSE 0 END) AS ShortLines,
           (SELECT STRING_AGG(z2.Code, ',') WITHIN GROUP (ORDER BY z2.Code) FROM (SELECT DISTINCT z.Code FROM outbound.PickTasks t3
                JOIN outbound.PickTaskLines l3 ON l3.PickTaskId = t3.Id JOIN master.Locations lc ON lc.Id = l3.LocationId
                JOIN master.Zones z ON z.Id = lc.ZoneId WHERE t3.WaveId = w.Id) z2) AS Zones
    FROM outbound.PickTasks t JOIN outbound.PickTaskLines pl ON pl.PickTaskId = t.Id
    WHERE t.WaveId = w.Id AND (t.Status <> 'Cancelled' OR w.Status = 'Cancelled')) ln";

    private static readonly Dictionary<string, string[]> Tabs = new()
    {
        ["open"] = new[] { "Pending", "InProgress", "PartiallyPicked" }, ["wait"] = new[] { "Pending" }, ["run"] = new[] { "InProgress" },
        ["short"] = new[] { "PartiallyPicked" }, ["done"] = new[] { "Picked" }, ["cancel"] = new[] { "Cancelled" },
    };

    // Lean job state from task statuses only (IX_PickTasks_Wave covers WaveId + Status). Filtering, counting and
    // paging run on this; the heavy WaveSelect aggregates run for the page's rows only. A year of jobs (20k jobs,
    // 200k tasks) went from ~9 s to well under a second per list call.
    private const string LeanState = @"
SELECT w.Id, w.CreatedAt, w.WaveNumber, w.Method, w.AssignedTo, w.Status AS WStatus,
       CASE WHEN w.Status = 'Cancelled' THEN 'Cancelled'
            WHEN a.Active = 0 AND a.Tasks > 0 THEN CASE WHEN a.Partial > 0 THEN 'PartiallyPicked' ELSE 'Picked' END
            WHEN a.Started > 0 OR a.Done > 0 THEN 'InProgress' ELSE 'Pending' END AS State
FROM outbound.PickWaves w
OUTER APPLY (
    SELECT COUNT(*) AS Tasks,
           SUM(CASE WHEN t.Status IN ('Pending','InProgress') THEN 1 ELSE 0 END) AS Active,
           SUM(CASE WHEN t.Status = 'InProgress' THEN 1 ELSE 0 END) AS Started,
           SUM(CASE WHEN t.Status IN ('Picked','PartiallyPicked') THEN 1 ELSE 0 END) AS Done,
           SUM(CASE WHEN t.Status = 'PartiallyPicked' THEN 1 ELSE 0 END) AS Partial
    FROM outbound.PickTasks t WHERE t.WaveId = w.Id AND (t.Status <> 'Cancelled' OR w.Status = 'Cancelled')) a";

    private const string ShipBySql = @"(SELECT MIN(COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)))
    FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
    WHERE t.WaveId = w.Id AND (t.Status <> 'Cancelled' OR w.WStatus = 'Cancelled'))";

    private const string QtySql = @"(SELECT ISNULL(SUM(pl.ExpectedQuantity), 0) FROM outbound.PickTasks t JOIN outbound.PickTaskLines pl ON pl.PickTaskId = t.Id
    WHERE t.WaveId = w.Id AND (t.Status <> 'Cancelled' OR w.WStatus = 'Cancelled'))";

    public async Task<PagedResult<WaveRow>> ListAsync(WaveListFilter f, CancellationToken ct = default) =>
        (await ListWithCountsAsync(f, ct)).Page;

    public async Task<(PagedResult<WaveRow> Page, IReadOnlyList<SoStatusCount> Counts)> ListWithCountsAsync(WaveListFilter f, CancellationToken ct = default)
    {
        var states = f.Tab is not null && Tabs.TryGetValue(f.Tab, out var s) ? s : null;
        var size = Math.Clamp(f.Size, 10, 200);
        var page = Math.Max(1, f.Page);
        var args = new DynamicParameters(new { wh = f.WarehouseId, skip = (page - 1) * size, size });
        var where = new List<string> { "1 = 1" };
        var pre = "";

        var q = Nz(f.Search);
        if (q is not null)
        {
            // Matching jobs collected first: an OR of semi-joins makes the optimizer scan every job's tasks.
            pre = @"DECLARE @hit TABLE (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT @hit SELECT DISTINCT t.WaveId FROM outbound.SalesOrders so JOIN outbound.PickTasks t ON t.SalesOrderId = so.Id
WHERE so.WarehouseId = @wh AND so.SoNumber LIKE @likeA AND t.WaveId IS NOT NULL;
INSERT @hit SELECT DISTINCT t.WaveId FROM master.Products p JOIN outbound.PickTaskLines l ON l.ProductId = p.Id
JOIN outbound.PickTasks t ON t.Id = l.PickTaskId
WHERE p.Code LIKE @likeA AND t.WaveId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @hit h WHERE h.Id = t.WaveId);
";
            args.Add("likeA", SqlParam.AnsiLike(q));
            where.Add("(w.WaveNumber LIKE @likeA OR w.Id IN (SELECT Id FROM @hit))");
        }
        if (Nz(f.Method) is { } method) { where.Add("w.Method = @method"); args.Add("method", SqlParam.Ansi(method, 10)); }
        if (Nz(f.Picker) is { } picker)
        {
            if (picker == "none") where.Add("w.AssignedTo IS NULL");
            else if (Guid.TryParse(picker, out var pid)) { where.Add("w.AssignedTo = @picker"); args.Add("picker", pid); }
            else where.Add("1 = 0");
        }
        if (Nz(f.Zone) is { } zone)
        {
            where.Add(@"EXISTS (SELECT 1 FROM outbound.PickTasks t3 JOIN outbound.PickTaskLines l3 ON l3.PickTaskId = t3.Id
    JOIN master.Locations lc ON lc.Id = l3.LocationId JOIN master.Zones z ON z.Id = lc.ZoneId WHERE t3.WaveId = w.Id AND z.Code = @zone)");
            args.Add("zone", SqlParam.Ansi(zone, 30));
        }
        if (states is not null) { where.Add("w.State IN @states"); args.Add("states", states); }

        // Ship-by matters for jobs still to pick; short and finished jobs are listed newest first.
        var (cols, order) = f.Sort switch
        {
            "sb" => ($"{ShipBySql} AS K", "K, CreatedAt DESC"),
            "-sb" => ($"{ShipBySql} AS K", "K DESC, CreatedAt DESC"),
            "no" => ("NULL AS K", "WaveNumber"),
            "-no" => ("NULL AS K", "WaveNumber DESC"),
            "qty" => ($"{QtySql} AS K", "K, CreatedAt DESC"),
            "-qty" => ($"{QtySql} AS K", "K DESC, CreatedAt DESC"),
            _ => ($"CASE WHEN w.State IN ('InProgress','Pending') THEN {ShipBySql} END AS K",
                  "CASE State WHEN 'InProgress' THEN 0 WHEN 'Pending' THEN 1 WHEN 'PartiallyPicked' THEN 2 ELSE 3 END, K, CreatedAt DESC"),
        };
        var w = "WHERE " + string.Join(" AND ", where);
        // #v = lean state of every job in the warehouse, computed once for the tab counts, the total and the page.
        var sql = $@"{pre}
SELECT * INTO #v FROM ({LeanState} WHERE w.WarehouseId = @wh) x;
SELECT State AS Status, COUNT(*) AS Count FROM #v GROUP BY State;
SELECT COUNT(*) FROM #v w {w};
WITH o AS (SELECT w.Id, w.State, w.CreatedAt, w.WaveNumber, {cols} FROM #v w {w}),
pg AS (SELECT Id, ROW_NUMBER() OVER (ORDER BY {order}) AS rn FROM o ORDER BY {order} OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY)
SELECT Id, rn INTO #pg FROM pg;
{WaveSelect}
JOIN #pg pg ON pg.Id = w.Id
ORDER BY pg.rn;
DROP TABLE #v; DROP TABLE #pg;";
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        var counts = (await m.ReadAsync<SoStatusCount>()).AsList();
        var total = await m.ReadSingleAsync<int>();
        var items = (await m.ReadAsync<WaveRow>()).AsList();
        return (new PagedResult<WaveRow> { Items = items, Total = total, Page = page, PageSize = size, TotalPages = Math.Max(1, (total + size - 1) / size) }, counts);
    }

    public async Task<IReadOnlyList<SoStatusCount>> CountAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<SoStatusCount>(new CommandDefinition($@"
WITH v AS ({LeanState} WHERE w.WarehouseId = @warehouseId)
SELECT State AS Status, COUNT(*) AS Count FROM v GROUP BY State;", new { warehouseId }, cancellationToken: ct))).AsList();

    public Task<WaveRow?> GetAsync(Guid id, Guid warehouseId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<WaveRow?>(new CommandDefinition(WaveSelect + " WHERE w.Id = @id AND w.WarehouseId = @warehouseId",
            new { id, warehouseId }, cancellationToken: ct));

    public Task<WaveRow?> GetByTaskAsync(Guid pickTaskId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<WaveRow?>(new CommandDefinition(WaveSelect +
            " WHERE w.Id = (SELECT WaveId FROM outbound.PickTasks WHERE Id = @pickTaskId)", new { pickTaskId }, cancellationToken: ct));

    public async Task<IReadOnlyList<WaveTaskRow>> GetTasksAsync(Guid waveId, CancellationToken ct = default) =>
        (await _db.QueryAsync<WaveTaskRow>(new CommandDefinition(@"
SELECT t.Id, t.PickNumber, t.SalesOrderId, so.SoNumber, t.Status, t.Tote, so.Status AS SoStatus, x.ChannelCode, x.ChannelName,
       c.Name AS Customer, x.Carrier, COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) AS ShipBy,
       ln.Lines, ln.Qty, ln.Picked, t.StartedAt, t.CompletedAt, COALESCE(u.FullName, u.Email) AS CompletedByName
FROM outbound.PickTasks t
JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
LEFT JOIN master.Customers c ON c.Id = so.CustomerId
LEFT JOIN security.Users u ON u.Id = t.CompletedBy
OUTER APPLY (SELECT TOP 1 ch.Code AS ChannelCode, ch.Name AS ChannelName, COALESCE(fo.CarrierName, co.PlatformCarrierName) AS Carrier
             FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
             LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId WHERE fo.SalesOrderId = so.Id ORDER BY fo.CreatedAt DESC) x
OUTER APPLY (SELECT COUNT(*) AS Lines, ISNULL(SUM(l.ExpectedQuantity), 0) AS Qty, ISNULL(SUM(ISNULL(l.PickedQuantity, 0)), 0) AS Picked
             FROM outbound.PickTaskLines l WHERE l.PickTaskId = t.Id) ln
WHERE t.WaveId = @waveId
ORDER BY CASE WHEN t.Tote IS NULL THEN 1 ELSE 0 END, t.Tote, so.SoNumber;", new { waveId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<WaveLineRow>> GetLinesAsync(Guid waveId, CancellationToken ct = default) =>
        (await _db.QueryAsync<WaveLineRow>(new CommandDefinition(@"
SELECT l.Id AS LineId, l.PickTaskId, l.LineNumber, t.SalesOrderId, so.SoNumber, t.Tote, l.LocationId, lc.Code AS LocationCode, lc.PickSequence,
       lc.Aisle, lc.Bay, lc.Level, z.Code AS ZoneCode, l.ProductId, p.OwnerId, p.Code AS ProductCode, p.Name AS ProductName, p.NameEn AS ProductNameEn, ISNULL(os.DocLanguage, 'th') AS DocLanguage,
       u.Code AS UomCode, l.LotId, lot.LotNumber, CAST(lot.ExpiryDate AS DATETIME2) AS ExpiryDate, l.ExpectedQuantity, l.PickedQuantity, l.LineStatus, l.ShortPickReason
FROM outbound.PickTasks t
JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
JOIN outbound.PickTaskLines l ON l.PickTaskId = t.Id
JOIN master.Locations lc ON lc.Id = l.LocationId
JOIN master.Zones z ON z.Id = lc.ZoneId
JOIN master.Products p ON p.Id = l.ProductId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
LEFT JOIN inventory.Lots lot ON lot.Id = l.LotId
LEFT JOIN oms.OwnerSettings os ON os.OwnerId = p.OwnerId
WHERE t.WaveId = @waveId AND t.Status <> 'Cancelled';", new { waveId }, cancellationToken: ct))).AsList();

    public async Task<int> AssignAsync(IReadOnlyCollection<Guid> waveIds, Guid warehouseId, Guid? pickerId, CancellationToken ct = default) =>
        waveIds.Count == 0 ? 0 : await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE outbound.PickWaves SET AssignedTo = @pickerId, AssignedAt = CASE WHEN @pickerId IS NULL THEN NULL ELSE SYSUTCDATETIME() END, Version = Version + 1
WHERE Id IN @waveIds AND WarehouseId = @warehouseId AND Status = 'Open';", new { waveIds, warehouseId, pickerId }, cancellationToken: ct));

    public async Task<bool> SetCancelledAsync(Guid waveId, Guid warehouseId, string reason, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE outbound.PickWaves SET Status = 'Cancelled', CancelledAt = SYSUTCDATETIME(), CancelledBy = @userId, CancelReason = @reason, Version = Version + 1
WHERE Id = @waveId AND WarehouseId = @warehouseId AND Status = 'Open';", new { waveId, warehouseId, reason, userId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<PickerItem>> GetPickersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<PickerItem>(new CommandDefinition(
            "SELECT Id, COALESCE(NULLIF(FullName, ''), Email) AS Name FROM security.Users WHERE IsActive = 1 ORDER BY 2", cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<string>> GetZonesAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<string>(new CommandDefinition(
            "SELECT Code FROM master.Zones WHERE WarehouseId = @warehouseId AND IsActive = 1 ORDER BY Code", new { warehouseId }, cancellationToken: ct))).AsList();

    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
