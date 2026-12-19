using Dapper;

namespace WMS.DAL.Repositories.Inventory.Kitting;

// Kitting v2 step 4: pick parts to the kitting station (migration 161). One pick row = one live reservation whose
// stock still sits outside the station; a pick moves it there and the reservation follows the stock row.
public sealed class KitPartPickRow
{
    public Guid AllocId { get; set; }
    public Guid LineId { get; set; }
    public int LineNo { get; set; }
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Tracking { get; set; }
    public string From { get; set; } = "";       // bin it is picked from (kept after the pick)
    public string? LotNo { get; set; }
    public string? Uom { get; set; }
    public decimal Qty { get; set; }              // still reserved (not consumed)
    public bool Picked { get; set; }              // stock is at the station
}

public sealed class KitPickQueueRow
{
    public Guid Id { get; set; }
    public string WoNumber { get; set; } = "";
    public string KitCode { get; set; } = "";
    public decimal PlannedQty { get; set; }
    public string Station { get; set; } = "";
    public int Priority { get; set; }
    public int Todo { get; set; }                 // reservations still to pick
    public DateTime? ReleasedAt { get; set; }
}

internal sealed partial class KitWorkOrderRepository
{
    public async Task<IReadOnlyList<KitPartPickRow>> PickListAsync(Guid warehouseId, Guid woId, CancellationToken ct = default) =>
        (await _db.QueryAsync<KitPartPickRow>(new CommandDefinition(@"
SELECT a.Id AllocId, l.Id LineId, l.[LineNo], l.ProductId, p.Code Sku, p.Name, p.TrackingMethod Tracking,
       ISNULL(pf.Code, loc.Code) [From], lot.LotNumber LotNo, u.Code Uom, a.Qty - a.ConsumedQty Qty,
       CAST(CASE WHEN s.LocationId = w.StationLocationId THEN 1 ELSE 0 END AS BIT) Picked
FROM inventory.KitWorkOrders w
JOIN inventory.KitWorkOrderLines l ON l.WorkOrderId = w.Id
JOIN inventory.KitWorkOrderAllocations a ON a.WorkOrderLineId = l.Id AND a.Status = 'Active' AND a.Qty > a.ConsumedQty
JOIN inventory.Stock s ON s.Id = a.StockId
JOIN master.Locations loc ON loc.Id = s.LocationId
LEFT JOIN master.Locations pf ON pf.Id = a.PickedFromLocationId
JOIN master.Products p ON p.Id = l.ProductId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
WHERE w.Id = @woId AND w.WarehouseId = @wh AND w.WoType = 'Assemble'
ORDER BY Picked, [From], p.Code;", new { woId, wh = warehouseId }, cancellationToken: ct))).ToList();

    public async Task<IReadOnlyList<KitPickQueueRow>> PickQueueAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<KitPickQueueRow>(new CommandDefinition(@"
SELECT w.Id, w.WoNumber, k.Code KitCode, w.PlannedQty, st.Code Station, CAST(w.Priority AS INT) Priority, x.Todo, w.ReleasedAt
FROM inventory.KitWorkOrders w
JOIN master.Products k ON k.Id = w.KitProductId
JOIN master.Locations st ON st.Id = w.StationLocationId
CROSS APPLY (SELECT COUNT(*) Todo FROM inventory.KitWorkOrderLines l
             JOIN inventory.KitWorkOrderAllocations a ON a.WorkOrderLineId = l.Id AND a.Status = 'Active' AND a.Qty > a.ConsumedQty
             JOIN inventory.Stock s ON s.Id = a.StockId
             WHERE l.WorkOrderId = w.Id AND s.LocationId <> w.StationLocationId) x
WHERE w.WarehouseId = @wh AND w.WoType = 'Assemble' AND w.Status IN ('Released','Picking','InProgress') AND x.Todo > 0
ORDER BY w.Priority, w.ReleasedAt, w.WoNumber;", new { wh = warehouseId }, cancellationToken: ct))).ToList();

    // The reservation follows its stock to the station: whole remainder -> repoint; part -> split off a new reservation.
    public Task MoveAllocAsync(Guid allocId, Guid toStockId, decimal qty, Guid fromLocationId, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
DECLARE @left DECIMAL(18,4), @line UNIQUEIDENTIFIER;
SELECT @left = Qty - ConsumedQty, @line = WorkOrderLineId FROM inventory.KitWorkOrderAllocations WITH (UPDLOCK) WHERE Id = @allocId AND Status = 'Active';
IF @left IS NULL OR @qty > @left THROW 50020, N'การจองเปลี่ยนไปแล้ว ลองเปิดใหม่', 1;
IF @qty = @left AND NOT EXISTS (SELECT 1 FROM inventory.KitWorkOrderAllocations WHERE Id = @allocId AND ConsumedQty > 0)
    UPDATE inventory.KitWorkOrderAllocations SET StockId = @toStockId, PickedFromLocationId = ISNULL(PickedFromLocationId, @from),
        PickedAt = SYSUTCDATETIME(), PickedBy = @userId WHERE Id = @allocId;
ELSE
BEGIN
    UPDATE inventory.KitWorkOrderAllocations SET Qty = Qty - @qty,
        Status = CASE WHEN ConsumedQty >= Qty - @qty THEN 'Consumed' ELSE Status END,
        ClosedAt = CASE WHEN ConsumedQty >= Qty - @qty THEN SYSUTCDATETIME() ELSE ClosedAt END
    WHERE Id = @allocId;
    INSERT inventory.KitWorkOrderAllocations (Id, WorkOrderLineId, StockId, Qty, AllocatedBy, PickedFromLocationId, PickedAt, PickedBy)
    VALUES (NEWID(), @line, @toStockId, @qty, @userId, @from, SYSUTCDATETIME(), @userId);
END", new { allocId, toStockId, qty, from = fromLocationId, userId }, cancellationToken: ct));
}
