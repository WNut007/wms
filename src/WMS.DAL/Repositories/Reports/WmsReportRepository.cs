using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Reports;

// Read side of the WMS report pages (/Report/Stock|Orders|Kpi). Every query is scoped to one warehouse and an
// optional Storer, over [From, now). Rows come back raw; WMS.Web/Services/Reports/WmsReportBuilder sums them up
// (tiles, charts, ABC), so the page and its Excel file are built from the same numbers.
// Indexes: migration 20261219_102 (SalesOrders Wh+CreatedAt, Shipments Wh+ShippedAt, StockMovements Type+PerformedAt,
// PickTasks CompletedAt, PackTasks PackedAt).
public sealed record RptScope(Guid WarehouseId, Guid? OwnerId, DateTime FromUtc, DateTime ToUtc);

public sealed class RptStockRow
{
    public string Code { get; init; } = ""; public string Name { get; init; } = ""; public string Owner { get; init; } = "";
    public decimal OnHand { get; init; } public decimal Allocated { get; init; } public decimal Value { get; init; }
    public decimal OutQty { get; init; } public DateTime? LastOut { get; init; } public DateTime? LastMove { get; init; } public int AgeDays { get; init; }
}
public sealed record RptLocUse(int Total, int Used);

public sealed class RptOrderRow
{
    public Guid Id { get; init; } public string Status { get; init; } = ""; public DateTime CreatedAt { get; init; }
    public DateTime? Deadline { get; init; } public DateTime? ShippedAt { get; init; } public DateTime? PackedAt { get; init; }
    public int Lines { get; init; } public decimal Qty { get; init; } public string? Owner { get; init; }
    public string? Shop { get; init; } public string? Channel { get; init; } public string Customer { get; init; } = "";
}
public sealed record RptDay(DateTime Day, int N);
public sealed record RptBacklog(string Status, int N, int Late);

public sealed class RptStaffRow
{
    public Guid UserId { get; init; } public string Name { get; init; } = ""; public string Kind { get; init; } = ""; public int N { get; init; }
}
public sealed record RptStaffHours(Guid UserId, int Hours);
public sealed record RptShort(Guid UserId, int Lines, int Shorts);
public sealed record RptHour(int Hour, int Picks, int Packs);
public sealed record RptWeek(DateTime WeekStart, int Lines, int Shorts);

public interface IWmsReportRepository
{
    Task<(IReadOnlyList<RptStockRow> Rows, RptLocUse Loc)> StockAsync(RptScope s, CancellationToken ct = default);
    Task<(IReadOnlyList<RptOrderRow> Orders, IReadOnlyList<RptDay> Shipped, IReadOnlyList<RptBacklog> Backlog)> OrdersAsync(RptScope s, CancellationToken ct = default);
    Task<(IReadOnlyList<RptStaffRow> Work, IReadOnlyList<RptStaffHours> Hours, IReadOnlyList<RptShort> Shorts, IReadOnlyList<RptHour> ByHour, IReadOnlyList<RptWeek> Weeks)> KpiAsync(RptScope s, CancellationToken ct = default);
    Task<IReadOnlyList<(Guid Id, string Code, string Name)>> OwnersAsync(CancellationToken ct = default);
}

public interface IWmsReportRepositoryFactory { IWmsReportRepository For(Guid tenantId); }

public sealed class WmsReportRepositoryFactory : IWmsReportRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public WmsReportRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IWmsReportRepository For(Guid tenantId) => new WmsReportRepository(_cf.CreateConnection(tenantId));
}

internal sealed class WmsReportRepository : IWmsReportRepository
{
    private readonly IDbConnection _c;
    public WmsReportRepository(IDbConnection c) => _c = c;
    private static object P(RptScope s) => new { wh = s.WarehouseId, own = s.OwnerId, from = s.FromUtc, to = s.ToUtc };

    public async Task<(IReadOnlyList<RptStockRow>, RptLocUse)> StockAsync(RptScope s, CancellationToken ct = default)
    {
        const string sql = @"
WITH st AS (
  SELECT s.ProductId, s.OwnerId, SUM(s.QuantityOnHand) oh, SUM(s.QuantityAllocated) al,
         MIN(COALESCE(CAST(lt.ReceivedDate AS datetime2), s.CreatedAt)) oldest, MAX(s.LastMovementAt) lastmv
  FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
  WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND (@own IS NULL OR s.OwnerId = @own)
  GROUP BY s.ProductId, s.OwnerId),
o AS (
  SELECT x.ProductId, x.OwnerId, SUM(CASE WHEN m.PerformedAt >= @from THEN -m.QuantityDelta ELSE 0 END) outq, MAX(m.PerformedAt) lastout
  FROM inventory.StockMovements m JOIN inventory.Stock x ON x.Id = m.StockId JOIN master.Locations l ON l.Id = x.LocationId
  WHERE m.MovementType = 'Pick' AND l.WarehouseId = @wh AND (@own IS NULL OR x.OwnerId = @own)
  GROUP BY x.ProductId, x.OwnerId)
SELECT p.Code, p.Name, ow.Code Owner, st.oh OnHand, st.al Allocated, st.oh * ISNULL(p.CostPrice, 0) Value,
       ISNULL(o.outq, 0) OutQty, o.lastout LastOut, st.lastmv LastMove, DATEDIFF(DAY, st.oldest, @to) AgeDays
FROM st JOIN master.Products p ON p.Id = st.ProductId JOIN master.Owners ow ON ow.Id = st.OwnerId
LEFT JOIN o ON o.ProductId = st.ProductId AND o.OwnerId = st.OwnerId;
SELECT (SELECT COUNT(*) FROM master.Locations WHERE WarehouseId = @wh AND IsActive = 1) Total,
       (SELECT COUNT(DISTINCT s.LocationId) FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
        WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND (@own IS NULL OR s.OwnerId = @own)) Used;";
        using var g = await _c.QueryMultipleAsync(new CommandDefinition(sql, P(s), cancellationToken: ct));
        var rows = (await g.ReadAsync<RptStockRow>()).AsList();
        var loc = await g.ReadSingleAsync<RptLocUse>();
        return (rows, loc);
    }

