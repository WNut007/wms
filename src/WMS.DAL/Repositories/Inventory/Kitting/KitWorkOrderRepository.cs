using System.Data;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Flow;

namespace WMS.DAL.Repositories.Inventory.Kitting;

// Kitting work orders of the signed-in warehouse (migration 109).
// Index use:
//   list + counts      IX_KitWorkOrders_Wh_Status (WarehouseId, Status) INCLUDE number/kit/qty
//   pane lines         UX_KitWorkOrderLines_Wo_Line, IX_KitWoAlloc_Line, outputs UX_KitWoOut_Wo_Batch, trace IX_KitGenealogy_Output
//   components         UX_ProductBoms_Active (KitProductId WHERE Active) + UX_ProductBomLines_Bom_Line
//   free stock         IX_Stock_Product (ProductId INCLUDE LocationId, OwnerId, qty) + Locations PK
public interface IKitWorkOrderRepository
{
    Task<FlowPage<KitWoListRow>> GetPageAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default);
    Task<KitWoDetail?> GetAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<KitPickRow>> KitsAsync(Guid warehouseId, string? search, CancellationToken ct = default);
    Task<Guid?> GenealogyLotAsync(IReadOnlyCollection<Guid> kitLotIds, Guid componentProductId, CancellationToken ct = default);
    Task<IReadOnlyList<KitComponent>> ComponentsAsync(Guid warehouseId, Guid kitProductId, CancellationToken ct = default);
    Task<Guid> SaveAsync(Guid warehouseId, Guid? id, KitWoSave s, Guid? userId, CancellationToken ct = default);

    Task<KitWoWork?> GetWorkAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task AddAllocationAsync(Guid lineId, Guid stockId, decimal qty, Guid? userId, CancellationToken ct = default);
    Task ConsumeAllocAsync(Guid allocId, decimal qty, CancellationToken ct = default);
    Task AddLineQtyAsync(Guid lineId, decimal allocated, decimal consumed, decimal scrap, Guid? userId, CancellationToken ct = default);
    Task<int> InsertOutputAsync(Guid id, Guid woId, decimal qty, Guid? lotId, Guid locationId, Guid stockId, string? note, Guid? userId, CancellationToken ct = default);
    Task InsertGenealogyAsync(Guid woId, Guid outputId, Guid? outputLotId, IReadOnlyList<KitGenealogyRow> rows, CancellationToken ct = default);
    /// <summary>Kitting v2: one billing fact per batch output (KitAssemble / KitDisassemble), idempotent on the output id.</summary>
    Task<IReadOnlyList<KitPartPickRow>> PickListAsync(Guid warehouseId, Guid woId, CancellationToken ct = default);
    Task<IReadOnlyList<KitPickQueueRow>> PickQueueAsync(Guid warehouseId, CancellationToken ct = default);
    Task MoveAllocAsync(Guid allocId, Guid toStockId, decimal qty, Guid fromLocationId, Guid? userId, CancellationToken ct = default);
    Task InsertBillingAsync(Guid outputId, string activityType, Guid? userId, CancellationToken ct = default);
    Task<bool> AddProducedAsync(Guid id, decimal qty, Guid? userId, CancellationToken ct = default);
    Task<bool> SetReleasedAsync(Guid id, Guid? userId, CancellationToken ct = default);
    Task<bool> SetCompletedAsync(Guid id, string? note, Guid? userId, CancellationToken ct = default);
    Task<bool> SetCancelledAsync(Guid id, string reason, Guid? userId, CancellationToken ct = default);
    Task<int> ReleaseAllocsAsync(Guid woId, Guid? userId, CancellationToken ct = default);
}

public interface IKitWorkOrderRepositoryFactory
{
    IKitWorkOrderRepository For(Guid tenantId);
}

public sealed class KitWorkOrderRepositoryFactory : IKitWorkOrderRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public KitWorkOrderRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IKitWorkOrderRepository For(Guid tenantId) => new KitWorkOrderRepository(_connections.CreateConnection(tenantId));
}

internal sealed partial class KitWorkOrderRepository : IKitWorkOrderRepository
{
    private readonly IDbConnection _db;
    public KitWorkOrderRepository(IDbConnection db) => _db = db;

