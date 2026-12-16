using System.Data;
using System.Text.Json;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master.Layout;

// Warehouse 3D layout (migration 20261216_047): per-warehouse floor + code pattern + fill thresholds,
// rack runs (one straight row of racks) that auto-create master.Locations with XYZ, zone floor areas,
// and the read side of the Control Room 3D view (scene with fill per location, search, stock of a bin).
// Every read and write is scoped to one warehouse.
public interface ILayoutRepository
{
    Task<LayoutSettings> GetLayoutAsync(Guid wh, CancellationToken ct = default);
    Task SaveLayoutAsync(Guid wh, LayoutSettings s, Guid? user, CancellationToken ct = default);

    Task<IReadOnlyList<LayoutZone>> ListZonesAsync(Guid wh, CancellationToken ct = default);
    Task<bool> SaveZoneFloorAsync(Guid wh, LayoutZone z, CancellationToken ct = default);

    Task<IReadOnlyList<RackRunRow>> ListRunsAsync(Guid wh, string? search, CancellationToken ct = default);
    Task<RackRunRow?> GetRunAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<(Guid Id, string? Error)> SaveRunAsync(Guid wh, RackRunRow r, Guid? user, CancellationToken ct = default);
    Task<IReadOnlyList<RunLocationRow>> RunLocationsAsync(Guid wh, Guid runId, CancellationToken ct = default);

    Task<GeneratePreview> PreviewAsync(Guid wh, Guid runId, IReadOnlyList<LayoutSlot> slots, CancellationToken ct = default);
    Task<GenerateResult> ApplyAsync(Guid wh, Guid runId, Guid zoneId, IReadOnlyList<LayoutSlot> slots, Guid? user, CancellationToken ct = default);

    Task<SceneDto> SceneAsync(Guid wh, Guid? ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<SearchHit>> SearchAsync(Guid wh, string q, Guid? ownerId, CancellationToken ct = default);
    Task<BinDetail?> BinAsync(Guid wh, Guid locationId, Guid? ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<(Guid Id, string Code, string Name)>> OwnersWithStockAsync(Guid wh, CancellationToken ct = default);

    Task<IReadOnlyList<LayoutElement>> ListElementsAsync(Guid wh, CancellationToken ct = default);
    Task<string?> SaveElementsAsync(Guid wh, IReadOnlyList<LayoutElement> items, Guid? user, CancellationToken ct = default);
    Task<IReadOnlyList<DockLive>> DocksAsync(Guid wh, CancellationToken ct = default);
}

public interface ILayoutRepositoryFactory { ILayoutRepository For(Guid tenantId); }

public sealed class LayoutRepositoryFactory : ILayoutRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public LayoutRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ILayoutRepository For(Guid tenantId) => new LayoutRepository(_cf.CreateConnection(tenantId));
}

public sealed class LayoutSettings
{
    public decimal WidthM { get; set; } = 60;
    public decimal LengthM { get; set; } = 40;
    public decimal HeightM { get; set; } = 10;
    public string CodePattern { get; set; } = "{AA}-{RR}-{LL}-{PP}";
    public int FillMidPct { get; set; } = 50;
    public int FillHighPct { get; set; } = 90;
    public bool Saved { get; set; }
}

public sealed class LayoutZone
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public decimal? FloorX { get; set; }
    public decimal? FloorY { get; set; }
    public decimal? FloorW { get; set; }
    public decimal? FloorL { get; set; }
    public string? Color { get; set; }
    public int Locations { get; set; }
}

