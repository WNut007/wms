using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Dashboard;

// WMS home dashboard (one round-trip, scoped to the operator's current warehouse).
// "Today" is the Bangkok calendar day (UTC+7) — every tenant today is in Thailand.
//
// Index use: POs -> IX_PurchaseOrders_Warehouse*/Status; SOs -> IX_SalesOrders_Wh_Status_ShipBy;
// stock per zone -> IX_Stock_Location + Locations(WarehouseId); movements -> IX_StockMovements_PerformedAt
// (14-day range seek, then Stock/Location join by PK). All reads are small counts over open work.
public interface IWmsDashboardRepository
{
    Task<WmsDashboard> GetAsync(Guid warehouseId, CancellationToken ct = default);

    /// <summary>Only the KPI row (menu pills on every page): the 3 cheap count statements, not the charts/zones/owners.</summary>
    Task<WmsDashKpis> GetKpisAsync(Guid warehouseId, CancellationToken ct = default);
}

public interface IWmsDashboardRepositoryFactory
{
    IWmsDashboardRepository For(Guid tenantId);
}

public sealed class WmsDashboardRepositoryFactory : IWmsDashboardRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public WmsDashboardRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IWmsDashboardRepository For(Guid tenantId) => new WmsDashboardRepository(_cf.CreateConnection(tenantId));
}

public sealed record WmsDashKpis(
    int PoOpen, decimal PoRemaining, int PutawayRows, decimal PutawayQty,
    int ToPick, int PickTasks, int ToPack, int PackTasks, int ShippedToday, int ShippedYesterday);

public sealed record WmsDashAlerts(
    int PoOverdue, int SoLate, int SoShort, int LotsExpiring, int TransfersInTransit,
    int CountsReview, int AdjustmentsPending, int BlockedWithStock);

public sealed record WmsDashDay(DateTime Day, decimal Received, decimal Picked);
public sealed record WmsDashStage(string Stage, int Count);
public sealed record WmsDashZone(string Code, string Name, string Type, int Total, int Used, int Blocked, decimal Qty);
public sealed record WmsDashOwner(string Code, string Name, int Skus, decimal Qty);
public sealed record WmsDashMove(DateTime At, string Type, string Sku, string ProductName, decimal Qty, string? Location, string? UserName);

public sealed record WmsDashboard(
    DateTime Today, WmsDashKpis Kpis, WmsDashAlerts Alerts, IReadOnlyList<WmsDashDay> Days,
    IReadOnlyList<WmsDashStage> Outbound, IReadOnlyList<WmsDashZone> Zones,
    IReadOnlyList<WmsDashOwner> Owners, IReadOnlyList<WmsDashMove> Recent);

internal sealed class WmsDashboardRepository : IWmsDashboardRepository
{
    private readonly IDbConnection _db;
    public WmsDashboardRepository(IDbConnection db) => _db = db;

    private const string Sql = @"
DECLARE @today DATE = CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE);
DECLARE @fromUtc DATETIME2 = DATEADD(HOUR, -7, CAST(DATEADD(DAY, -13, @today) AS DATETIME2));
DECLARE @todayUtc DATETIME2 = DATEADD(HOUR, -7, CAST(@today AS DATETIME2));

SELECT CAST(@today AS DATETIME2) AS Today;