    public async Task<(IReadOnlyList<RptOrderRow>, IReadOnlyList<RptDay>, IReadOnlyList<RptBacklog>)> OrdersAsync(RptScope s, CancellationToken ct = default)
    {
        const string own = "(@own IS NULL OR EXISTS (SELECT 1 FROM outbound.SalesOrderLines x WHERE x.SalesOrderId = so.Id AND x.OwnerId = @own))";
        const string dl = "COALESCE(so.ShipByDeadline, DATEADD(HOUR, 17, CAST(DATEADD(DAY, 1, so.RequestedShipDate) AS datetime2)))";
        var sql = $@"
SELECT so.Id, so.Status, so.CreatedAt, {dl} Deadline, so.CustomerId
INTO #so FROM outbound.SalesOrders so
WHERE so.WarehouseId = @wh AND so.CreatedAt >= @from AND so.CreatedAt < @to AND {own};
WITH ln AS (SELECT x.SalesOrderId, COUNT(*) Lines, SUM(x.OrderedQuantity) Qty, MIN(x.LineNumber) L1
            FROM outbound.SalesOrderLines x JOIN #so s ON s.Id = x.SalesOrderId GROUP BY x.SalesOrderId),
sh AS (SELECT x.SalesOrderId, MIN(x.ShippedAt) ShippedAt FROM outbound.Shipments x JOIN #so s ON s.Id = x.SalesOrderId
       WHERE x.ShippedAt IS NOT NULL GROUP BY x.SalesOrderId),
pk AS (SELECT x.SalesOrderId, MIN(x.PackedAt) PackedAt FROM outbound.PackTasks x JOIN #so s ON s.Id = x.SalesOrderId
       WHERE x.PackedAt IS NOT NULL GROUP BY x.SalesOrderId)
SELECT s.Id, s.Status, s.CreatedAt, s.Deadline, sh.ShippedAt, pk.PackedAt, ISNULL(ln.Lines, 0) Lines, ISNULL(ln.Qty, 0) Qty, ow.Code Owner,
       sp.ShopName Shop, ch.Name Channel, c.Name Customer
FROM #so s JOIN master.Customers c ON c.Id = s.CustomerId
LEFT JOIN ln ON ln.SalesOrderId = s.Id
LEFT JOIN outbound.SalesOrderLines fl ON fl.SalesOrderId = s.Id AND fl.LineNumber = ln.L1
LEFT JOIN master.Owners ow ON ow.Id = fl.OwnerId
LEFT JOIN sh ON sh.SalesOrderId = s.Id
LEFT JOIN pk ON pk.SalesOrderId = s.Id
LEFT JOIN oms.FulfillmentOrders f ON f.SalesOrderId = s.Id
LEFT JOIN oms.ChannelOrders co ON co.Id = f.ChannelOrderId
LEFT JOIN oms.Shops sp ON sp.Id = co.ShopId
LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId;
SELECT CAST(DATEADD(HOUR, 7, x.ShippedAt) AS date) Day, COUNT(DISTINCT x.SalesOrderId) N
FROM outbound.Shipments x JOIN outbound.SalesOrders so ON so.Id = x.SalesOrderId
WHERE x.WarehouseId = @wh AND x.ShippedAt >= @from AND x.ShippedAt < @to AND {own}
GROUP BY CAST(DATEADD(HOUR, 7, x.ShippedAt) AS date);
SELECT so.Status, COUNT(*) N, SUM(CASE WHEN {dl} < @to THEN 1 ELSE 0 END) Late
FROM outbound.SalesOrders so
WHERE so.WarehouseId = @wh AND so.Status NOT IN ('Shipped', 'Cancelled') AND {own}
GROUP BY so.Status;";
        using var g = await _c.QueryMultipleAsync(new CommandDefinition(sql, P(s), cancellationToken: ct, commandTimeout: 60));
        var rows = (await g.ReadAsync<RptOrderRow>()).AsList();
        var days = (await g.ReadAsync<RptDay>()).AsList();
        var back = (await g.ReadAsync<RptBacklog>()).AsList();
        return (rows, days, back);
    }

    public async Task<(IReadOnlyList<RptStaffRow>, IReadOnlyList<RptStaffHours>, IReadOnlyList<RptShort>, IReadOnlyList<RptHour>, IReadOnlyList<RptWeek>)> KpiAsync(RptScope s, CancellationToken ct = default)
    {
        // ev = one row per unit of floor work: stock movements (pick, putaway, move, receive, count ...) + packed parcels.
        const string ev = @"
WITH ev AS (
  SELECT m.PerformedBy UserId, m.PerformedAt At, m.MovementType Kind
  FROM inventory.StockMovements m JOIN inventory.Stock x ON x.Id = m.StockId JOIN master.Locations l ON l.Id = x.LocationId
  WHERE m.PerformedAt >= @wfrom AND m.PerformedAt < @to AND l.WarehouseId = @wh AND m.PerformedBy IS NOT NULL
    AND (@own IS NULL OR x.OwnerId = @own) AND (m.MovementType <> 'Putaway' OR m.QuantityDelta > 0)
  UNION ALL
  SELECT p.PackedBy, p.PackedAt, 'Pack'
  FROM outbound.PackTasks p JOIN outbound.SalesOrders so ON so.Id = p.SalesOrderId
  WHERE p.PackedAt >= @wfrom AND p.PackedAt < @to AND so.WarehouseId = @wh AND p.PackedBy IS NOT NULL
    AND (@own IS NULL OR EXISTS (SELECT 1 FROM outbound.SalesOrderLines x WHERE x.SalesOrderId = so.Id AND x.OwnerId = @own)))";
        const string pl = @"
pl AS (
  SELECT t.CompletedBy UserId, t.CompletedAt At, CASE WHEN ISNULL(l.PickedQuantity, 0) < l.ExpectedQuantity THEN 1 ELSE 0 END Short
  FROM outbound.PickTasks t JOIN outbound.PickTaskLines l ON l.PickTaskId = t.Id JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
  WHERE t.CompletedAt >= @wfrom AND t.CompletedAt < @to AND so.WarehouseId = @wh AND (@own IS NULL OR l.OwnerId = @own))";
        var sql = $@"
{ev}
SELECT e.UserId, COALESCE(u.FullName, u.Email) Name, e.Kind, COUNT(*) N
FROM ev e JOIN security.Users u ON u.Id = e.UserId WHERE e.At >= @from GROUP BY e.UserId, COALESCE(u.FullName, u.Email), e.Kind;
{ev}
SELECT UserId, COUNT(DISTINCT DATEADD(HOUR, DATEDIFF(HOUR, 0, At), 0)) Hours FROM ev WHERE At >= @from GROUP BY UserId;
{ev}, {pl}
SELECT UserId, COUNT(*) Lines, SUM(Short) Shorts FROM pl WHERE At >= @from AND UserId IS NOT NULL GROUP BY UserId;
{ev}
SELECT DATEPART(HOUR, DATEADD(HOUR, 7, At)) Hour, SUM(CASE WHEN Kind = 'Pick' THEN 1 ELSE 0 END) Picks, SUM(CASE WHEN Kind = 'Pack' THEN 1 ELSE 0 END) Packs
FROM ev WHERE At >= @from GROUP BY DATEPART(HOUR, DATEADD(HOUR, 7, At));
{ev}, {pl}
SELECT DATEADD(DAY, -((DATEPART(WEEKDAY, DATEADD(HOUR, 7, At)) + @@DATEFIRST - 2) % 7), CAST(DATEADD(HOUR, 7, At) AS date)) WeekStart, COUNT(*) Lines, SUM(Short) Shorts
FROM pl GROUP BY DATEADD(DAY, -((DATEPART(WEEKDAY, DATEADD(HOUR, 7, At)) + @@DATEFIRST - 2) % 7), CAST(DATEADD(HOUR, 7, At) AS date));";
        // weeks chart always shows the last 8 weeks, whatever the range
        var wfrom = new[] { s.FromUtc, s.ToUtc.AddDays(-56) }.Min();
        using var g = await _c.QueryMultipleAsync(new CommandDefinition(sql,
            new { wh = s.WarehouseId, own = s.OwnerId, from = s.FromUtc, to = s.ToUtc, wfrom }, cancellationToken: ct, commandTimeout: 60));
        var work = (await g.ReadAsync<RptStaffRow>()).AsList();
        var hrs = (await g.ReadAsync<RptStaffHours>()).AsList();
        var sh = (await g.ReadAsync<RptShort>()).AsList();
        var byH = (await g.ReadAsync<RptHour>()).AsList();
        var wk = (await g.ReadAsync<RptWeek>()).AsList();
        return (work, hrs, sh, byH, wk);
    }

    public async Task<IReadOnlyList<(Guid Id, string Code, string Name)>> OwnersAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<(Guid, string, string)>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 AND OwnerType <> 'Supplier' ORDER BY Code", cancellationToken: ct))).AsList();
}