public sealed class RackRunRow
{
    public Guid Id { get; set; }
    public Guid ZoneId { get; set; }
    public string? Zone { get; set; }
    public string? ZoneName { get; set; }
    public string Aisle { get; set; } = "";
    public string? Name { get; set; }
    public decimal StartX { get; set; }
    public decimal StartY { get; set; }
    public int Direction { get; set; }
    public int RackFrom { get; set; } = 1;
    public int RackStep { get; set; } = 1;
    public int RackCount { get; set; } = 10;
    public decimal RackWidthM { get; set; } = 2.7m;
    public decimal DepthM { get; set; } = 1.1m;
    public int LevelCount { get; set; } = 4;
    public decimal LevelHeightM { get; set; } = 1.5m;
    public decimal BaseZ { get; set; }
    public int PositionsPerLevel { get; set; } = 2;
    public string? CodePattern { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? GeneratedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Locations { get; set; }
    public int WithStock { get; set; }
}

public sealed record RunLocationRow(Guid Id, string Code, int? Bay, int? Level, int? PositionNo, string Status, bool IsActive, decimal Qty, int Skus, int? PickSequence);

/// <summary>One slot to write (code + coordinates), produced by the BLL generator.</summary>
public sealed record LayoutSlot(string Code, string Aisle, int Rack, int Level, int Position,
    decimal X, decimal Y, decimal Z, int Rotation, decimal LengthCm, decimal WidthCm, decimal HeightCm);

public sealed record GeneratePreview(int Total, int New, int Update, int Conflict, int Orphan, int OrphanWithStock,
    IReadOnlyList<string> ConflictCodes, IReadOnlyList<string> OrphanCodes);

public sealed record GenerateResult(int Inserted, int Updated, int Deactivated, int KeptWithStock);

public sealed class SceneLocation
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public Guid ZoneId { get; set; }
    public decimal X { get; set; }
    public decimal Y { get; set; }
    public decimal Z { get; set; }
    public decimal Rot { get; set; }
    public decimal L { get; set; }
    public decimal W { get; set; }
    public decimal H { get; set; }
    public string Status { get; set; } = "Active";
    public decimal Qty { get; set; }
    public int Skus { get; set; }
    public decimal? Fill { get; set; }
}

public sealed record SceneDto(LayoutSettings Layout, IReadOnlyList<LayoutZone> Zones, IReadOnlyList<SceneLocation> Locations,
    IReadOnlyList<LayoutElement> Elements, IReadOnlyList<DockLive> Docks);

public sealed record SearchHit(string Kind, string Code, string Name, IReadOnlyList<Guid> LocationIds, decimal Qty);

public sealed class BinStockRow
{
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public string? Lot { get; set; }
    public DateTime? Expiry { get; set; }
    public decimal OnHand { get; set; }
    public decimal Allocated { get; set; }
    public string? Unit { get; set; }
}

public sealed record BinDetail(Guid Id, string Code, string Zone, string ZoneName, string Status, string? Aisle, int? Bay, int? Level,
    int? PositionNo, decimal? MaxQuantity, decimal? Fill, IReadOnlyList<BinStockRow> Rows);