SELECT
  (SELECT COUNT(*) FROM inbound.PurchaseOrders WHERE WarehouseId = @wh AND Status IN ('Open','Receiving')) AS PoOpen,
  ISNULL((SELECT SUM(CASE WHEN l.ExpectedQuantity > l.ReceivedQuantity THEN l.ExpectedQuantity - l.ReceivedQuantity ELSE 0 END)
          FROM inbound.PurchaseOrderLines l JOIN inbound.PurchaseOrders p ON p.Id = l.PurchaseOrderId
          WHERE p.WarehouseId = @wh AND p.Status IN ('Open','Receiving') AND l.Status IN ('Open','PartiallyReceived')), 0) AS PoRemaining,
  (SELECT COUNT(*) FROM inventory.Stock s JOIN master.Locations lo ON lo.Id = s.LocationId JOIN master.Zones z ON z.Id = lo.ZoneId
   WHERE lo.WarehouseId = @wh AND z.Type IN ('Receiving','Staging') AND s.QuantityOnHand > 0) AS PutawayRows,
  ISNULL((SELECT SUM(s.QuantityOnHand) FROM inventory.Stock s JOIN master.Locations lo ON lo.Id = s.LocationId JOIN master.Zones z ON z.Id = lo.ZoneId
   WHERE lo.WarehouseId = @wh AND z.Type IN ('Receiving','Staging') AND s.QuantityOnHand > 0), 0) AS PutawayQty,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status IN ('Allocated','Picking')) AS ToPick,
  (SELECT COUNT(*) FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
   WHERE so.WarehouseId = @wh AND t.Status IN ('Pending','InProgress')) AS PickTasks,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status IN ('Picked','PartiallyPicked')) AS ToPack,
  (SELECT COUNT(*) FROM outbound.PackTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
   WHERE so.WarehouseId = @wh AND t.Status = 'Pending') AS PackTasks,
  (SELECT COUNT(*) FROM outbound.Shipments sh JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
   WHERE so.WarehouseId = @wh AND sh.Status = 'Shipped' AND sh.ShippedAt >= @todayUtc) AS ShippedToday,
  (SELECT COUNT(*) FROM outbound.Shipments sh JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
   WHERE so.WarehouseId = @wh AND sh.Status = 'Shipped' AND sh.ShippedAt >= DATEADD(DAY, -1, @todayUtc) AND sh.ShippedAt < @todayUtc) AS ShippedYesterday;

SELECT
  (SELECT COUNT(*) FROM inbound.PurchaseOrders WHERE WarehouseId = @wh AND Status IN ('Open','Receiving') AND ExpectedDate < @today) AS PoOverdue,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status NOT IN ('Draft','Shipped','Cancelled')
     AND COALESCE(CAST(ShipByDeadline AS DATE), RequestedShipDate) < @today) AS SoLate,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status = 'Allocating') AS SoShort,
  (SELECT COUNT(DISTINCT lt.Id) FROM inventory.Lots lt JOIN inventory.Stock s ON s.LotId = lt.Id JOIN master.Locations lo ON lo.Id = s.LocationId
   WHERE lo.WarehouseId = @wh AND s.QuantityOnHand > 0 AND lt.ExpiryDate >= @today AND lt.ExpiryDate <= DATEADD(DAY, 30, @today)) AS LotsExpiring,
  (SELECT COUNT(*) FROM inventory.TransferOrders WHERE Status = 'InTransit' AND (FromWarehouseId = @wh OR ToWarehouseId = @wh)) AS TransfersInTransit,
  (SELECT COUNT(*) FROM counts.CycleCounts WHERE WarehouseId = @wh AND Status = 'Review') AS CountsReview,
  (SELECT COUNT(*) FROM inventory.Adjustments WHERE WarehouseId = @wh AND Status = 'Pending') AS AdjustmentsPending,
  (SELECT COUNT(DISTINCT lo.Id) FROM master.Locations lo JOIN inventory.Stock s ON s.LocationId = lo.Id
   WHERE lo.WarehouseId = @wh AND lo.Status IN ('Blocked','Maintenance') AND s.QuantityOnHand > 0) AS BlockedWithStock;

WITH d AS (SELECT 0 AS n UNION ALL SELECT n + 1 FROM d WHERE n < 13)
SELECT CAST(DATEADD(DAY, d.n - 13, @today) AS DATETIME2) AS Day,
       ISNULL(SUM(CASE WHEN m.MovementType = 'Receive' AND m.QuantityDelta > 0 THEN m.QuantityDelta END), 0) AS Received,
       ISNULL(SUM(CASE WHEN m.MovementType = 'Pick' THEN -m.QuantityDelta END), 0) AS Picked
FROM d
LEFT JOIN (SELECT mv.MovementType, mv.QuantityDelta, CAST(DATEADD(HOUR, 7, mv.PerformedAt) AS DATE) AS LocalDay
           FROM inventory.StockMovements mv
           JOIN inventory.Stock s ON s.Id = mv.StockId
           JOIN master.Locations lo ON lo.Id = s.LocationId
           WHERE mv.PerformedAt >= @fromUtc AND lo.WarehouseId = @wh AND mv.MovementType IN ('Receive','Pick')) m
  ON m.LocalDay = DATEADD(DAY, d.n - 13, @today)