    private static DateTime Today => DateTime.UtcNow.AddHours(7).Date;
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? d) => d is { } x ? Utc(x) : null;

    // free stock of a product for the kit's Storer in this warehouse (same pool allocation draws from)
    private const string FreeSql = @"(SELECT ISNULL(SUM(s.QuantityOnHand - s.QuantityAllocated), 0) FROM inventory.Stock s
        JOIN master.Locations fl ON fl.Id = s.LocationId
        WHERE s.ProductId = {0} AND s.OwnerId = {1} AND fl.WarehouseId = @wh AND s.QuantityOnHand > s.QuantityAllocated)";

    public async Task<FlowPage<KitWoListRow>> GetPageAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page); var size = Math.Clamp(f.PageSize, 10, 200);
        var q = Blank(f.Search);
        var p = new { wh = warehouseId, q, like = $"%{q}%", type = Blank(f.Type), tab = f.Tab ?? "open", today = Today.AddHours(-7), skip = (page - 1) * size, size };
        const string baseSql = @"
WITH d AS (
    SELECT w.Id, w.WoNumber No, w.WoType Type, w.Status, o.Code Owner, k.Code Kit, k.Name KitName, w.PlannedQty Planned, w.ProducedQty Produced,
           st.Code Station, w.DueAt Due, w.Priority Prio, w.CreatedAt Created, w.CompletedAt Done
    FROM inventory.KitWorkOrders w
    JOIN master.Products k ON k.Id = w.KitProductId
    JOIN master.Owners o ON o.Id = w.OwnerId
    LEFT JOIN master.Locations st ON st.Id = w.StationLocationId
    WHERE w.WarehouseId = @wh AND (@type IS NULL OR w.WoType = @type)
      AND (@q IS NULL OR w.WoNumber LIKE @like OR k.Code LIKE @like OR k.Name LIKE @like OR o.Code = @q))";
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(baseSql + @"
SELECT 'open' Status, SUM(CASE WHEN Status NOT IN ('Completed','Cancelled') THEN 1 ELSE 0 END) Count FROM d UNION ALL
SELECT 'draft', SUM(CASE WHEN Status = 'Draft' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'released', SUM(CASE WHEN Status IN ('Released','Picking') THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'doing', SUM(CASE WHEN Status = 'InProgress' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'done', SUM(CASE WHEN Status = 'Completed' AND Done >= @today THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'all', COUNT(*) FROM d;
" + baseSql + @"
SELECT d.*, COUNT(*) OVER () Total FROM d
WHERE @tab = 'all' OR (@tab = 'open' AND Status NOT IN ('Completed','Cancelled')) OR (@tab = 'draft' AND Status = 'Draft')
   OR (@tab = 'released' AND Status IN ('Released','Picking')) OR (@tab = 'doing' AND Status = 'InProgress')
   OR (@tab = 'done' AND Status = 'Completed' AND Done >= @today)
ORDER BY CASE WHEN Status IN ('Completed','Cancelled') THEN 1 ELSE 0 END, Prio, ISNULL(Due, '9999-12-31'), Created DESC
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, cancellationToken: ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<KitWoListRow>()).ToList();
        foreach (var r in rows) { r.Created = Utc(r.Created); r.Due = Utc(r.Due); }
        var total = rows.FirstOrDefault()?.Total ?? 0;
        return new FlowPage<KitWoListRow> { Items = rows, Total = total, Page = page, PageSize = size, TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)), Counts = counts };
    }

    public async Task<KitWoDetail?> GetAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var p = new { wh = warehouseId, id };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT w.Id, w.WoNumber Code, w.WoType Type, w.Status, w.OwnerId, o.Code Owner, w.KitProductId, k.Code KitCode, k.Name KitName, k.TrackingMethod KitTracking,
       u.Code Uom, w.BomId, b.VersionNo BomVersion, b.ExpiryRule, w.PlannedQty Planned, w.ProducedQty Produced, w.StationLocationId StationId, st.Code Station,
       w.OutputLocationId OutputLocId, ol.Code OutputLoc, w.OutputLotNo LotNo, CAST(w.OutputExpiry AS DATETIME2) Expiry, w.DueAt Due, w.Priority Prio, w.Notes Note,
       w.ReleasedAt Released, w.StartedAt Started, w.CompletedAt Completed, w.CancelledAt Cancelled, w.CancelReason, w.CloseNote, w.CreatedAt Created,
       COALESCE(cb.FullName, cb.Email) [By]
FROM inventory.KitWorkOrders w
JOIN master.Products k ON k.Id = w.KitProductId
JOIN master.Owners o ON o.Id = w.OwnerId
JOIN master.ProductBoms b ON b.Id = w.BomId
JOIN master.UnitsOfMeasure u ON u.Id = w.UomId
LEFT JOIN master.Locations st ON st.Id = w.StationLocationId
LEFT JOIN master.Locations ol ON ol.Id = w.OutputLocationId
LEFT JOIN security.Users cb ON cb.Id = w.CreatedBy
WHERE w.Id = @id AND w.WarehouseId = @wh;

SELECT l.Id, l.[LineNo], l.ProductId, p.Code Sku, p.Name, u.Code Uom, sk.Code SubKit, l.QtyPerKit Per, l.RequiredQty Required, l.AllocatedQty Allocated,
       l.ConsumedQty Consumed, l.ScrapQty Scrap, l.IsPackaging,
       " + string.Format(FreeSql, "l.ProductId", "w.OwnerId") + @" Avail,
       lots.Lots, lots.[From], ISNULL(sp.ScrapPct, 0) ScrapPct
FROM inventory.KitWorkOrderLines l
JOIN inventory.KitWorkOrders w ON w.Id = l.WorkOrderId
OUTER APPLY (SELECT TOP 1 CAST(CASE WHEN l.FromKitProductId IS NULL THEN pl.ScrapPct
                 ELSE ((1 + pl.ScrapPct / 100) * (1 + ISNULL(vl.ScrapPct, 0) / 100) - 1) * 100 END AS DECIMAL(9,4)) ScrapPct
    FROM master.ProductBomLines pl
    LEFT JOIN master.ProductBoms vb ON l.FromKitProductId IS NOT NULL AND vb.KitProductId = l.FromKitProductId AND vb.Status = 'Active'
    LEFT JOIN master.ProductBomLines vl ON vl.BomId = vb.Id AND vl.ComponentProductId = l.ProductId
    WHERE pl.BomId = w.BomId AND pl.ComponentProductId = ISNULL(l.FromKitProductId, l.ProductId)) sp
JOIN master.Products p ON p.Id = l.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
LEFT JOIN master.Products sk ON sk.Id = l.FromKitProductId
OUTER APPLY (SELECT
    STRING_AGG(CASE WHEN lt.Id IS NULL THEN NULL ELSE lt.LotNumber + ISNULL(N' · ' + CONVERT(NVARCHAR(10), lt.ExpiryDate, 103), N'') END, N', ') Lots,
    STRING_AGG(loc.Code + N' · ' + FORMAT(a.Qty - a.ConsumedQty, '0.####'), N' + ') [From]
    FROM inventory.KitWorkOrderAllocations a
    JOIN inventory.Stock s ON s.Id = a.StockId
    JOIN master.Locations loc ON loc.Id = s.LocationId
    LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
    WHERE a.WorkOrderLineId = l.Id AND a.Status = 'Active') lots
WHERE l.WorkOrderId = @id AND w.WarehouseId = @wh
ORDER BY l.[LineNo];

SELECT x.Id, x.BatchNo, x.Qty, lt.LotNumber Lot, loc.Code Loc, x.Notes Note, COALESCE(u.FullName, u.Email) [By], x.PerformedAt [At]
FROM inventory.KitWorkOrderOutputs x
JOIN inventory.KitWorkOrders w ON w.Id = x.WorkOrderId
JOIN master.Locations loc ON loc.Id = x.LocationId
LEFT JOIN inventory.Lots lt ON lt.Id = x.LotId
LEFT JOIN security.Users u ON u.Id = x.PerformedBy
WHERE x.WorkOrderId = @id AND w.WarehouseId = @wh
ORDER BY x.BatchNo;

SELECT x.BatchNo, ol.LotNumber OutputLot, p.Code Sku, p.Name, cl.LotNumber Lot, CAST(cl.ExpiryDate AS DATETIME2) Expiry, SUM(g.Qty) Qty
FROM inventory.KitGenealogy g
JOIN inventory.KitWorkOrderOutputs x ON x.Id = g.OutputId
JOIN master.Products p ON p.Id = g.ComponentProductId
LEFT JOIN inventory.Lots ol ON ol.Id = g.OutputLotId
LEFT JOIN inventory.Lots cl ON cl.Id = g.ComponentLotId
WHERE g.WorkOrderId = @id
GROUP BY x.BatchNo, ol.LotNumber, p.Code, p.Name, cl.LotNumber, cl.ExpiryDate
ORDER BY x.BatchNo, p.Code, cl.LotNumber;", p, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<KitWoHead>();
        if (head is null) return null;
        head.Created = Utc(head.Created); head.Due = Utc(head.Due); head.Released = Utc(head.Released); head.Started = Utc(head.Started);
        head.Completed = Utc(head.Completed); head.Cancelled = Utc(head.Cancelled);
        var d = new KitWoDetail { Head = head, Lines = (await m.ReadAsync<KitWoLine>()).ToList(), Outputs = (await m.ReadAsync<KitWoOutput>()).ToList(), Trace = (await m.ReadAsync<KitWoTrace>()).ToList() };
        foreach (var o in d.Outputs) o.At = Utc(o.At);
        return d;
    }

    public async Task<IReadOnlyList<KitPickRow>> KitsAsync(Guid warehouseId, string? search, CancellationToken ct = default)
    {
        var q = Blank(search);
        var rows = await _db.QueryAsync<KitPickRow>(new CommandDefinition(@"
SELECT TOP (30) k.Id, k.Code, k.Name, k.OwnerId, o.Code Owner, b.Id BomId, b.VersionNo Version, st.Code Station,
       " + string.Format(FreeSql, "k.Id", "k.OwnerId") + @" OnHand
FROM master.Products k
JOIN master.ProductBoms b ON b.KitProductId = k.Id AND b.Status = 'Active'
JOIN master.Owners o ON o.Id = k.OwnerId
LEFT JOIN master.Locations st ON st.Id = b.DefaultStationLocationId
WHERE k.KitType = 'Assembled' AND k.Status = 'Active'
  AND (@q IS NULL OR k.Code LIKE @like OR k.Name LIKE @like OR o.Code = @q
       OR EXISTS (SELECT 1 FROM master.ProductBarcodes pb WHERE pb.ProductId = k.Id AND pb.Barcode = @q))
ORDER BY k.Code;", new { q, like = $"%{q}%", wh = warehouseId }, cancellationToken: ct));
        var list = rows.ToList();
        foreach (var k in list)
        {
            var comps = await ComponentsAsync(warehouseId, k.Id, ct);
            k.Buildable = comps.Count == 0 ? 0 : comps.Min(c => Math.Floor(c.Avail / c.Per));
        }
        return list;
    }

    public async Task<IReadOnlyList<KitComponent>> ComponentsAsync(Guid warehouseId, Guid kitProductId, CancellationToken ct = default)
    {
        // Virtual sub-kits have no stock of their own: explode them to their parts (one level, rule of step 1).
        var rows = await _db.QueryAsync<KitComponent>(new CommandDefinition(@"
WITH b AS (
    SELECT l.LineNumber, l.ComponentProductId, l.QtyBase / pb.YieldQtyBase Per, l.ScrapPct, l.IsPackaging, pb.OwnerId
    FROM master.ProductBoms pb JOIN master.ProductBomLines l ON l.BomId = pb.Id
    WHERE pb.KitProductId = @kit AND pb.Status = 'Active'),
x AS (
    SELECT b.LineNumber * 1000 Ord, b.ComponentProductId ProductId, b.Per, b.ScrapPct, b.IsPackaging, CAST(NULL AS UNIQUEIDENTIFIER) FromKitProductId, b.OwnerId
    FROM b JOIN master.Products c ON c.Id = b.ComponentProductId WHERE c.KitType <> 'Virtual'
    UNION ALL
    SELECT b.LineNumber * 1000 + vl.LineNumber, vl.ComponentProductId, b.Per * vl.QtyBase / vb.YieldQtyBase,
           ((1 + b.ScrapPct / 100) * (1 + vl.ScrapPct / 100) - 1) * 100, vl.IsPackaging, b.ComponentProductId, b.OwnerId
    FROM b JOIN master.Products c ON c.Id = b.ComponentProductId AND c.KitType = 'Virtual'
    JOIN master.ProductBoms vb ON vb.KitProductId = c.Id AND vb.Status = 'Active'
    JOIN master.ProductBomLines vl ON vl.BomId = vb.Id)
SELECT x.ProductId, p.Code Sku, p.Name, p.BaseUomId UomId, u.Code Uom, CAST(x.Per AS DECIMAL(18,6)) Per, CAST(x.ScrapPct AS DECIMAL(9,4)) ScrapPct, x.IsPackaging, x.FromKitProductId, sk.Code SubKit,
       " + string.Format(FreeSql, "x.ProductId", "x.OwnerId") + @" Avail
FROM x
JOIN master.Products p ON p.Id = x.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
LEFT JOIN master.Products sk ON sk.Id = x.FromKitProductId
ORDER BY x.Ord;", new { wh = warehouseId, kit = kitProductId }, cancellationToken: ct));
        return rows.ToList();
    }
}
