using System.Data;
using System.Text.Json;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Serials;

namespace WMS.DAL.Repositories.Inventory.Kitting;

// Serials inside kitting / de-kitting work orders (migration 160). Scans are Draft rows saved at once; the batch
// (KitWorkOrderService.RecordBatchAsync) applies every Draft of the order in one set-based statement.
// Kinds: Use / Scrap (part into a kit / damaged), Make (kit serial made), Take (kit serial taken apart), Back (part returned).
// Index use: PK (WorkOrderId, ProductId, SerialNo) list / count / apply; UX_KitSerials_Draft one live draft per serial;
// UX_SerialNumbers_Owner_Product_Serial for every lookup by serial text; IX_KitSerials_Serial + IX_KitSerials_Output
// kit serial -> its batch -> part serials (de-kit fill).
public interface IKitSerialRepository
{
    Task<KitSerialTarget?> TargetAsync(Guid warehouseId, Guid woId, string kind, Guid? lineId, CancellationToken ct = default);
    Task<SerialScanResult> AddAsync(KitSerialTarget t, IReadOnlyList<SerialIn> serials, string check, bool checkLocation, bool checkLot,
        bool legacyExempt, string? deviceId, Guid? userId, CancellationToken ct = default);
    Task<int> RemoveAsync(KitSerialTarget t, IReadOnlyList<string>? serials, CancellationToken ct = default);
    Task<IReadOnlyList<KitSerialRow>> ListAsync(Guid woId, string kind, Guid? lineId, CancellationToken ct = default);
    Task<IReadOnlyList<KitSerialCount>> CountsAsync(Guid woId, CancellationToken ct = default);
    Task<int> ApplyAsync(Guid woId, string woNumber, Guid outputId, Guid outLocationId, Guid? kitLotId,
        IReadOnlyDictionary<Guid, Guid?> backLots, Guid? userId, CancellationToken ct = default, IReadOnlyDictionary<Guid, int>? useLimits = null);
    Task<int> DropDraftsAsync(Guid woId, CancellationToken ct = default);
}

public interface IKitSerialRepositoryFactory { IKitSerialRepository For(Guid tenantId); }

public sealed class KitSerialRepositoryFactory : IKitSerialRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public KitSerialRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IKitSerialRepository For(Guid tenantId) => new KitSerialRepository(_cf.CreateConnection(tenantId));
}

public sealed class KitSerialTarget
{
    public Guid WoId { get; set; }
    public string WoNumber { get; set; } = "";
    public string WoType { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid? LineId { get; set; }
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Kind { get; set; } = "";
    public decimal? Cap { get; set; }               // most serials this line + kind can hold now (null = no cap)
    public string? Locs { get; set; }               // JSON ids: locations of the live reservation (strict location check)
    public string? Lots { get; set; }               // JSON ids: reserved lots (strict lot check)
    public int Count { get; set; }
}

public sealed class KitSerialRow
{
    public string Sn { get; set; } = "";
    public string? W { get; set; }
    public DateTime At { get; set; }
}

public sealed class KitSerialCount
{
    public Guid? LineId { get; set; }
    public string Kind { get; set; } = "";
    public int Count { get; set; }
}

internal sealed class KitSerialRepository : IKitSerialRepository
{
    private readonly IDbConnection _db;
    public KitSerialRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object args, CancellationToken ct) => new(sql, args, commandTimeout: 120, cancellationToken: ct);