GROUP BY d.n ORDER BY d.n;

SELECT st.Stage, ISNULL(c.Cnt, 0) AS [Count]
FROM (VALUES (1,'open'),(2,'alloc'),(3,'pick'),(4,'pack'),(5,'ready'),(6,'shipped')) st(Ord, Stage)
LEFT JOIN (
  SELECT CASE Status WHEN 'Open' THEN 'open' WHEN 'Allocating' THEN 'alloc' WHEN 'Allocated' THEN 'alloc'
           WHEN 'Picking' THEN 'pick' WHEN 'Picked' THEN 'pack' WHEN 'PartiallyPicked' THEN 'pack' WHEN 'Packed' THEN 'ready' END AS Stage,
         COUNT(*) AS Cnt
  FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status IN ('Open','Allocating','Allocated','Picking','Picked','PartiallyPicked','Packed')
  GROUP BY CASE Status WHEN 'Open' THEN 'open' WHEN 'Allocating' THEN 'alloc' WHEN 'Allocated' THEN 'alloc'
           WHEN 'Picking' THEN 'pick' WHEN 'Picked' THEN 'pack' WHEN 'PartiallyPicked' THEN 'pack' WHEN 'Packed' THEN 'ready' END
  UNION ALL
  SELECT 'shipped', COUNT(*) FROM outbound.Shipments sh JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
  WHERE so.WarehouseId = @wh AND sh.Status = 'Shipped' AND sh.ShippedAt >= @todayUtc
) c ON c.Stage = st.Stage
ORDER BY st.Ord;

SELECT z.Code, z.Name, z.Type, COUNT(lo.Id) AS Total,
       SUM(CASE WHEN x.Qty > 0 THEN 1 ELSE 0 END) AS Used,
       SUM(CASE WHEN lo.Status IN ('Blocked','Maintenance') THEN 1 ELSE 0 END) AS Blocked,
       ISNULL(SUM(x.Qty), 0) AS Qty
FROM master.Zones z
JOIN master.Locations lo ON lo.ZoneId = z.Id AND lo.IsActive = 1
OUTER APPLY (SELECT SUM(s.QuantityOnHand) AS Qty FROM inventory.Stock s WHERE s.LocationId = lo.Id) x
WHERE z.WarehouseId = @wh AND z.IsActive = 1 AND z.Type <> 'Transit'
GROUP BY z.Code, z.Name, z.Type
ORDER BY CASE z.Type WHEN 'Receiving' THEN 0 WHEN 'Staging' THEN 1 WHEN 'Storage' THEN 2 WHEN 'Picking' THEN 3 ELSE 4 END, z.Code;

SELECT TOP 5 o.Code, o.Name, COUNT(DISTINCT s.ProductId) AS Skus, SUM(s.QuantityOnHand) AS Qty
FROM inventory.Stock s JOIN master.Locations lo ON lo.Id = s.LocationId JOIN master.Owners o ON o.Id = s.OwnerId
WHERE lo.WarehouseId = @wh AND s.QuantityOnHand > 0
GROUP BY o.Code, o.Name ORDER BY SUM(s.QuantityOnHand) DESC;

SELECT TOP 8 mv.PerformedAt AS At, mv.MovementType AS Type, p.Code AS Sku, p.Name AS ProductName, mv.QuantityDelta AS Qty,
       COALESCE(tl.Code, fl.Code, lo.Code) AS Location, COALESCE(u.FullName, u.Email) AS UserName
FROM inventory.StockMovements mv
JOIN inventory.Stock s ON s.Id = mv.StockId
JOIN master.Locations lo ON lo.Id = s.LocationId
JOIN master.Products p ON p.Id = s.ProductId
LEFT JOIN master.Locations tl ON tl.Id = mv.ToLocationId
LEFT JOIN master.Locations fl ON fl.Id = mv.FromLocationId
LEFT JOIN security.Users u ON u.Id = mv.PerformedBy
WHERE lo.WarehouseId = @wh AND mv.PerformedAt >= DATEADD(DAY, -30, SYSUTCDATETIME())
ORDER BY mv.PerformedAt DESC;";

    private const string KpiSql = @"