public sealed partial class LayoutRepository : ILayoutRepository
{
    private readonly IDbConnection _db;
    public LayoutRepository(IDbConnection db) => _db = db;

    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct, IDbTransaction? tx = null, int? timeout = null) =>
        new(sql, p, tx, timeout, cancellationToken: ct);
    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<T> Tx<T>(Func<IDbTransaction, Task<T>> work)
    {
        var opened = _db.State != ConnectionState.Open;
        if (opened) _db.Open();
        try
        {
            using var tx = _db.BeginTransaction(IsolationLevel.ReadCommitted);
            try { var r = await work(tx); tx.Commit(); return r; }
            catch { tx.Rollback(); throw; }
        }
        finally { if (opened) _db.Close(); }
    }

    // ---------------- layout settings ----------------
    public async Task<LayoutSettings> GetLayoutAsync(Guid wh, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<LayoutSettings>(Cmd(@"
SELECT WidthM, LengthM, HeightM, CodePattern, FillMidPct, FillHighPct, CAST(1 AS BIT) AS Saved
FROM master.WarehouseLayouts WHERE WarehouseId = @wh;", new { wh }, ct)) ?? new LayoutSettings();

    public async Task SaveLayoutAsync(Guid wh, LayoutSettings s, Guid? user, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE master.WarehouseLayouts SET WidthM = @WidthM, LengthM = @LengthM, HeightM = @HeightM, CodePattern = @CodePattern,
       FillMidPct = @FillMidPct, FillHighPct = @FillHighPct, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE WarehouseId = @wh;
IF @@ROWCOUNT = 0
    INSERT INTO master.WarehouseLayouts (WarehouseId, WidthM, LengthM, HeightM, CodePattern, FillMidPct, FillHighPct, CreatedBy)
    VALUES (@wh, @WidthM, @LengthM, @HeightM, @CodePattern, @FillMidPct, @FillHighPct, @u);",
            new { wh, s.WidthM, s.LengthM, s.HeightM, s.CodePattern, s.FillMidPct, s.FillHighPct, u = user }, ct));

    // ---------------- zones ----------------
    public async Task<IReadOnlyList<LayoutZone>> ListZonesAsync(Guid wh, CancellationToken ct = default) =>
        (await _db.QueryAsync<LayoutZone>(Cmd(@"
SELECT z.Id, z.Code, z.Name, z.Type, z.FloorX, z.FloorY, z.FloorW, z.FloorL, z.Color,
       (SELECT COUNT(*) FROM master.Locations l WHERE l.ZoneId = z.Id AND l.IsActive = 1) AS Locations
FROM master.Zones z WHERE z.WarehouseId = @wh AND z.IsActive = 1 ORDER BY z.Code;", new { wh }, ct))).ToList();

    public async Task<bool> SaveZoneFloorAsync(Guid wh, LayoutZone z, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE master.Zones SET FloorX = @FloorX, FloorY = @FloorY, FloorW = @FloorW, FloorL = @FloorL, Color = @Color, UpdatedAt = SYSUTCDATETIME()
WHERE Id = @Id AND WarehouseId = @wh;", new { wh, z.Id, z.FloorX, z.FloorY, z.FloorW, z.FloorL, Color = Nz(z.Color) }, ct)) > 0;

    // ---------------- rack runs ----------------
    private const string RunCols = @"
        r.Id, r.ZoneId, z.Code AS Zone, z.Name AS ZoneName, r.Aisle, r.Name, r.StartX, r.StartY, r.Direction, r.RackFrom, r.RackStep,
        r.RackCount, r.RackWidthM, r.DepthM, r.LevelCount, r.LevelHeightM, r.BaseZ, r.PositionsPerLevel, r.CodePattern, r.IsActive,
        r.GeneratedAt, r.CreatedAt, r.UpdatedAt, COALESCE(u.FullName, u.Email) AS UpdatedBy, c.Locations, c.WithStock";

    private const string RunFrom = @"
        FROM master.RackRuns r
        JOIN master.Zones z ON z.Id = r.ZoneId
        LEFT JOIN security.Users u ON u.Id = COALESCE(r.UpdatedBy, r.CreatedBy)
        OUTER APPLY (SELECT COUNT(*) AS Locations, ISNULL(SUM(k.Has), 0) AS WithStock
                     FROM master.Locations l
                     OUTER APPLY (SELECT TOP 1 1 AS Has FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) k
                     WHERE l.RackRunId = r.Id AND l.IsActive = 1) c";

    public async Task<IReadOnlyList<RackRunRow>> ListRunsAsync(Guid wh, string? search, CancellationToken ct = default) =>
        (await _db.QueryAsync<RackRunRow>(Cmd($@"
SELECT {RunCols} {RunFrom}
WHERE r.WarehouseId = @wh AND (@q IS NULL OR r.Aisle LIKE @ql OR r.Name LIKE @ql OR z.Code LIKE @ql)
ORDER BY r.IsActive DESC, TRY_CAST(r.Aisle AS INT), r.Aisle, r.RackFrom;", new { wh, q = Nz(search), ql = "%" + (Nz(search) ?? "") + "%" }, ct))).ToList();

    public async Task<RackRunRow?> GetRunAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<RackRunRow>(Cmd($"SELECT {RunCols} {RunFrom} WHERE r.Id = @id AND r.WarehouseId = @wh;", new { wh, id }, ct));

    public async Task<(Guid Id, string? Error)> SaveRunAsync(Guid wh, RackRunRow r, Guid? user, CancellationToken ct = default)
    {
        var zoneOk = await _db.ExecuteScalarAsync<int>(Cmd(
            "SELECT COUNT(*) FROM master.Zones WHERE Id = @z AND WarehouseId = @wh AND IsActive = 1;", new { z = r.ZoneId, wh }, ct));
        if (zoneOk == 0) return (Guid.Empty, "ไม่พบโซนนี้ในคลัง");
        var p = new
        {
            wh, id = r.Id, r.ZoneId, aisle = r.Aisle.Trim().ToUpperInvariant(), name = Nz(r.Name), r.StartX, r.StartY, r.Direction,
            r.RackFrom, r.RackStep, r.RackCount, r.RackWidthM, r.DepthM, r.LevelCount, r.LevelHeightM, r.BaseZ, r.PositionsPerLevel,
            pattern = Nz(r.CodePattern), r.IsActive, u = user,
        };
        if (r.Id == Guid.Empty)
        {
            var id = Guid.NewGuid();
            await _db.ExecuteAsync(Cmd(@"
INSERT INTO master.RackRuns (Id, WarehouseId, ZoneId, Aisle, Name, StartX, StartY, Direction, RackFrom, RackStep, RackCount, RackWidthM, DepthM,
    LevelCount, LevelHeightM, BaseZ, PositionsPerLevel, CodePattern, IsActive, CreatedBy)
VALUES (@id, @wh, @ZoneId, @aisle, @name, @StartX, @StartY, @Direction, @RackFrom, @RackStep, @RackCount, @RackWidthM, @DepthM,
    @LevelCount, @LevelHeightM, @BaseZ, @PositionsPerLevel, @pattern, @IsActive, @u);", new
            {
                id, p.wh, p.ZoneId, p.aisle, p.name, p.StartX, p.StartY, p.Direction, p.RackFrom, p.RackStep, p.RackCount, p.RackWidthM,
                p.DepthM, p.LevelCount, p.LevelHeightM, p.BaseZ, p.PositionsPerLevel, p.pattern, p.IsActive, p.u,
            }, ct));
            return (id, null);
        }
        var n = await _db.ExecuteAsync(Cmd(@"
UPDATE master.RackRuns SET ZoneId = @ZoneId, Aisle = @aisle, Name = @name, StartX = @StartX, StartY = @StartY, Direction = @Direction,
    RackFrom = @RackFrom, RackStep = @RackStep, RackCount = @RackCount, RackWidthM = @RackWidthM, DepthM = @DepthM, LevelCount = @LevelCount,
    LevelHeightM = @LevelHeightM, BaseZ = @BaseZ, PositionsPerLevel = @PositionsPerLevel, CodePattern = @pattern, IsActive = @IsActive,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @id AND WarehouseId = @wh;", p, ct));
        return n == 0 ? (Guid.Empty, "ไม่พบแถวชั้นวางนี้") : (r.Id, null);
    }

    public async Task<IReadOnlyList<RunLocationRow>> RunLocationsAsync(Guid wh, Guid runId, CancellationToken ct = default) =>
        (await _db.QueryAsync<RunLocationRow>(Cmd(@"
SELECT l.Id, l.Code, l.Bay, l.Level, l.PositionNo, l.Status, l.IsActive, ISNULL(s.Qty, 0) AS Qty, ISNULL(s.Skus, 0) AS Skus, l.PickSequence
FROM master.Locations l
OUTER APPLY (SELECT SUM(st.QuantityOnHand) AS Qty, COUNT(DISTINCT st.ProductId) AS Skus
             FROM inventory.Stock st WHERE st.LocationId = l.Id AND st.QuantityOnHand > 0) s
WHERE l.RackRunId = @runId AND l.WarehouseId = @wh
ORDER BY l.IsActive DESC, l.Bay, l.PositionNo, l.Level;", new { wh, runId }, ct))).ToList();

    // ---------------- generate ----------------
    // Slots go in as one JSON parameter; OPENJSON -> temp table keeps it set-based for 10k+ slots.
    private const string LoadSlots = @"
CREATE TABLE #slots (c VARCHAR(20) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, a VARCHAR(10), r INT, l INT, p INT,
    x DECIMAL(10,3), y DECIMAL(10,3), z DECIMAL(10,3), rot DECIMAL(5,2), len DECIMAL(10,2), wid DECIMAL(10,2), hei DECIMAL(10,2));
INSERT INTO #slots (c, a, r, l, p, x, y, z, rot, len, wid, hei)
SELECT c, a, r, l, p, x, y, z, rot, len, wid, hei
FROM OPENJSON(@j) WITH (c VARCHAR(20) '$.Code', a VARCHAR(10) '$.Aisle', r INT '$.Rack', l INT '$.Level', p INT '$.Position',
    x DECIMAL(10,3) '$.X', y DECIMAL(10,3) '$.Y', z DECIMAL(10,3) '$.Z', rot DECIMAL(5,2) '$.Rotation',
    len DECIMAL(10,2) '$.LengthCm', wid DECIMAL(10,2) '$.WidthCm', hei DECIMAL(10,2) '$.HeightCm');";

    private const string PreviewSql = @"
SELECT COUNT(*) AS Total,
       SUM(CASE WHEN l.Id IS NULL THEN 1 ELSE 0 END) AS New,
       SUM(CASE WHEN l.Id IS NOT NULL AND (l.RackRunId IS NULL OR l.RackRunId = @run) THEN 1 ELSE 0 END) AS [Update],
       SUM(CASE WHEN l.RackRunId IS NOT NULL AND l.RackRunId <> @run THEN 1 ELSE 0 END) AS Conflict
FROM #slots t LEFT JOIN master.Locations l ON l.WarehouseId = @wh AND l.Code = t.c;
SELECT TOP 10 t.c FROM #slots t JOIN master.Locations l ON l.WarehouseId = @wh AND l.Code = t.c
WHERE l.RackRunId IS NOT NULL AND l.RackRunId <> @run ORDER BY t.c;
SELECT o.Code, CAST(CASE WHEN EXISTS (SELECT 1 FROM inventory.Stock s WHERE s.LocationId = o.Id AND s.QuantityOnHand > 0) THEN 1 ELSE 0 END AS BIT) AS HasStock
FROM master.Locations o
WHERE o.RackRunId = @run AND o.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM #slots t WHERE t.c = o.Code)
ORDER BY o.Code;";

    private sealed record PreviewCounts(int Total, int? New, int? Update, int? Conflict);

    private async Task<GeneratePreview> ReadPreviewAsync(SqlMapper.GridReader m)
    {
        var c = await m.ReadSingleAsync<PreviewCounts>();
        var conflicts = (await m.ReadAsync<string>()).ToList();
        var orphans = (await m.ReadAsync<(string Code, bool HasStock)>()).ToList();
        return new GeneratePreview(c.Total, c.New ?? 0, c.Update ?? 0, c.Conflict ?? 0, orphans.Count, orphans.Count(o => o.HasStock),
            conflicts, orphans.Take(10).Select(o => o.Code).ToList());
    }

    private static string Json(IReadOnlyList<LayoutSlot> slots) => JsonSerializer.Serialize(slots);

    public async Task<GeneratePreview> PreviewAsync(Guid wh, Guid runId, IReadOnlyList<LayoutSlot> slots, CancellationToken ct = default)
    {
        var opened = _db.State != ConnectionState.Open;
        if (opened) _db.Open();
        try
        {
            using var m = await _db.QueryMultipleAsync(Cmd(LoadSlots + PreviewSql + "DROP TABLE #slots;",
                new { wh, run = runId, j = Json(slots) }, ct));
            return await ReadPreviewAsync(m);
        }
        finally { if (opened) _db.Close(); }
    }

    public async Task<GenerateResult> ApplyAsync(Guid wh, Guid runId, Guid zoneId, IReadOnlyList<LayoutSlot> slots, Guid? user, CancellationToken ct = default) =>
        await Tx(async tx =>
        {
            // one batch: a #temp table made inside sp_executesql is gone when that call returns
            var p = new { wh, run = runId, zone = zoneId, u = user, j = Json(slots) };
            using var m = await _db.QueryMultipleAsync(Cmd(LoadSlots + PreviewSql + @"
IF EXISTS (SELECT 1 FROM #slots t JOIN master.Locations l ON l.WarehouseId = @wh AND l.Code = t.c WHERE l.RackRunId IS NOT NULL AND l.RackRunId <> @run)
BEGIN DROP TABLE #slots; SELECT -1; RETURN; END;
" + ApplySql, p, ct, tx, 120));
            var pre = await ReadPreviewAsync(m);
            var off = await m.ReadSingleAsync<int>();
            if (off < 0)
                throw new InvalidOperationException("รหัสซ้ำกับแถวชั้นวางอื่น: " + string.Join(", ", pre.ConflictCodes));
            return new GenerateResult(pre.New, pre.Update, off, pre.OrphanWithStock);
        });

    private const string ApplySql = @"
MERGE master.Locations WITH (HOLDLOCK) AS l
USING #slots AS t ON l.WarehouseId = @wh AND l.Code = t.c
WHEN MATCHED THEN UPDATE SET
    ZoneId = @zone, RackRunId = @run, Aisle = t.a, Bay = t.r, [Level] = t.l, PositionNo = t.p,
    PositionX = t.x, PositionY = t.y, PositionZ = t.z, Rotation = t.rot, LengthCm = t.len, WidthCm = t.wid, HeightCm = t.hei,
    Show3D = 1, IsActive = 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHEN NOT MATCHED THEN INSERT
    (WarehouseId, ZoneId, Code, RackRunId, Aisle, Bay, [Level], PositionNo, PositionX, PositionY, PositionZ, Rotation,
     LengthCm, WidthCm, HeightCm, Show3D, Status, IsActive, CreatedAt, CreatedBy)
    VALUES (@wh, @zone, t.c, @run, t.a, t.r, t.l, t.p, t.x, t.y, t.z, t.rot, t.len, t.wid, t.hei, 1, 'Active', 1, SYSUTCDATETIME(), @u);

-- slots no longer in the run: switch off when empty, keep (and report) when they still hold stock
UPDATE o SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
FROM master.Locations o
WHERE o.RackRunId = @run AND o.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM #slots t WHERE t.c = o.Code)
  AND NOT EXISTS (SELECT 1 FROM inventory.Stock s WHERE s.LocationId = o.Id AND s.QuantityOnHand > 0);
DECLARE @off INT = @@ROWCOUNT;

-- pick walk follows the layout: aisle, rack, position, level
WITH seq AS (
    SELECT Id, ROW_NUMBER() OVER (ORDER BY TRY_CAST(Aisle AS INT), Aisle, Bay, PositionNo, [Level], Code) * 10 AS Seq
    FROM master.Locations WHERE WarehouseId = @wh AND RackRunId IS NOT NULL AND IsActive = 1)
UPDATE l SET PickSequence = seq.Seq
FROM master.Locations l JOIN seq ON seq.Id = l.Id
WHERE ISNULL(l.PickSequence, -1) <> seq.Seq;

UPDATE master.RackRuns SET GeneratedAt = SYSUTCDATETIME() WHERE Id = @run AND WarehouseId = @wh;
DROP TABLE #slots;

SELECT @off;";

    // ---------------- 3D scene ----------------
    // Fill per location: MaxQuantity when set, else sum of (on hand / pallet qty of the SKU's Pack Key);
    // NULL when a SKU has no Pallet level (shown as "has stock").
    private const string StockAgg = @"
WITH st AS (
    SELECT s.LocationId, SUM(s.QuantityOnHand) AS Qty, COUNT(DISTINCT s.ProductId) AS Skus,
           SUM(s.QuantityOnHand / NULLIF(pk.QtyPerBase, 0)) AS Pallets,
           SUM(CASE WHEN pk.QtyPerBase IS NULL THEN 1 ELSE 0 END) AS NoPallet
    FROM inventory.Stock s
    JOIN master.Locations l2 ON l2.Id = s.LocationId AND l2.WarehouseId = @wh
    JOIN master.Products p ON p.Id = s.ProductId
    OUTER APPLY (SELECT TOP 1 k.QtyPerBase FROM master.PackKeyLevels k
                 WHERE k.PackKeyId = p.PackKeyId AND k.LevelType = 'Pallet' AND k.IsActive = 1 ORDER BY k.LevelNo) pk
    WHERE s.QuantityOnHand > 0 AND (@owner IS NULL OR s.OwnerId = @owner)
    GROUP BY s.LocationId)";

    private const string FillExpr = @"
CAST(CASE WHEN st.Qty IS NULL THEN 0
          WHEN l.MaxQuantity > 0 THEN st.Qty * 100.0 / l.MaxQuantity
          WHEN st.NoPallet = 0 THEN st.Pallets * 100.0
          ELSE NULL END AS DECIMAL(9,1))";

    public async Task<SceneDto> SceneAsync(Guid wh, Guid? ownerId, CancellationToken ct = default)
    {
        var layout = await GetLayoutAsync(wh, ct);
        var zones = await ListZonesAsync(wh, ct);
        var locs = (await _db.QueryAsync<SceneLocation>(Cmd($@"{StockAgg}
SELECT l.Id, l.Code, l.ZoneId, l.PositionX AS X, l.PositionY AS Y, l.PositionZ AS Z, l.Rotation AS Rot,
       ISNULL(l.LengthCm, 120) AS L, ISNULL(l.WidthCm, 100) AS W, ISNULL(l.HeightCm, 150) AS H, l.Status,
       ISNULL(st.Qty, 0) AS Qty, ISNULL(st.Skus, 0) AS Skus, {FillExpr} AS Fill
FROM master.Locations l
LEFT JOIN st ON st.LocationId = l.Id
WHERE l.WarehouseId = @wh AND l.Show3D = 1 AND l.PositionX IS NOT NULL AND l.IsActive = 1;", new { wh, owner = ownerId }, ct, null, 60))).ToList();
        return new SceneDto(layout, zones, locs, await ListElementsAsync(wh, ct), await DocksAsync(wh, ct));
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(Guid wh, string q, Guid? ownerId, CancellationToken ct = default)
    {
        q = q.Trim();
        if (q.Length == 0) return Array.Empty<SearchHit>();
        var p = new { wh, q, qp = q + "%", ql = "%" + q + "%", owner = ownerId };
        using var m = await _db.QueryMultipleAsync(Cmd(@"
SELECT TOP 8 l.Id, l.Code, z.Name AS Name
FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
WHERE l.WarehouseId = @wh AND l.IsActive = 1 AND l.PositionX IS NOT NULL AND l.Code LIKE @qp
ORDER BY l.Code;

WITH hit AS (
    SELECT TOP 8 p.Id, p.Code, p.Name FROM master.Products p
    WHERE (p.Code LIKE @qp OR p.Name LIKE @ql OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @q))
      AND (@owner IS NULL OR p.OwnerId = @owner)
      AND EXISTS (SELECT 1 FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
                  WHERE s.ProductId = p.Id AND l.WarehouseId = @wh AND s.QuantityOnHand > 0)
    ORDER BY CASE WHEN p.Code LIKE @qp THEN 0 ELSE 1 END, p.Code)
SELECT h.Code, h.Name, s.LocationId, SUM(s.QuantityOnHand) AS Qty
FROM hit h
JOIN inventory.Stock s ON s.ProductId = h.Id AND s.QuantityOnHand > 0 AND (@owner IS NULL OR s.OwnerId = @owner)
JOIN master.Locations l ON l.Id = s.LocationId AND l.WarehouseId = @wh AND l.IsActive = 1 AND l.PositionX IS NOT NULL
GROUP BY h.Code, h.Name, s.LocationId
ORDER BY h.Code;", p, ct));
        var hits = new List<SearchHit>();
        foreach (var l in await m.ReadAsync<(Guid Id, string Code, string Name)>())
            hits.Add(new SearchHit("loc", l.Code, l.Name, new[] { l.Id }, 0));
        foreach (var g in (await m.ReadAsync<(string Code, string Name, Guid LocationId, decimal Qty)>()).GroupBy(x => (x.Code, x.Name)))
            hits.Add(new SearchHit("sku", g.Key.Code, g.Key.Name, g.Select(x => x.LocationId).ToList(), g.Sum(x => x.Qty)));
        return hits;
    }

    private sealed class BinHead
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Zone { get; set; } = "";
        public string ZoneName { get; set; } = "";
        public string Status { get; set; } = "";
        public string? Aisle { get; set; }
        public int? Bay { get; set; }
        public int? Level { get; set; }
        public int? PositionNo { get; set; }
        public decimal? MaxQuantity { get; set; }
        public decimal? Fill { get; set; }
    }

    public async Task<BinDetail?> BinAsync(Guid wh, Guid locationId, Guid? ownerId, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(Cmd($@"{StockAgg}
SELECT l.Id, l.Code, z.Code AS Zone, z.Name AS ZoneName, l.Status, l.Aisle, l.Bay, l.[Level], l.PositionNo, l.MaxQuantity, {FillExpr} AS Fill
FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId LEFT JOIN st ON st.LocationId = l.Id
WHERE l.Id = @id AND l.WarehouseId = @wh;

SELECT p.Code AS Sku, p.Name, o.Code AS Owner, lt.LotNumber AS Lot, lt.ExpiryDate AS Expiry,
       s.QuantityOnHand AS OnHand, s.QuantityAllocated AS Allocated, u.Code AS Unit
FROM inventory.Stock s
JOIN master.Locations l ON l.Id = s.LocationId AND l.WarehouseId = @wh
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
WHERE s.LocationId = @id AND s.QuantityOnHand > 0 AND (@owner IS NULL OR s.OwnerId = @owner)
ORDER BY p.Code, lt.ExpiryDate;", new { wh, id = locationId, owner = ownerId }, ct));
        var h = await m.ReadSingleOrDefaultAsync<BinHead>();
        if (h is null) return null;
        var rows = (await m.ReadAsync<BinStockRow>()).ToList();
        return new BinDetail(h.Id, h.Code, h.Zone, h.ZoneName, h.Status, h.Aisle, h.Bay, h.Level, h.PositionNo, h.MaxQuantity, h.Fill, rows);
    }

    public async Task<IReadOnlyList<(Guid Id, string Code, string Name)>> OwnersWithStockAsync(Guid wh, CancellationToken ct = default) =>
        (await _db.QueryAsync<(Guid Id, string Code, string Name)>(Cmd(@"
SELECT o.Id, o.Code, o.Name FROM master.Owners o
WHERE EXISTS (SELECT 1 FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
              WHERE s.OwnerId = o.Id AND l.WarehouseId = @wh AND s.QuantityOnHand > 0)
ORDER BY o.Code;", new { wh }, ct))).ToList();
}
