using System.Text.Json;
using Dapper;
using WMS.DAL.Repositories.Master.Parties;

namespace WMS.DAL.Repositories.Master.Site;

// Zones + locations of the signed-in warehouse.
// Index use: IX_Locations_Wh_Zone_Status (WarehouseId, ZoneId, Status) INCLUDE (Code, LocKind, MaxQuantity) for the list,
// IX_Location_Zone for zone stats, IX_Stock_Location (LocationId ...) for qty per bin, IX_StockMovements_Stock for a bin's moves.
internal sealed partial class SiteRepository
{
    private static readonly string[] ZoneTypes = { "Receiving", "Storage", "Picking", "Packing", "Shipping", "Staging", "Quarantine", "Returns" };
    private static readonly string[] Kinds = { "rack", "shelf", "floor", "lane", "station" };
    private static string TempText(string? t) => t switch { "Chilled" => "เย็น", "Frozen" => "แช่แข็ง", _ => "ห้อง" };
    private static string P2(int? n) => n is null ? "" : n.Value.ToString("00");
    private static string CheckDigit(string code) => (code.Where(char.IsLetterOrDigit).Select((c, i) => c * (i % 2 == 0 ? 3 : 1)).Sum() % 97).ToString("00");

    public Task<string?> GetWarehouseLabelAsync(Guid id, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<string?>(new CommandDefinition("SELECT Name + ' (' + Code + ')' FROM master.Warehouses WHERE Id = @id", new { id }, cancellationToken: ct));

    public async Task<IReadOnlyList<SitePick>> GetZonePicksAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<SitePick>(new CommandDefinition(@"
            SELECT Id, Code, Name, Type FROM master.Zones WHERE WarehouseId = @w AND IsActive = 1 AND Type <> 'Transit'
            ORDER BY ISNULL(PickSequence, 999), Code;", new { w = warehouseId }, cancellationToken: ct))).ToList();

    private sealed class ZoneStat
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string? Temperature { get; set; }
        public string? StorerCodes { get; set; }
        public int? PickSequence { get; set; }
        public string? Rotation { get; set; }
        public bool AllowMixSku { get; set; }
        public bool LotCommingleAllowed { get; set; }
        public decimal? MaxWeightKg { get; set; }
        public bool AllowPick { get; set; }
        public bool AllowPutaway { get; set; }
        public string? ReplenFrom { get; set; }
        public bool MinMax { get; set; }
        public string? AbcClass { get; set; }
        public int FloorNo { get; set; }
        public string? CameraCode { get; set; }
        public string? SensorCode { get; set; }
        public int Locs { get; set; }
        public int Used { get; set; }
        public int Blocked { get; set; }
        public int Aisles { get; set; }
        public int Racks { get; set; }
        public int Levels { get; set; }
        public int Pos { get; set; }
    }

    private const string ZoneStatsSql = @"
SELECT z.Id, z.Code, z.Name, z.Type, z.Temperature, z.StorerCodes, z.PickSequence, z.Rotation, z.AllowMixSku, z.LotCommingleAllowed, z.MaxWeightKg,
       z.AllowPick, z.AllowPutaway, z.ReplenFrom, z.MinMax, z.AbcClass, z.FloorNo, z.CameraCode, z.SensorCode,
       COUNT(l.Id) Locs, ISNULL(SUM(CASE WHEN st.LocationId IS NULL THEN 0 ELSE 1 END), 0) Used,
       ISNULL(SUM(CASE WHEN l.Status <> 'Active' THEN 1 ELSE 0 END), 0) Blocked,
       COUNT(DISTINCT l.Aisle) Aisles, COUNT(DISTINCT l.Bay) Racks, COUNT(DISTINCT l.Level) Levels, COUNT(DISTINCT l.PositionNo) Pos
FROM master.Zones z
LEFT JOIN master.Locations l ON l.ZoneId = z.Id AND l.IsActive = 1
OUTER APPLY (SELECT TOP 1 s.LocationId FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) st
WHERE z.WarehouseId = @w AND z.IsActive = 1 AND z.Type <> 'Transit' {0}
GROUP BY z.Id, z.Code, z.Name, z.Type, z.Temperature, z.StorerCodes, z.PickSequence, z.Rotation, z.AllowMixSku, z.LotCommingleAllowed, z.MaxWeightKg,
       z.AllowPick, z.AllowPutaway, z.ReplenFrom, z.MinMax, z.AbcClass, z.FloorNo, z.CameraCode, z.SensorCode";

    private static string LayoutText(ZoneStat z) =>
        z.Locs == 0 ? "ยังไม่มีตำแหน่ง" : z.Aisles > 1 || z.Levels > 1 ? $"{z.Aisles} ทางเดิน × {z.Racks} แร็ก × {z.Levels} ชั้น × {Math.Max(1, z.Pos)} ช่อง" : $"{z.Locs} ช่อง";

    public async Task<PartyPage<ZoneListRow>> GetZonesAsync(Guid warehouseId, SiteFilter f, CancellationToken ct = default)
    {
        var all = (await _db.QueryAsync<ZoneStat>(new CommandDefinition(string.Format(ZoneStatsSql, ""), new { w = warehouseId }, cancellationToken: ct)))
            .OrderBy(z => z.PickSequence ?? 999).ThenBy(z => z.Code).Select(z => new ZoneListRow
            {
                Id = "Z:" + z.Id, Code = z.Code, Name = z.Name, Type = z.Type, Temp = TempText(z.Temperature), Locs = z.Locs, Used = z.Used, Blocked = z.Blocked,
                Fill = Pct(z.Used, z.Locs), Storers = z.StorerCodes ?? "ทุกราย", PickSeq = z.PickSequence, Rotation = z.Rotation ?? "ตาม Storer", Layout = LayoutText(z),
            }).ToList();
        var q = Blank(f.Search);
        var searched = all.Where(z => q is null || z.Code.Contains(q, StringComparison.OrdinalIgnoreCase) || z.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        static bool Store(ZoneListRow z) => z.Type is "Storage" or "Picking";
        static bool Flow(ZoneListRow z) => z.Type is "Receiving" or "Staging" or "Packing" or "Shipping" or "Returns";
        Func<ZoneListRow, bool> tab = f.Tab switch { "store" => Store, "flow" => Flow, "hold" => z => z.Type == "Quarantine", "full" => z => z.Fill >= 85, _ => _ => true };
        var counts = new[]
        {
            new PartyCount("all", searched.Count), new PartyCount("store", searched.Count(Store)), new PartyCount("flow", searched.Count(Flow)),
            new PartyCount("full", searched.Count(z => z.Fill >= 85)), new PartyCount("hold", searched.Count(z => z.Type == "Quarantine")),
        };
        return Page(f.Page, f.PageSize, all, searched.Where(tab), counts);
    }

    // #b (temp table, parallel-capable) of the warehouse bins; stock aggregated once per location with a hash join
    // instead of a per-bin APPLY; the catch-all filters are pruned per call (CatchAll.Prune).
    private const string LocBaseSql = @"
CREATE TABLE #b (Id UNIQUEIDENTIFIER PRIMARY KEY, Code VARCHAR(20), Zone VARCHAR(20), ZoneType VARCHAR(30), Kind VARCHAR(10), Status VARCHAR(20),
    MaxQty DECIMAL(18,4), MaxLpn INT, MaxKg DECIMAL(18,4), [Rank] INT, [Level] INT, Qty DECIMAL(18,4), Lpn INT, Skus INT, LastMove DATETIME2, Fill INT);
WITH a AS (
    SELECT s.LocationId, SUM(s.QuantityOnHand) Qty, COUNT(DISTINCT s.PalletId) Lpn, COUNT(DISTINCT s.ProductId) Skus, MAX(s.LastMovementAt) LastMove
    FROM inventory.Stock s JOIN master.Locations sl ON sl.Id = s.LocationId
    WHERE sl.WarehouseId = @w AND s.QuantityOnHand > 0 GROUP BY s.LocationId)
INSERT #b
SELECT l.Id, l.Code, z.Code, z.Type, l.LocKind, l.Status, l.MaxQuantity, l.MaxLpnCount, l.CapacityWeightKg, l.BinRank, l.Level,
       ISNULL(a.Qty, 0), ISNULL(a.Lpn, 0), ISNULL(a.Skus, 0), a.LastMove,
       CASE WHEN ISNULL(a.Qty, 0) = 0 THEN 0
            WHEN l.MaxQuantity > 0 THEN CAST(a.Qty * 100 / l.MaxQuantity AS INT)
            WHEN l.MaxLpnCount > 0 THEN a.Lpn * 100 / l.MaxLpnCount ELSE 100 END
FROM master.Locations l
JOIN master.Zones z ON z.Id = l.ZoneId
LEFT JOIN a ON a.LocationId = l.Id
WHERE l.WarehouseId = @w AND l.IsActive = 1 AND z.Type <> 'Transit'
  AND (@zone IS NULL OR z.Code = @zone) AND (@kind IS NULL OR l.LocKind = @kind)
  AND (@q IS NULL OR l.Code LIKE @qa OR EXISTS (
        SELECT 1 FROM inventory.Stock s JOIN master.Products p ON p.Id = s.ProductId LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
        WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0 AND (p.Code LIKE @qa OR p.Name LIKE @q OR lt.LotNumber LIKE @qa)));
SELECT COUNT(*) [all], ISNULL(SUM(CASE WHEN Qty = 0 AND Status = 'Active' THEN 1 ELSE 0 END), 0) [empty], ISNULL(SUM(CASE WHEN Qty > 0 THEN 1 ELSE 0 END), 0) [used],
       ISNULL(SUM(CASE WHEN Fill >= 90 THEN 1 ELSE 0 END), 0) [full], ISNULL(SUM(CASE WHEN Status <> 'Active' THEN 1 ELSE 0 END), 0) [blocked] FROM #b;
SELECT COUNT(*) FROM #b WHERE {0};
SELECT 'L:' + CONVERT(VARCHAR(36), b.Id) Id, b.Code, b.Zone, b.ZoneType, b.Kind, b.Status, t.Sku, t.Name, t.Owner, b.Qty, b.MaxQty, b.Lpn, b.MaxLpn,
       b.MaxKg, b.Fill, t.Lot, b.LastMove, b.[Rank], b.[Level], b.Skus
FROM #b b
OUTER APPLY (SELECT TOP 1 p.Code Sku, p.Name, o.Code Owner, lt.LotNumber Lot
             FROM inventory.Stock s JOIN master.Products p ON p.Id = s.ProductId JOIN master.Owners o ON o.Id = s.OwnerId
             LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
             WHERE s.LocationId = b.Id AND s.QuantityOnHand > 0 ORDER BY s.QuantityOnHand DESC) t
WHERE {0}
ORDER BY b.Code OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;";

    public async Task<PartyPage<LocListRow>> GetLocationsAsync(Guid warehouseId, SiteFilter f, CancellationToken ct = default)
    {
        var where = f.Tab switch
        {
            "empty" => "b.Qty = 0 AND b.Status = 'Active'", "used" => "b.Qty > 0", "full" => "b.Fill >= 90", "blocked" => "b.Status <> 'Active'", _ => "1 = 1",
        };
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var page = Math.Max(1, f.Page);
        var q = Blank(f.Search);
        var args = new
        {
            w = warehouseId, zone = WMS.DAL.Common.SqlParam.Ansi(Blank(f.Zone), 20), kind = WMS.DAL.Common.SqlParam.Ansi(Blank(f.Kind), 10),
            q = q is null ? null : "%" + q + "%", qa = WMS.DAL.Common.SqlParam.Ansi(q is null ? null : "%" + q + "%", 200), skip = (page - 1) * size, size,
        };
        var sql = WMS.DAL.Common.CatchAll.Prune(string.Format(LocBaseSql, where).Replace("FROM #b WHERE b.", "FROM #b b WHERE b."), args);
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        var counts = PartyCountsOf((IDictionary<string, object>)await m.ReadSingleAsync());
        var total = await m.ReadSingleAsync<int>();
        var items = (await m.ReadAsync<LocListRow>()).ToList();
        return new PartyPage<LocListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size, TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)), Counts = counts,
        };
    }

    private static List<PartyCount> PartyCountsOf(IDictionary<string, object> row) =>
        row.Select(kv => new PartyCount(kv.Key, Convert.ToInt32(kv.Value ?? 0))).ToList();

    public async Task<SiteDetail?> GetZoneAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var z = await _db.QuerySingleOrDefaultAsync<ZoneStat>(new CommandDefinition(string.Format(ZoneStatsSql, "AND z.Id = @id"), new { w = warehouseId, id }, cancellationToken: ct));
        if (z is null) return null;
        var levels = (await _db.QueryAsync<ZoneLevel>(new CommandDefinition(@"
SELECT RIGHT('0' + CONVERT(VARCHAR(3), ISNULL(l.Level, 0)), 2) [Level], COUNT(*) Locs, ISNULL(SUM(CASE WHEN st.LocationId IS NULL THEN 0 ELSE 1 END), 0) Used,
       MAX(l.CapacityWeightKg) MaxKg, MAX(l.HeightCm) Height
FROM master.Locations l
OUTER APPLY (SELECT TOP 1 s.LocationId FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) st
WHERE l.ZoneId = @id AND l.IsActive = 1 GROUP BY ISNULL(l.Level, 0) ORDER BY ISNULL(l.Level, 0);", new { id }, cancellationToken: ct))).ToList();
        return new SiteDetail
        {
            Id = "Z:" + id, Kind = "zone", Levels = levels,
            Head = new ZoneHead
            {
                Code = z.Code, Name = z.Name, Type = z.Type, Temp = z.Temperature ?? "Ambient", Locs = z.Locs, Used = z.Used, Blocked = z.Blocked, Fill = Pct(z.Used, z.Locs),
                Storers = z.StorerCodes, PickSeq = z.PickSequence, Rotation = z.Rotation ?? "", MixSku = z.AllowMixSku, MixLot = z.LotCommingleAllowed, MaxKg = z.MaxWeightKg,
                AllowPick = z.AllowPick, AllowPutaway = z.AllowPutaway, ReplenFrom = z.ReplenFrom, MinMax = z.MinMax, Aisles = z.Aisles, Racks = z.Racks, Levels = z.Levels,
                Pos = z.Pos, Floor = z.FloorNo, Camera = z.CameraCode, Sensor = z.SensorCode, Abc = z.AbcClass ?? "C",
            },
        };
    }

    private sealed class LocRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Zone { get; set; } = "";
        public string ZoneType { get; set; } = "";
        public string? LocKind { get; set; }
        public string Status { get; set; } = "";
        public string? Aisle { get; set; }
        public int? Bay { get; set; }
        public int? Level { get; set; }
        public int? PositionNo { get; set; }
        public decimal? MaxQuantity { get; set; }
        public int? MaxLpnCount { get; set; }
        public decimal? CapacityWeightKg { get; set; }
        public decimal? WidthCm { get; set; }
        public decimal? LengthCm { get; set; }
        public decimal? HeightCm { get; set; }
        public bool AllowMultipleItems { get; set; }
        public bool AllowMixLot { get; set; }
        public int BinRank { get; set; }
        public int? PickSequence { get; set; }
        public string? AbcClass { get; set; }
        public string? BlockReason { get; set; }
        public DateTime? LastVerifiedAt { get; set; }
        public decimal? PositionX { get; set; }
        public decimal? PositionY { get; set; }
        public decimal? PositionZ { get; set; }
        public decimal Qty { get; set; }
        public int Lpn { get; set; }
        public DateTime? LastMove { get; set; }
        public string? Owner { get; set; }
    }

    public async Task<SiteDetail?> GetLocationAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT l.Id, l.Code, z.Code Zone, z.Type ZoneType, l.LocKind, l.Status, l.Aisle, l.Bay, l.Level, l.PositionNo, l.MaxQuantity, l.MaxLpnCount, l.CapacityWeightKg,
       l.WidthCm, l.LengthCm, l.HeightCm, l.AllowMultipleItems, l.AllowMixLot, l.BinRank, l.PickSequence, l.AbcClass, l.BlockReason, l.LastVerifiedAt,
       l.PositionX, l.PositionY, l.PositionZ, ISNULL(a.Qty, 0) Qty, ISNULL(a.Lpn, 0) Lpn, a.LastMove, a.Owner
FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
OUTER APPLY (SELECT SUM(s.QuantityOnHand) Qty, COUNT(DISTINCT s.PalletId) Lpn, MAX(s.LastMovementAt) LastMove,
                    (SELECT TOP 1 o.Code FROM inventory.Stock s2 JOIN master.Owners o ON o.Id = s2.OwnerId WHERE s2.LocationId = l.Id AND s2.QuantityOnHand > 0) Owner
             FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) a
WHERE l.Id = @id AND l.WarehouseId = @w;
SELECT p.Code Sku, p.Name, o.Code Owner, lt.LotNumber Lot, lt.ExpiryDate Exp, pl.PalletNumber Lpn, s.QuantityOnHand Qty, s.QuantityAllocated Alloc,
       CASE WHEN lt.Status IS NULL OR lt.Status = 'Active' THEN 'Available' ELSE lt.Status END Status
FROM inventory.Stock s JOIN master.Products p ON p.Id = s.ProductId JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
WHERE s.LocationId = @id AND s.QuantityOnHand > 0 ORDER BY lt.ExpiryDate, p.Code;
SELECT TOP 20 m.PerformedAt At, m.MovementType Type, m.QuantityDelta Qty, COALESCE(m.Notes, m.ReferenceType) Doc, COALESCE(u.FullName, u.Email, N'ระบบ') [By]
FROM inventory.Stock s JOIN inventory.StockMovements m ON m.StockId = s.Id LEFT JOIN security.Users u ON u.Id = m.PerformedBy
WHERE s.LocationId = @id ORDER BY m.PerformedAt DESC;", new { id, w = warehouseId }, cancellationToken: ct));
        var l = await m.ReadSingleOrDefaultAsync<LocRow>();
        if (l is null) return null;
        var fill = l.Qty == 0 ? 0 : l.MaxQuantity > 0 ? (int)(l.Qty * 100 / l.MaxQuantity.Value) : l.MaxLpnCount > 0 ? l.Lpn * 100 / l.MaxLpnCount.Value : 100;
        return new SiteDetail
        {
            Id = "L:" + id, Kind = "loc",
            Head = new LocHead
            {
                Code = l.Code, Zone = l.Zone, ZoneType = l.ZoneType, Kind = l.LocKind, Status = l.Status, Aisle = l.Aisle, Rack = P2(l.Bay), Level = P2(l.Level), Pos = P2(l.PositionNo),
                Barcode = l.Code.Replace("-", ""), Check = CheckDigit(l.Code), MaxQty = l.MaxQuantity, MaxLpn = l.MaxLpnCount, MaxKg = l.CapacityWeightKg,
                W = l.WidthCm, D = l.LengthCm, H = l.HeightCm, Qty = l.Qty, Fill = fill, Lpn = l.Lpn, SingleSku = !l.AllowMultipleItems, MixLot = l.AllowMixLot,
                Rank = l.BinRank, PickSeq = l.PickSequence, Abc = l.AbcClass ?? "", BlockReason = l.BlockReason, Owner = l.Owner, LastMove = l.LastMove,
                LastCount = l.LastVerifiedAt, X = l.PositionX, Y = l.PositionY, Z = l.PositionZ,
            },
            Stock = (await m.ReadAsync<LocStock>()).ToList(),
            Moves = (await m.ReadAsync<LocMove>()).ToList(),
        };
    }

    private async Task<Guid> ZoneIdAsync(Guid warehouseId, string? code, CancellationToken ct) =>
        await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition("SELECT Id FROM master.Zones WHERE WarehouseId = @w AND Code = @code AND IsActive = 1",
            new { w = warehouseId, code = Blank(code) }, cancellationToken: ct)) ?? throw new ArgumentException($"ไม่พบโซน {code}");

    public async Task<Guid> SaveZoneAsync(Guid warehouseId, ZoneSave body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        var code = Blank(h.Code)?.ToUpperInvariant() ?? throw new ArgumentException("กรอกรหัสโซน");
        if (code.Length > 20) throw new ArgumentException("รหัสโซนยาวไม่เกิน 20 ตัว");
        if (Blank(h.Name) is null) throw new ArgumentException("กรอกชื่อโซน");
        if (!ZoneTypes.Contains(h.Type)) throw new ArgumentException("ประเภทโซนไม่ถูกต้อง");
        var temp = h.Temp is "Chilled" or "Frozen" ? h.Temp : "Ambient";
        var rotation = h.Rotation is "FIFO" or "FEFO" or "LIFO" ? h.Rotation : null;
        if (h.MaxKg is < 0) throw new ArgumentException("น้ำหนักสูงสุดต้องไม่ติดลบ");
        var abc = h.Abc is "A" or "B" or "C" ? h.Abc : null;
        var storers = Blank(h.Storers);
        if (storers is "ทุกราย") storers = null;
        var id = body.Id ?? Guid.NewGuid();
        var args = new
        {
            id, w = warehouseId, code, name = h.Name.Trim(), type = h.Type, temp, rotation, pick = h.PickSeq, mixSku = h.MixSku, mixLot = h.MixLot, maxKg = h.MaxKg,
            allowPick = h.AllowPick, allowPut = h.AllowPutaway, replen = h.MinMax ? Blank(h.ReplenFrom)?.ToUpperInvariant() : null, minMax = h.MinMax, abc,
            floor = Math.Max(1, h.Floor), camera = Blank(h.Camera), sensor = Blank(h.Sensor), storers = storers?.ToUpperInvariant(), user = userId,
        };
        using var scope = Tx();
        if (body.Id is null)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT master.Zones (Id, WarehouseId, Code, Name, Type, Temperature, LotCommingleAllowed, IsActive, PickSequence, Rotation, AllowMixSku, MaxWeightKg, AllowPick,
    AllowPutaway, ReplenFrom, MinMax, AbcClass, FloorNo, CameraCode, SensorCode, StorerCodes, CreatedBy)
VALUES (@id, @w, @code, @name, @type, @temp, @mixLot, 1, @pick, @rotation, @mixSku, @maxKg, @allowPick, @allowPut, @replen, @minMax, @abc, @floor, @camera,
    @sensor, @storers, @user);", args, cancellationToken: ct));
        else if (await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.Zones SET Code = @code, Name = @name, Type = @type, Temperature = @temp, LotCommingleAllowed = @mixLot, PickSequence = @pick, Rotation = @rotation,
    AllowMixSku = @mixSku, MaxWeightKg = @maxKg, AllowPick = @allowPick, AllowPutaway = @allowPut, ReplenFrom = @replen, MinMax = @minMax, AbcClass = @abc,
    FloorNo = @floor, CameraCode = @camera, SensorCode = @sensor, StorerCodes = @storers, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE Id = @id AND WarehouseId = @w AND Type <> 'Transit';", args, cancellationToken: ct)) == 0)
            throw new InvalidOperationException("ไม่พบโซน");
        // per level capacity edits apply to every bin on that level
        foreach (var lv in (body.Levels ?? new()).Where(x => int.TryParse(x.Level, out _)))
        {
            if (lv.MaxKg is < 0 || lv.Height is < 0) throw new ArgumentException("ความจุต้องไม่ติดลบ");
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.Locations SET CapacityWeightKg = @kg, HeightCm = @h, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE ZoneId = @id AND ISNULL([Level], 0) = @lv AND (ISNULL(CapacityWeightKg, -1) <> ISNULL(@kg, -1) OR ISNULL(HeightCm, -1) <> ISNULL(@h, -1));",
                new { id, lv = int.Parse(lv.Level), kg = lv.MaxKg, h = lv.Height, user = userId }, cancellationToken: ct));
        }
        scope.Complete();
        return id;
    }

    private static int? Num2(string? s) => int.TryParse((s ?? "").Trim(), out var n) && n is >= 0 and <= 99 ? n : null;

    public async Task<Guid> SaveLocationAsync(Guid warehouseId, LocSave body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        if (h.Status is not ("Active" or "Blocked" or "Maintenance")) throw new ArgumentException("สถานะไม่ถูกต้อง");
        if (h.Status != "Active" && Blank(h.BlockReason) is null) throw new ArgumentException("ใส่เหตุผลที่บล็อก / ซ่อมบำรุง");
        if (h.Kind is not null && !Kinds.Contains(h.Kind)) throw new ArgumentException("ชนิดตำแหน่งไม่ถูกต้อง");
        if (h.MaxQty is <= 0 || h.MaxLpn is <= 0) throw new ArgumentException("ความจุต้องมากกว่า 0 หรือเว้นว่าง");
        if (h.MaxKg is < 0 || h.W is < 0 || h.D is < 0 || h.H is < 0) throw new ArgumentException("ขนาด / น้ำหนักต้องไม่ติดลบ");
        int? a = Num2(h.Aisle), r = Num2(h.Rack), lv = Num2(h.Level), p = Num2(h.Pos);
        var code = body.Id is null && a is not null && r is not null && lv is not null && p is not null
            ? $"{a:00}-{r:00}-{lv:00}-{p:00}" : Blank(h.Code)?.ToUpperInvariant();
        if (code is null) throw new ArgumentException("กรอกทางเดิน / แร็ก / ชั้น / ช่อง ให้ครบ");
        var zoneId = await ZoneIdAsync(warehouseId, h.Zone, ct);
        var id = body.Id ?? Guid.NewGuid();
        var args = new
        {
            id, w = warehouseId, zoneId, code, kind = h.Kind, status = h.Status, reason = h.Status == "Active" ? null : Blank(h.BlockReason),
            aisle = a is null ? Blank(h.Aisle) : a.Value.ToString("00"), bay = r, level = lv, pos = p, maxQty = h.MaxQty, maxLpn = h.MaxLpn, maxKg = h.MaxKg,
            wd = h.W, ln = h.D, ht = h.H, multi = !h.SingleSku, mixLot = h.MixLot, rank = h.Rank, pick = h.PickSeq, abc = h.Abc is "A" or "B" or "C" ? h.Abc : null,
            x = h.X, y = h.Y, z = h.Z, user = userId,
        };
        using var scope = Tx();
        if (body.Id is null)
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM master.Locations WHERE WarehouseId = @w AND Code = @code", args, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"ตำแหน่ง {code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT master.Locations (Id, WarehouseId, ZoneId, Code, LocKind, Status, BlockReason, Aisle, Bay, [Level], PositionNo, MaxQuantity, MaxLpnCount, CapacityWeightKg,
    WidthCm, LengthCm, HeightCm, AllowMultipleItems, AllowMixLot, BinRank, PickSequence, AbcClass, PositionX, PositionY, PositionZ, CreatedBy)
VALUES (@id, @w, @zoneId, @code, @kind, @status, @reason, @aisle, @bay, @level, @pos, @maxQty, @maxLpn, @maxKg, @wd, @ln, @ht, @multi, @mixLot, @rank, @pick, @abc,
    @x, @y, @z, @user);", args, cancellationToken: ct));
        }
        else if (await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.Locations SET ZoneId = @zoneId, LocKind = @kind, Status = @status, BlockReason = @reason, MaxQuantity = @maxQty, MaxLpnCount = @maxLpn,
    CapacityWeightKg = @maxKg, WidthCm = @wd, LengthCm = @ln, HeightCm = @ht, AllowMultipleItems = @multi, AllowMixLot = @mixLot, BinRank = @rank,
    PickSequence = @pick, AbcClass = @abc, PositionX = @x, PositionY = @y, PositionZ = @z, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE Id = @id AND WarehouseId = @w;", args, cancellationToken: ct)) == 0)
            throw new InvalidOperationException("ไม่พบตำแหน่ง");
        scope.Complete();
        return id;
    }

    public async Task<IReadOnlyList<string>> GetLocationCodesAsync(Guid warehouseId, string zone, CancellationToken ct = default) =>
        (await _db.QueryAsync<string>(new CommandDefinition("SELECT Code FROM master.Locations WHERE WarehouseId = @w", new { w = warehouseId }, cancellationToken: ct))).ToList();

    private static IEnumerable<int> Range(int a, int b) => a <= b ? Enumerable.Range(a, b - a + 1) : Enumerable.Empty<int>();

    public async Task<int> GenerateLocationsAsync(Guid warehouseId, GenRequest g, Guid? userId, CancellationToken ct = default)
    {
        foreach (var v in new[] { g.AFrom, g.ATo, g.RFrom, g.RTo, g.LFrom, g.LTo, g.PFrom, g.PTo })
            if (v is < 1 or > 99) throw new ArgumentException("เลขทางเดิน / แร็ก / ชั้น / ช่อง ต้องอยู่ระหว่าง 01-99");
        if (!Kinds.Contains(g.Kind)) throw new ArgumentException("ชนิดตำแหน่งไม่ถูกต้อง");
        if (g.MaxQty is <= 0 || g.MaxLpn is <= 0 || g.MaxKg is < 0) throw new ArgumentException("ความจุต้องมากกว่า 0 หรือเว้นว่าง");
        var prefix = Blank(g.Prefix)?.ToUpperInvariant() ?? "";
        var rows = (from a in Range(g.AFrom, g.ATo)
                    from r in Range(g.RFrom, g.RTo)
                    where !g.SkipOdd || r % 2 == 1
                    from l in Range(g.LFrom, g.LTo)
                    from p in Range(g.PFrom, g.PTo)
                    select new
                    {
                        code = $"{prefix}{a:00}-{r:00}-{l:00}-{p:00}", aisle = a.ToString("00"), bay = r, level = l, pos = p,
                        kind = g.Level1Floor && l == 1 && g.Kind == "rack" ? "floor" : g.Kind, rank = a * 10000 + r * 100 + l,
                        x = Math.Round(r * 1.25m + (p - 1) * 0.6m, 2), y = Math.Round(a * 3.2m, 2), z = Math.Round((l - 1) * 1.5m, 2),
                    }).ToList();
        if (rows.Count == 0) throw new ArgumentException("ช่วงที่เลือกไม่มีตำแหน่ง");
        if (rows.Count > 5000) throw new ArgumentException($"สร้างได้ครั้งละไม่เกิน 5,000 ตำแหน่ง (เลือกไว้ {rows.Count:N0})");
        if (rows.Any(x => x.code.Length > 20)) throw new ArgumentException("รหัสตำแหน่งยาวเกิน 20 ตัว (ลดคำนำหน้า)");
        var zoneId = await ZoneIdAsync(warehouseId, g.Zone, ct);
        using var scope = Tx();
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
INSERT master.Locations (Id, WarehouseId, ZoneId, Code, LocKind, Status, Aisle, Bay, [Level], PositionNo, MaxQuantity, MaxLpnCount, CapacityWeightKg,
    AllowMultipleItems, BinRank, PositionX, PositionY, PositionZ, CreatedBy)
SELECT NEWID(), @w, @zoneId, j.code, j.kind, 'Active', j.aisle, j.bay, j.level, j.pos, @maxQty, @maxLpn, @maxKg, @multi, j.rank, j.x, j.y, j.z, @user
FROM OPENJSON(@json) WITH (code VARCHAR(20), kind VARCHAR(10), aisle VARCHAR(10), bay INT, level INT, pos INT, rank INT,
    x DECIMAL(10,2), y DECIMAL(10,2), z DECIMAL(10,2)) j
WHERE NOT EXISTS (SELECT 1 FROM master.Locations l WHERE l.WarehouseId = @w AND l.Code = j.code);",
            new { w = warehouseId, zoneId, json = JsonSerializer.Serialize(rows), maxQty = g.MaxQty, maxLpn = g.MaxLpn, maxKg = g.MaxKg, multi = !g.Single, user = userId },
            cancellationToken: ct, commandTimeout: 120));
        scope.Complete();
        return n;
    }

    public async Task<int> BulkLocationsAsync(Guid warehouseId, BulkRequest b, Guid? userId, CancellationToken ct = default)
    {
        var ids = (b.Ids ?? new()).Select(x => Guid.TryParse(x.StartsWith("L:") ? x[2..] : x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) throw new ArgumentException("ยังไม่ได้เลือกตำแหน่ง");
        if (ids.Length > 2000) throw new ArgumentException("เลือกได้ครั้งละไม่เกิน 2,000 ตำแหน่ง");
        var args = new { w = warehouseId, ids, reason = Blank(b.Reason), maxQty = b.MaxQty, maxKg = b.MaxKg, maxLpn = b.MaxLpn, user = userId };
        var sql = b.Action switch
        {
            "block" => Blank(b.Reason) is null ? throw new ArgumentException("ใส่เหตุผลที่บล็อก")
                : "UPDATE master.Locations SET Status = 'Blocked', BlockReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE WarehouseId = @w AND Id IN @ids AND Status <> 'Blocked';",
            "unblock" => "UPDATE master.Locations SET Status = 'Active', BlockReason = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE WarehouseId = @w AND Id IN @ids AND Status <> 'Active';",
            "cap" => b.MaxQty is <= 0 || b.MaxLpn is <= 0 || b.MaxKg is < 0 ? throw new ArgumentException("ความจุต้องมากกว่า 0")
                : b.MaxQty is null && b.MaxKg is null && b.MaxLpn is null ? throw new ArgumentException("กรอกความจุอย่างน้อย 1 ช่อง")
                : @"UPDATE master.Locations SET MaxQuantity = ISNULL(@maxQty, MaxQuantity), CapacityWeightKg = ISNULL(@maxKg, CapacityWeightKg),
                    MaxLpnCount = ISNULL(@maxLpn, MaxLpnCount), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE WarehouseId = @w AND Id IN @ids;",
            _ => throw new ArgumentException("คำสั่งไม่ถูกต้อง"),
        };
        using var scope = Tx();
        var n = await _db.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        scope.Complete();
        return n;
    }
}