DECLARE @today DATE = CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE);
DECLARE @fromUtc DATETIME2 = DATEADD(HOUR, -7, CAST(DATEADD(DAY, -13, @today) AS DATETIME2));
DECLARE @todayUtc DATETIME2 = DATEADD(HOUR, -7, CAST(@today AS DATETIME2));
SELECT
  (SELECT COUNT(*) FROM inbound.PurchaseOrders WHERE WarehouseId = @wh AND Status IN ('Open','Receiving')) AS PoOpen,
  ISNULL((SELECT SUM(CASE WHEN l.ExpectedQuantity > l.ReceivedQuantity THEN l.ExpectedQuantity - l.ReceivedQuantity ELSE 0 END)
          FROM inbound.PurchaseOrderLines l JOIN inbound.PurchaseOrders p ON p.Id = l.PurchaseOrderId
          WHERE p.WarehouseId = @wh AND p.Status IN ('Open','Receiving') AND l.Status IN ('Open','PartiallyReceived')), 0) AS PoRemaining,
  (SELECT COUNT(*) FROM inventory.Stock s JOIN master.Locations lo ON lo.Id = s.LocationId JOIN master.Zones z ON z.Id = lo.ZoneId
   WHERE lo.WarehouseId = @wh AND z.Type IN ('Receiving','Staging') AND s.QuantityOnHand > 0) AS PutawayRows,
  ISNULL((SELECT SUM(s.QuantityOnHand) FROM inventory.Stock s JOIN master.Locations lo ON lo.Id = s.LocationId JOIN master.Zones z ON z.Id = lo.ZoneId
   WHERE lo.WarehouseId = @wh AND z.Type IN ('Receiving','Staging') AND s.QuantityOnHand > 0), 0) AS PutawayQty,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status IN ('Allocated','Picking')) AS ToPick,
  (SELECT COUNT(*) FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
   WHERE so.WarehouseId = @wh AND t.Status IN ('Pending','InProgress')) AS PickTasks,
  (SELECT COUNT(*) FROM outbound.SalesOrders WHERE WarehouseId = @wh AND Status IN ('Picked','PartiallyPicked')) AS ToPack,
  (SELECT COUNT(*) FROM outbound.PackTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId
   WHERE so.WarehouseId = @wh AND t.Status = 'Pending') AS PackTasks,
  (SELECT COUNT(*) FROM outbound.Shipments sh JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
   WHERE so.WarehouseId = @wh AND sh.Status = 'Shipped' AND sh.ShippedAt >= @todayUtc) AS ShippedToday,
  (SELECT COUNT(*) FROM outbound.Shipments sh JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
   WHERE so.WarehouseId = @wh AND sh.Status = 'Shipped' AND sh.ShippedAt >= DATEADD(DAY, -1, @todayUtc) AND sh.ShippedAt < @todayUtc) AS ShippedYesterday;";

    public async Task<WmsDashKpis> GetKpisAsync(Guid warehouseId, CancellationToken ct = default) =>
        await _db.QuerySingleAsync<WmsDashKpis>(new CommandDefinition(KpiSql, new { wh = warehouseId }, cancellationToken: ct));

    public async Task<WmsDashboard> GetAsync(Guid warehouseId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(Sql, new { wh = warehouseId }, cancellationToken: ct));
        var today = await grid.ReadSingleAsync<DateTime>();
        var kpis = await grid.ReadSingleAsync<WmsDashKpis>();
        var alerts = await grid.ReadSingleAsync<WmsDashAlerts>();
        var days = (await grid.ReadAsync<WmsDashDay>()).AsList();
        var stages = (await grid.ReadAsync<WmsDashStage>()).AsList();
        var zones = (await grid.ReadAsync<WmsDashZone>()).AsList();
        var owners = (await grid.ReadAsync<WmsDashOwner>()).AsList();
        var recent = (await grid.ReadAsync<WmsDashMove>()).AsList();
        return new WmsDashboard(today, kpis, alerts, days, stages, zones, owners, recent);
    }
}