    // Kit serials (Make on an assemble order) carry no line: the kit product of the order.
    public Task<KitSerialTarget?> TargetAsync(Guid warehouseId, Guid woId, string kind, Guid? lineId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<KitSerialTarget?>(Cmd(@"
SELECT w.Id WoId, w.WoNumber, w.WoType, w.Status, w.OwnerId, l.Id LineId, COALESCE(l.ProductId, w.KitProductId) ProductId, p.Code Sku, @kind Kind,
    CASE @kind
        WHEN 'Use'  THEN CEILING(l.QtyPerKit * (w.PlannedQty - w.ProducedQty))
        WHEN 'Back' THEN CEILING(l.QtyPerKit * (w.PlannedQty - w.ProducedQty))
        WHEN 'Make' THEN w.PlannedQty - w.ProducedQty
        WHEN 'Take' THEN w.PlannedQty - w.ProducedQty
        ELSE NULL END Cap,
    (SELECT DISTINCT x.id FROM inventory.KitWorkOrderAllocations a JOIN inventory.Stock s ON s.Id = a.StockId
     CROSS APPLY (VALUES (s.LocationId), (a.PickedFromLocationId)) x (id)     -- picked to the station: the bin it came from still counts
     WHERE a.WorkOrderLineId = l.Id AND a.Status = 'Active' AND x.id IS NOT NULL FOR JSON PATH) Locs,
    (SELECT DISTINCT s.LotId id FROM inventory.KitWorkOrderAllocations a JOIN inventory.Stock s ON s.Id = a.StockId
     WHERE a.WorkOrderLineId = l.Id AND a.Status = 'Active' AND s.LotId IS NOT NULL FOR JSON PATH) Lots,
    (SELECT COUNT(*) FROM inventory.KitSerials k WHERE k.WorkOrderId = w.Id AND k.Status = 'Draft' AND k.Kind = @kind
        AND ((l.Id IS NULL AND k.WorkOrderLineId IS NULL) OR k.WorkOrderLineId = l.Id)) [Count]
FROM inventory.KitWorkOrders w
LEFT JOIN inventory.KitWorkOrderLines l ON l.WorkOrderId = w.Id AND l.Id = @lineId
JOIN master.Products p ON p.Id = COALESCE(l.ProductId, w.KitProductId)
WHERE w.Id = @woId AND w.WarehouseId = @wh AND (@lineId IS NULL OR l.Id IS NOT NULL);",
            new { wh = warehouseId, woId, kind = new DbString { Value = kind, IsAnsi = true, Length = 5 }, lineId }, ct));

    private static string Json(IEnumerable<SerialIn> s) => JsonSerializer.Serialize(s.Select(x => new { s = x.SerialNo }));

    public async Task<SerialScanResult> AddAsync(KitSerialTarget t, IReadOnlyList<SerialIn> serials, string check, bool checkLocation, bool checkLot,
        bool legacyExempt, string? deviceId, Guid? userId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #in (SerialNo NVARCHAR(100) NOT NULL PRIMARY KEY, Seq INT NOT NULL, SerialId UNIQUEIDENTIFIER NULL, Status VARCHAR(12) NULL,
    CycleNo INT NULL, Loc UNIQUEIDENTIFIER NULL, Lot UNIQUEIDENTIFIER NULL, Warning NVARCHAR(200) NULL, Err NVARCHAR(200) NULL, Done BIT NOT NULL DEFAULT 0);
INSERT #in (SerialNo, Seq) SELECT j.s, MIN(CAST(j.[key] AS INT)) FROM OPENJSON(@json) j0
CROSS APPLY (SELECT j0.[key], JSON_VALUE(j0.value, '$.s') AS s) j GROUP BY j.s;
DECLARE @locs TABLE (id UNIQUEIDENTIFIER PRIMARY KEY); INSERT @locs SELECT DISTINCT id FROM OPENJSON(@locsJson) WITH (id UNIQUEIDENTIFIER '$.id');
DECLARE @lots TABLE (id UNIQUEIDENTIFIER PRIMARY KEY); INSERT @lots SELECT DISTINCT id FROM OPENJSON(@lotsJson) WITH (id UNIQUEIDENTIFIER '$.id');

BEGIN TRAN;
-- same order: already scanned (same line + kind = re-send) or scanned under another line / kind
UPDATE i SET Done = CASE WHEN k.Kind = @kind AND ISNULL(k.WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000') THEN 1 ELSE 0 END,
    Err = CASE WHEN k.Kind = @kind AND ISNULL(k.WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000') THEN NULL
               WHEN k.Status = 'Done' THEN N'ใช้ในใบงานนี้ไปแล้ว (รอบก่อน)'
               ELSE N'ยิงแล้วในใบงานนี้ (' + CASE k.Kind WHEN 'Scrap' THEN N'เป็นของเสีย' WHEN 'Use' THEN N'เป็นของใช้' ELSE k.Kind END + N')' END
FROM #in i JOIN inventory.KitSerials k WITH (UPDLOCK, HOLDLOCK) ON k.WorkOrderId = @woId AND k.ProductId = @productId AND k.SerialNo = i.SerialNo;

UPDATE i SET Err = N'อยู่ในใบงาน ' + w.WoNumber + N' แล้ว'
FROM #in i JOIN inventory.KitSerials k WITH (UPDLOCK, HOLDLOCK) ON k.OwnerId = @ownerId AND k.ProductId = @productId AND k.SerialNo = i.SerialNo AND k.Status = 'Draft'
JOIN inventory.KitWorkOrders w ON w.Id = k.WorkOrderId
WHERE i.Done = 0 AND i.Err IS NULL AND k.WorkOrderId <> @woId;

UPDATE i SET SerialId = s.Id, Status = s.Status, CycleNo = s.CycleNo, Loc = s.CurrentLocationId, Lot = s.LotId
FROM #in i JOIN inventory.SerialNumbers s ON s.OwnerId = @ownerId AND s.ProductId = @productId AND s.SerialNo = i.SerialNo;

IF @kind IN ('Use','Scrap','Take')
BEGIN
    UPDATE #in SET Err = CASE
            WHEN Status IN ('Picked','Packed','Allocated') THEN N'Serial สถานะ ' + Status + N' ใช้ไม่ได้'
            WHEN Status = 'InKit' THEN N'Serial นี้ประกอบอยู่ในชุดอื่นแล้ว'
            WHEN Status = 'Dismantled' THEN N'Serial ชุดนี้ถูกแยกไปแล้ว'
            WHEN Status IN ('Blocked','Scrapped','Quarantine') THEN N'Serial ถูกระงับ (' + Status + N')'
            WHEN @check = 'Strict' AND Status IN ('Shipped','Returned') THEN N'Serial ไม่อยู่ในสต็อก (สถานะ ' + Status + N')'
            WHEN @check = 'Strict' AND @checkLocation = 1 AND EXISTS (SELECT 1 FROM @locs) AND (Loc IS NULL OR Loc NOT IN (SELECT id FROM @locs))
                THEN N'Serial ไม่ได้อยู่ที่ตำแหน่งที่จองไว้'
            WHEN @check = 'Strict' AND @checkLot = 1 AND EXISTS (SELECT 1 FROM @lots) AND (Lot IS NULL OR Lot NOT IN (SELECT id FROM @lots))
                THEN N'Serial อยู่คนละ Lot กับที่จองไว้'
            ELSE NULL END,
        Warning = CASE
            WHEN Status IN ('Shipped','Returned') THEN N'ไม่อยู่ในสต็อก (สถานะ ' + Status + N')'
            WHEN @check = 'Warn' AND @checkLocation = 1 AND EXISTS (SELECT 1 FROM @locs) AND (Loc IS NULL OR Loc NOT IN (SELECT id FROM @locs)) THEN N'คนละตำแหน่งกับที่จองไว้'
            ELSE NULL END
    WHERE SerialId IS NOT NULL AND Done = 0 AND Err IS NULL;
    UPDATE #in SET Err = N'ไม่พบ Serial นี้ในสต็อก' WHERE SerialId IS NULL AND Done = 0 AND Err IS NULL AND @check = 'Strict' AND @legacy = 0;
    UPDATE #in SET Warning = N'ของเดิมก่อนเปิด Serial · ลงทะเบียนให้ตอนบันทึก' WHERE SerialId IS NULL AND Done = 0 AND Err IS NULL AND @check = 'Strict' AND @legacy = 1;
    UPDATE #in SET Warning = N'ไม่เคยรับเข้า · ลงทะเบียนให้ตอนบันทึก' WHERE SerialId IS NULL AND Done = 0 AND Err IS NULL AND @check <> 'Strict';
END
ELSE IF @kind = 'Make'
    UPDATE #in SET
        Err = CASE WHEN Status IN ('Shipped','Returned','Dismantled') THEN NULL ELSE N'มี Serial นี้แล้ว (สถานะ ' + Status + N')' END,
        Warning = CASE WHEN Status IN ('Shipped','Returned','Dismantled') THEN N'เคยใช้แล้ว เริ่มรอบที่ ' + CAST(CycleNo + 1 AS NVARCHAR(10)) END
    WHERE SerialId IS NOT NULL AND Done = 0 AND Err IS NULL;
ELSE IF @kind = 'Back'
BEGIN
    UPDATE #in SET
        Err = CASE WHEN Status = 'InKit' THEN NULL
                   WHEN Status IN ('Shipped','Returned','Dismantled','Scrapped') AND @check <> 'Strict' THEN NULL
                   ELSE N'Serial นี้ไม่ได้อยู่ในชุด (สถานะ ' + Status + N')' END,
        Warning = CASE WHEN Status = 'InKit' THEN NULL ELSE N'ไม่ได้มาจากชุด (สถานะ ' + Status + N')' END
    WHERE SerialId IS NOT NULL AND Done = 0 AND Err IS NULL;
    UPDATE #in SET Err = N'ไม่พบ Serial นี้ (ไม่ได้มาจากชุด)' WHERE SerialId IS NULL AND Done = 0 AND Err IS NULL AND @check = 'Strict' AND @legacy = 0;
    UPDATE #in SET Warning = N'ไม่เคยรับเข้า · ลงทะเบียนให้ตอนบันทึก' WHERE SerialId IS NULL AND Done = 0 AND Err IS NULL AND (@check <> 'Strict' OR @legacy = 1);
END

-- quantity cap: never more serials than this line + kind can still take
IF @cap IS NOT NULL
BEGIN
    DECLARE @have INT = (SELECT COUNT(*) FROM inventory.KitSerials WITH (UPDLOCK, HOLDLOCK) WHERE WorkOrderId = @woId AND Status = 'Draft' AND Kind = @kind
        AND ISNULL(WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000'));
    DECLARE @room INT = CAST(@cap AS INT) - @have;
    WITH n AS (SELECT SerialNo, ROW_NUMBER() OVER (ORDER BY Seq) rn FROM #in WHERE Done = 0 AND Err IS NULL)
    UPDATE i SET Err = N'เกินจำนวนที่เหลือ (' + CAST(CAST(@cap AS INT) AS NVARCHAR(10)) + N')' FROM #in i JOIN n ON n.SerialNo = i.SerialNo WHERE n.rn > @room;
END

INSERT inventory.KitSerials (WorkOrderId, ProductId, SerialNo, OwnerId, WorkOrderLineId, Kind, Status, SerialId, Warning, DeviceId, ScannedBy)
SELECT @woId, @productId, i.SerialNo, @ownerId, @lineId, @kind, 'Draft', i.SerialId, i.Warning, @deviceId, @userId FROM #in i WHERE i.Done = 0 AND i.Err IS NULL;
DECLARE @saved INT = @@ROWCOUNT;

-- de-kit: a kit serial from a one-kit batch brings its part serials back by itself
DECLARE @filled INT = 0;
IF @kind = 'Take'
BEGIN
    INSERT inventory.KitSerials (WorkOrderId, ProductId, SerialNo, OwnerId, WorkOrderLineId, Kind, Status, SerialId, Warning, DeviceId, ScannedBy)
    SELECT @woId, ps.ProductId, ps.SerialNo, ps.OwnerId, pl.Id, 'Back', 'Draft', ps.Id, N'จากชุด ' + i.SerialNo, @deviceId, @userId
    FROM #in i
    JOIN inventory.KitSerials mk ON mk.SerialId = i.SerialId AND mk.Kind = 'Make' AND mk.Status = 'Done'
    JOIN inventory.KitWorkOrderOutputs o ON o.Id = mk.OutputId AND o.Qty = 1
    JOIN inventory.KitSerials u ON u.OutputId = o.Id AND u.Kind = 'Use'
    JOIN inventory.SerialNumbers ps ON ps.Id = u.SerialId AND ps.Status = 'InKit'
    CROSS APPLY (SELECT TOP 1 l.Id FROM inventory.KitWorkOrderLines l WHERE l.WorkOrderId = @woId AND l.ProductId = ps.ProductId AND l.[LineNo] > 0 ORDER BY l.[LineNo]) pl
    WHERE i.Done = 0 AND i.Err IS NULL
      AND NOT EXISTS (SELECT 1 FROM inventory.KitSerials x WHERE x.OwnerId = ps.OwnerId AND x.ProductId = ps.ProductId AND x.SerialNo = ps.SerialNo AND x.Status = 'Draft');
    SET @filled = @@ROWCOUNT;
END
COMMIT;

SELECT @saved AS Saved, (SELECT COUNT(*) FROM #in WHERE Done = 1) AS Already,
    (SELECT COUNT(*) FROM inventory.KitSerials WHERE WorkOrderId = @woId AND Status = 'Draft' AND Kind = @kind
        AND ISNULL(WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000')) AS [Count];
SELECT SerialNo, Err FROM #in WHERE Err IS NOT NULL ORDER BY Seq;
SELECT SerialNo + N': ' + Warning FROM #in WHERE Err IS NULL AND Done = 0 AND Warning IS NOT NULL
UNION ALL SELECT N'เติม Serial ชิ้นส่วนจากชุดให้ ' + CAST(@filled AS NVARCHAR(10)) + N' ตัว' WHERE @filled > 0;",
            new
            {
                json = Json(serials), woId = t.WoId, lineId = t.LineId, productId = t.ProductId, ownerId = t.OwnerId,
                kind = new DbString { Value = t.Kind, IsAnsi = true, Length = 5 }, cap = t.Cap, locsJson = t.Locs ?? "[]", lotsJson = t.Lots ?? "[]",
                check, checkLocation, checkLot, legacy = legacyExempt, deviceId, userId,
            }, ct));
        var r = await grid.ReadSingleAsync<SerialScanResult>();
        r.Rejected = (await grid.ReadAsync<(string SerialNo, string Err)>()).Select(x => new SerialReject(x.SerialNo, x.Err)).ToList();
        r.Warnings = (await grid.ReadAsync<string>()).ToList();
        return r;
    }

    public Task<int> RemoveAsync(KitSerialTarget t, IReadOnlyList<string>? serials, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd(@"
DELETE FROM inventory.KitSerials WHERE WorkOrderId = @woId AND ProductId = @productId AND Status = 'Draft' AND Kind = @kind
  AND ISNULL(WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000')
  AND (@json IS NULL OR SerialNo IN (SELECT value FROM OPENJSON(@json)));",
            new { woId = t.WoId, productId = t.ProductId, lineId = t.LineId, kind = new DbString { Value = t.Kind, IsAnsi = true, Length = 5 },
                json = serials is null ? null : JsonSerializer.Serialize(serials) }, ct));

    public async Task<IReadOnlyList<KitSerialRow>> ListAsync(Guid woId, string kind, Guid? lineId, CancellationToken ct = default) =>
        (await _db.QueryAsync<KitSerialRow>(Cmd(@"
SELECT SerialNo Sn, Warning W, ScannedAt At FROM inventory.KitSerials
WHERE WorkOrderId = @woId AND Status = 'Draft' AND Kind = @kind
  AND ISNULL(WorkOrderLineId, '00000000-0000-0000-0000-000000000000') = ISNULL(@lineId, '00000000-0000-0000-0000-000000000000')
ORDER BY ScannedAt DESC;", new { woId, kind = new DbString { Value = kind, IsAnsi = true, Length = 5 }, lineId }, ct))).AsList();

    public async Task<IReadOnlyList<KitSerialCount>> CountsAsync(Guid woId, CancellationToken ct = default) =>
        (await _db.QueryAsync<KitSerialCount>(Cmd(@"
SELECT WorkOrderLineId LineId, Kind, COUNT(*) [Count] FROM inventory.KitSerials
WHERE WorkOrderId = @woId AND Status = 'Draft' GROUP BY WorkOrderLineId, Kind;", new { woId }, ct))).AsList();

    // Every Draft of the order becomes Done for this batch, except part serials scanned ahead (at pick): useLimits caps the
    // Use drafts per line (oldest scans first), the rest stay Draft for the next batch.
    // Throws (50010) when a serial was taken elsewhere since the scan.
    public Task<int> ApplyAsync(Guid woId, string woNumber, Guid outputId, Guid outLocationId, Guid? kitLotId,
        IReadOnlyDictionary<Guid, Guid?> backLots, Guid? userId, CancellationToken ct = default, IReadOnlyDictionary<Guid, int>? useLimits = null) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
DECLARE @bl TABLE (LineId UNIQUEIDENTIFIER PRIMARY KEY, LotId UNIQUEIDENTIFIER NULL);
INSERT @bl SELECT l, lot FROM OPENJSON(@backLots) WITH (l UNIQUEIDENTIFIER '$.l', lot UNIQUEIDENTIFIER '$.lot');
DECLARE @ul TABLE (LineId UNIQUEIDENTIFIER PRIMARY KEY, N INT NOT NULL);
INSERT @ul SELECT l, n FROM OPENJSON(@useLimits) WITH (l UNIQUEIDENTIFIER '$.l', n INT '$.n');

-- serials registered by someone else after the scan (receive / another order) are picked up by text
UPDATE k SET SerialId = s.Id FROM inventory.KitSerials k
JOIN inventory.SerialNumbers s ON s.OwnerId = k.OwnerId AND s.ProductId = k.ProductId AND s.SerialNo = k.SerialNo
WHERE k.WorkOrderId = @woId AND k.Status = 'Draft' AND k.SerialId IS NULL;

CREATE TABLE #k (SerialId UNIQUEIDENTIFIER PRIMARY KEY, Kind VARCHAR(5) NOT NULL, IsNew BIT NOT NULL, FromStatus VARCHAR(12) NULL, ToStatus VARCHAR(12) NOT NULL,
    CycleNo INT NOT NULL, Loc UNIQUEIDENTIFIER NULL, Lot UNIQUEIDENTIFIER NULL, OwnerId UNIQUEIDENTIFIER NOT NULL, ProductId UNIQUEIDENTIFIER NOT NULL,
    SerialNo NVARCHAR(100) NOT NULL);
INSERT #k
SELECT COALESCE(k.SerialId, NEWID()), k.Kind, CASE WHEN s.Id IS NULL THEN 1 ELSE 0 END, s.Status,
    CASE k.Kind WHEN 'Use' THEN 'InKit' WHEN 'Scrap' THEN 'Scrapped' WHEN 'Take' THEN 'Dismantled' ELSE 'InStock' END,
    CASE WHEN s.Id IS NULL THEN 1 WHEN k.Kind IN ('Make','Back') AND s.Status IN ('Shipped','Returned','Dismantled','Scrapped') THEN s.CycleNo + 1 ELSE s.CycleNo END,
    CASE WHEN k.Kind IN ('Make','Back') THEN @outLoc END,
    CASE k.Kind WHEN 'Make' THEN @kitLot WHEN 'Back' THEN bl.LotId ELSE s.LotId END,
    k.OwnerId, k.ProductId, k.SerialNo
FROM inventory.KitSerials k
LEFT JOIN inventory.SerialNumbers s WITH (UPDLOCK, HOLDLOCK) ON s.Id = k.SerialId
LEFT JOIN @bl bl ON bl.LineId = k.WorkOrderLineId
LEFT JOIN @ul ul ON ul.LineId = k.WorkOrderLineId AND k.Kind = 'Use'
WHERE k.WorkOrderId = @woId AND k.Status = 'Draft'
  AND (ul.LineId IS NULL OR (SELECT COUNT(*) FROM inventory.KitSerials e WHERE e.WorkOrderId = k.WorkOrderId AND e.Status = 'Draft' AND e.Kind = 'Use'
        AND e.WorkOrderLineId = k.WorkOrderLineId AND (e.ScannedAt < k.ScannedAt OR (e.ScannedAt = k.ScannedAt AND e.SerialNo < k.SerialNo))) < ul.N);

IF EXISTS (SELECT 1 FROM #k WHERE IsNew = 0 AND (
        (Kind IN ('Use','Scrap','Take') AND FromStatus NOT IN ('InStock','Shipped','Returned'))
     OR (Kind = 'Make' AND FromStatus NOT IN ('Shipped','Returned','Dismantled'))
     OR (Kind = 'Back' AND FromStatus NOT IN ('InKit','Shipped','Returned','Dismantled','Scrapped'))))
BEGIN
    DECLARE @bad NVARCHAR(400) = (SELECT STRING_AGG(CAST(SerialNo + N' (' + FromStatus + N')' AS NVARCHAR(MAX)), N', ') FROM (SELECT TOP 5 SerialNo, FromStatus FROM #k WHERE IsNew = 0 AND (
        (Kind IN ('Use','Scrap','Take') AND FromStatus NOT IN ('InStock','Shipped','Returned'))
     OR (Kind = 'Make' AND FromStatus NOT IN ('Shipped','Returned','Dismantled'))
     OR (Kind = 'Back' AND FromStatus NOT IN ('InKit','Shipped','Returned','Dismantled','Scrapped')))) x);
    DECLARE @msg NVARCHAR(600) = N'Serial ถูกใช้ที่อื่นหลังจากยิง: ' + @bad + N' · ลบออกแล้วยิงตัวใหม่';
    THROW 50010, @msg, 1;
END

INSERT inventory.SerialNumbers (Id, OwnerId, ProductId, SerialNo, Status, CycleNo, LotId, CurrentLocationId, ReceivedVia, CreatedBy)
SELECT SerialId, OwnerId, ProductId, SerialNo, ToStatus, CycleNo, Lot, Loc, 'Kit', @userId FROM #k WHERE IsNew = 1;

UPDATE s SET Status = k.ToStatus, CycleNo = k.CycleNo, CurrentLocationId = k.Loc, LotId = k.Lot, CurrentCartonId = NULL,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = s.Version + 1
FROM inventory.SerialNumbers s JOIN #k k ON k.SerialId = s.Id WHERE k.IsNew = 0;

INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, RefNumber, LocationId, UserId)
SELECT SerialId, CycleNo, CASE Kind WHEN 'Use' THEN 'KitUse' WHEN 'Scrap' THEN 'Scrap' WHEN 'Make' THEN 'KitMake' WHEN 'Take' THEN 'KitBreak' ELSE 'KitReturn' END,
    FromStatus, ToStatus, 'KitWorkOrder', @woId, @woNo, Loc, @userId FROM #k;

UPDATE ks SET Status = 'Done', OutputId = @outId, SerialId = k.SerialId
FROM inventory.KitSerials ks JOIN #k k ON k.ProductId = ks.ProductId AND k.SerialNo = ks.SerialNo
WHERE ks.WorkOrderId = @woId AND ks.Status = 'Draft';
SELECT @@ROWCOUNT;",
            new
            {
                woId, woNo = new DbString { Value = woNumber, IsAnsi = true, Length = 50 }, outId = outputId, outLoc = outLocationId, kitLot = kitLotId, userId,
                backLots = JsonSerializer.Serialize(backLots.Select(kv => new { l = kv.Key, lot = kv.Value })),
                useLimits = JsonSerializer.Serialize((useLimits ?? new Dictionary<Guid, int>()).Select(kv => new { l = kv.Key, n = kv.Value })),
            }, ct));

    public Task<int> DropDraftsAsync(Guid woId, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd("DELETE FROM inventory.KitSerials WHERE WorkOrderId = @woId AND Status = 'Draft';", new { woId }, ct));
}
