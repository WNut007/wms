using Dapper;

namespace WMS.DAL.Repositories.Inventory.Kitting;

internal sealed partial class KitWorkOrderRepository
{
    private async Task<Guid?> LocAsync(Guid warehouseId, string? code, string what, CancellationToken ct)
    {
        code = Blank(code)?.ToUpperInvariant();
        if (code is null) return null;
        return await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT Id FROM master.Locations WHERE WarehouseId = @wh AND Code = @code AND IsActive = 1",
            new { wh = warehouseId, code }, cancellationToken: ct))
            ?? throw new ArgumentException($"ไม่พบ{what} {code} ในคลังนี้");
    }

    // New order or edit of a Draft. Lines are re-snapshotted from the kit's Active BOM every save while Draft.
    public async Task<Guid> SaveAsync(Guid warehouseId, Guid? id, KitWoSave s, Guid? userId, CancellationToken ct = default)
    {
        if (s.Planned <= 0) throw new ArgumentException("จำนวนชุดต้องมากกว่า 0");
        if (s.Prio is < 1 or > 3) throw new ArgumentException("ความด่วนไม่ถูกต้อง");
        var station = await LocAsync(warehouseId, s.Station, "สถานีประกอบ", ct);
        var output = await LocAsync(warehouseId, s.OutputLoc, "ตำแหน่งเก็บชุดที่เสร็จ", ct);
        Guid kitId; string type;
        if (id is { } existing)
        {
            var cur = await _db.QuerySingleOrDefaultAsync<(string Status, Guid KitProductId, string WoType)?>(new CommandDefinition(
                "SELECT Status, KitProductId, WoType FROM inventory.KitWorkOrders WHERE Id = @id AND WarehouseId = @wh", new { id = existing, wh = warehouseId }, cancellationToken: ct))
                ?? throw new InvalidOperationException("ไม่พบใบงาน");
            if (cur.Status != "Draft") throw new InvalidOperationException("แก้ได้เฉพาะใบงานที่ยังเป็นร่าง");
            kitId = cur.KitProductId; type = cur.WoType;   // kit and type are fixed once saved
        }
        else
        {
            type = s.Type == "Disassemble" ? "Disassemble" : "Assemble";
            kitId = s.KitProductId ?? throw new ArgumentException(type == "Disassemble" ? "เลือกชุดสินค้าที่จะแยก" : "เลือกชุดสินค้าที่จะประกอบ");
        }
        if (type == "Disassemble" && s.Planned != Math.Floor(s.Planned)) throw new ArgumentException("จำนวนชุดที่จะแยกต้องเป็นจำนวนเต็ม");

        var kit = await _db.QuerySingleOrDefaultAsync<(Guid OwnerId, Guid BaseUomId, string KitType, Guid? BomId)?>(new CommandDefinition(@"
SELECT k.OwnerId, k.BaseUomId, k.KitType, b.Id BomId FROM master.Products k
LEFT JOIN master.ProductBoms b ON b.KitProductId = k.Id AND b.Status = 'Active' WHERE k.Id = @kitId", new { kitId }, cancellationToken: ct))
            ?? throw new ArgumentException("ไม่พบชุดสินค้า");
        if (kit.KitType != "Assembled") throw new ArgumentException("ใบงานประกอบ / แยกชุดใช้ได้กับชุดแบบประกอบจริง (Assembled) เท่านั้น");
        if (kit.BomId is null) throw new ArgumentException("ชุดนี้ยังไม่มี BOM ที่ใช้งาน");
        var comps = await ComponentsAsync(warehouseId, kitId, ct);
        if (comps.Count == 0) throw new ArgumentException("BOM ของชุดนี้ไม่มีชิ้นส่วน");

        var p = new { id = id ?? Guid.NewGuid(), wh = warehouseId, owner = kit.OwnerId, kitId, bom = kit.BomId, uom = kit.BaseUomId, planned = s.Planned,
            station, output, lot = Blank(s.LotNo), exp = s.Expiry?.Date, due = s.Due, prio = s.Prio, note = Blank(s.Note), user = userId,
            type, prefix = (type == "Disassemble" ? "DKT-" : "KIT-") + DateTime.UtcNow.AddHours(7).ToString("yyMM") + "-" };
        using var tx = Open();
        if (id is null)
            await _db.ExecuteAsync(new CommandDefinition(@"
DECLARE @n INT = ISNULL((SELECT MAX(CAST(RIGHT(WoNumber, 4) AS INT)) FROM inventory.KitWorkOrders WITH (UPDLOCK, HOLDLOCK) WHERE WoNumber LIKE @prefix + '%'), 0) + 1;
INSERT inventory.KitWorkOrders (Id, WoNumber, WoType, Status, OwnerId, WarehouseId, KitProductId, BomId, UomId, PlannedQty, StationLocationId, OutputLocationId,
    OutputLotNo, OutputExpiry, DueAt, Priority, Notes, CreatedBy)
VALUES (@id, @prefix + RIGHT('000' + CAST(@n AS VARCHAR(4)), 4), @type, 'Draft', @owner, @wh, @kitId, @bom, @uom, @planned, @station, @output,
    @lot, @exp, @due, @prio, @note, @user);", p, tx, cancellationToken: ct));
        else
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrders SET BomId = @bom, UomId = @uom, PlannedQty = @planned, StationLocationId = @station, OutputLocationId = @output,
    OutputLotNo = @lot, OutputExpiry = @exp, DueAt = @due, Priority = @prio, Notes = @note, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE Id = @id AND Status = 'Draft';
DELETE FROM inventory.KitWorkOrderLines WHERE WorkOrderId = @id;", p, tx, cancellationToken: ct));
        var no = 0;
        // de-kit: line 0 = the kit taken apart (the one reserved input), lines 1..n = parts expected back (no scrap allowance)
        if (type == "Disassemble")
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.KitWorkOrderLines (Id, WorkOrderId, [LineNo], ProductId, UomId, QtyPerKit, RequiredQty, IsPackaging, CreatedBy)
VALUES (NEWID(), @wo, 0, @kitId, @uom, 1, @planned, 0, @user);", new { wo = p.id, kitId, uom = kit.BaseUomId, planned = s.Planned, user = userId }, tx, cancellationToken: ct));
        foreach (var c in comps)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.KitWorkOrderLines (Id, WorkOrderId, [LineNo], ProductId, UomId, FromKitProductId, QtyPerKit, RequiredQty, IsPackaging, CreatedBy)
VALUES (NEWID(), @wo, @no, @pid, @uom, @sub, @per, @req, @pkg, @user);",
                new { wo = p.id, no = ++no, pid = c.ProductId, uom = c.UomId, sub = c.FromKitProductId, per = c.Per, req = type == "Disassemble" ? Math.Round(c.Per * s.Planned, 4, MidpointRounding.AwayFromZero) : KitComponent.Required(c.Per, c.ScrapPct, s.Planned), pkg = c.IsPackaging, user = userId },
                tx, cancellationToken: ct));
        tx.Commit();
        return p.id;
    }

    private System.Data.IDbTransaction Open()
    {
        if (_db.State != System.Data.ConnectionState.Open) _db.Open();
        return _db.BeginTransaction();
    }

    public async Task<KitWoWork?> GetWorkAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT w.Id, w.WoNumber, w.WoType, w.Status, w.OwnerId, w.WarehouseId, w.KitProductId, w.UomId, k.Code KitCode, k.TrackingMethod KitTracking, ISNULL(k.ShelfLifeDays, 0) ShelfLifeDays,
       b.ExpiryRule, w.PlannedQty, w.ProducedQty, w.StationLocationId, w.OutputLocationId, w.OutputLotNo, CAST(w.OutputExpiry AS DATETIME2) OutputExpiry
FROM inventory.KitWorkOrders w JOIN master.Products k ON k.Id = w.KitProductId JOIN master.ProductBoms b ON b.Id = w.BomId
WHERE w.Id = @id AND w.WarehouseId = @wh;
SELECT l.Id, l.[LineNo], l.ProductId, p.Code Sku, p.TrackingMethod Tracking, l.UomId, l.QtyPerKit, l.RequiredQty, l.AllocatedQty, l.ConsumedQty, l.ScrapQty
FROM inventory.KitWorkOrderLines l JOIN master.Products p ON p.Id = l.ProductId WHERE l.WorkOrderId = @id ORDER BY l.[LineNo];
SELECT a.Id, a.WorkOrderLineId, a.StockId, a.Qty, a.ConsumedQty, s.LocationId, s.LotId, s.PalletId, s.OwnerId, s.UomId
FROM inventory.KitWorkOrderAllocations a JOIN inventory.KitWorkOrderLines l ON l.Id = a.WorkOrderLineId JOIN inventory.Stock s ON s.Id = a.StockId
WHERE l.WorkOrderId = @id AND a.Status = 'Active' ORDER BY a.AllocatedAt, a.Id;", new { id, wh = warehouseId }, cancellationToken: ct));
        var w = await m.ReadSingleOrDefaultAsync<KitWoWork>();
        if (w is null) return null;
        w.Lines = (await m.ReadAsync<KitWoLineWork>()).ToList();
        var allocs = (await m.ReadAsync<KitWoAllocWork>()).ToList();
        foreach (var l in w.Lines) l.Allocs = allocs.Where(a => a.WorkOrderLineId == l.Id).ToList();
        return w;
    }

    // de-kit: which lot of this part went into the kit lots being taken apart (largest share wins)
    public async Task<Guid?> GenealogyLotAsync(IReadOnlyCollection<Guid> kitLotIds, Guid componentProductId, CancellationToken ct = default) =>
        kitLotIds.Count == 0 ? null : await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(@"
SELECT TOP 1 g.ComponentLotId FROM inventory.KitGenealogy g
WHERE g.OutputLotId IN @kitLotIds AND g.ComponentProductId = @componentProductId AND g.ComponentLotId IS NOT NULL
GROUP BY g.ComponentLotId ORDER BY SUM(g.Qty) DESC;", new { kitLotIds, componentProductId }, cancellationToken: ct));

    public Task AddAllocationAsync(Guid lineId, Guid stockId, decimal qty, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.KitWorkOrderAllocations (Id, WorkOrderLineId, StockId, Qty, AllocatedBy) VALUES (NEWID(), @lineId, @stockId, @qty, @userId);",
            new { lineId, stockId, qty, userId }, cancellationToken: ct));

    public Task ConsumeAllocAsync(Guid allocId, decimal qty, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrderAllocations SET ConsumedQty = ConsumedQty + @qty,
    Status = CASE WHEN ConsumedQty + @qty >= Qty THEN 'Consumed' ELSE Status END,
    ClosedAt = CASE WHEN ConsumedQty + @qty >= Qty THEN SYSUTCDATETIME() ELSE ClosedAt END
WHERE Id = @allocId AND Status = 'Active';", new { allocId, qty }, cancellationToken: ct));

    public Task AddLineQtyAsync(Guid lineId, decimal allocated, decimal consumed, decimal scrap, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrderLines SET AllocatedQty = AllocatedQty + @allocated, ConsumedQty = ConsumedQty + @consumed, ScrapQty = ScrapQty + @scrap,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @lineId;", new { lineId, allocated, consumed, scrap, userId }, cancellationToken: ct));

    public Task<int> InsertOutputAsync(Guid id, Guid woId, decimal qty, Guid? lotId, Guid locationId, Guid stockId, string? note, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(new CommandDefinition(@"
DECLARE @b INT = ISNULL((SELECT MAX(BatchNo) FROM inventory.KitWorkOrderOutputs WITH (UPDLOCK, HOLDLOCK) WHERE WorkOrderId = @woId), 0) + 1;
INSERT inventory.KitWorkOrderOutputs (Id, WorkOrderId, BatchNo, Qty, LotId, LocationId, StockId, Notes, PerformedBy)
VALUES (@id, @woId, @b, @qty, @lotId, @locationId, @stockId, @note, @userId);
SELECT @b;", new { id, woId, qty, lotId, locationId, stockId, note = Blank(note), userId }, cancellationToken: ct));

    // Billing fact (priced later by the Storer's rate card): Quantity = kits, Unit 'Kit', PieceCount = parts per batch
    // (packaging excluded; de-kit counts the parts given back, not the kit line 0). UQ_BillableActivities_IdempotencyKey keeps it once.
    public Task InsertBillingAsync(Guid outputId, string activityType, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
INSERT billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit, PieceCount,
       SourceType, SourceId, SourceNumber, IdempotencyKey, Note, CreatedBy)
SELECT w.OwnerId, w.WarehouseId, @type, CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE), SYSUTCDATETIME(), o.Qty, 'Kit',
       o.Qty * ISNULL((SELECT SUM(l.QtyPerKit) FROM inventory.KitWorkOrderLines l
                       WHERE l.WorkOrderId = w.Id AND l.IsPackaging = 0 AND (w.WoType <> 'Disassemble' OR l.[LineNo] > 0)), 0),
       'KitWorkOrderOutput', o.Id, w.WoNumber, CONCAT('KitWorkOrderOutput:', o.Id, ':', @type), p.Code + N' · รอบ ' + CAST(o.BatchNo AS NVARCHAR(10)), @userId
FROM inventory.KitWorkOrderOutputs o
JOIN inventory.KitWorkOrders w ON w.Id = o.WorkOrderId
JOIN master.Products p ON p.Id = w.KitProductId
WHERE o.Id = @outputId
  AND NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = CONCAT('KitWorkOrderOutput:', o.Id, ':', @type));",
            new { outputId, type = activityType, userId }, cancellationToken: ct));

    public async Task InsertGenealogyAsync(Guid woId, Guid outputId, Guid? outputLotId, IReadOnlyList<KitGenealogyRow> rows, CancellationToken ct = default)
    {
        foreach (var g in rows.GroupBy(r => (r.ComponentProductId, r.ComponentLotId)))
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.KitGenealogy (Id, WorkOrderId, OutputId, OutputLotId, ComponentProductId, ComponentLotId, Qty)
VALUES (NEWID(), @woId, @outputId, @outputLotId, @pid, @lot, @qty);",
                new { woId, outputId, outputLotId, pid = g.Key.ComponentProductId, lot = g.Key.ComponentLotId, qty = g.Sum(x => x.Qty) }, cancellationToken: ct));
    }

    public async Task<bool> AddProducedAsync(Guid id, decimal qty, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrders SET ProducedQty = ProducedQty + @qty, Status = 'InProgress', StartedAt = ISNULL(StartedAt, SYSUTCDATETIME()),
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND Status IN ('Released','Picking','InProgress');", new { id, qty, userId }, cancellationToken: ct)) == 1;

    public async Task<bool> SetReleasedAsync(Guid id, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrders SET Status = 'Released', ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @userId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND Status = 'Draft';", new { id, userId }, cancellationToken: ct)) == 1;

    public async Task<bool> SetCompletedAsync(Guid id, string? note, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrders SET Status = 'Completed', CompletedAt = SYSUTCDATETIME(), CompletedBy = @userId, CloseNote = @note,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND Status IN ('Released','Picking','InProgress');", new { id, note = Blank(note), userId }, cancellationToken: ct)) == 1;

    public async Task<bool> SetCancelledAsync(Guid id, string reason, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.KitWorkOrders SET Status = 'Cancelled', CancelledAt = SYSUTCDATETIME(), CancelledBy = @userId, CancelReason = @reason,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND Status IN ('Draft','Released','Picking') AND ProducedQty = 0;", new { id, reason, userId }, cancellationToken: ct)) == 1;

    // Marks every open reservation of the order Released and takes what was left off the lines' AllocatedQty.
    // The caller has already given the stock back (Stock.QuantityAllocated) inside the same scope.
    public Task<int> ReleaseAllocsAsync(Guid woId, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
UPDATE l SET AllocatedQty = l.AllocatedQty - x.[Left], UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
FROM inventory.KitWorkOrderLines l
JOIN (SELECT a.WorkOrderLineId, SUM(a.Qty - a.ConsumedQty) [Left] FROM inventory.KitWorkOrderAllocations a
      JOIN inventory.KitWorkOrderLines l2 ON l2.Id = a.WorkOrderLineId WHERE l2.WorkOrderId = @woId AND a.Status = 'Active' GROUP BY a.WorkOrderLineId) x
  ON x.WorkOrderLineId = l.Id;
UPDATE a SET Status = 'Released', ClosedAt = SYSUTCDATETIME()
FROM inventory.KitWorkOrderAllocations a JOIN inventory.KitWorkOrderLines l ON l.Id = a.WorkOrderLineId
WHERE l.WorkOrderId = @woId AND a.Status = 'Active';", new { woId, userId }, cancellationToken: ct));
}
