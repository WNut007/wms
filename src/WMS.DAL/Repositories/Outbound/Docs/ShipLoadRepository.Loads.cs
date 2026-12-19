using WMS.DAL.Repositories.Inventory.Serials;
using System.Data;
using Dapper;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Truck trips (outbound.Loads), carton scans onto the truck, docks.
public sealed partial class ShipLoadRepository
{
    private const string LoadCols = @"
        l.Id, l.LoadNumber AS No, l.Status, l.DockId, d.Code AS Dock, l.Kind, l.CarrierName AS Carrier, l.Route, l.Plate, l.Driver, l.Phone,
        l.Seal, l.CutOffAt AS CutOff, l.CreatedAt, COALESCE(cu.FullName, cu.Email) AS CreatedBy, l.StartedAt, COALESCE(su.FullName, su.Email) AS StartedBy,
        l.ClosedAt, COALESCE(clu.FullName, clu.Email) AS ClosedBy, l.DepartedAt, COALESCE(du.FullName, du.Email) AS DepartedBy,
        l.CancelledAt, l.CancelReason, a.Ships, a.Cartons, a.Loaded, a.Weight, a.Cod";

    private const string LoadFrom = @"
        FROM outbound.Loads l
        LEFT JOIN master.WarehouseDocks d ON d.Id = l.DockId
        LEFT JOIN security.Users cu ON cu.Id = l.CreatedBy
        LEFT JOIN security.Users su ON su.Id = l.StartedBy
        LEFT JOIN security.Users clu ON clu.Id = l.ClosedBy
        LEFT JOIN security.Users du ON du.Id = l.DepartedBy
        OUTER APPLY (SELECT COUNT(*) AS Ships, ISNULL(SUM(CASE WHEN k.N = 0 THEN 1 ELSE k.N END), 0) AS Cartons,
                            ISNULL(SUM(CASE WHEN k.N = 0 THEN CASE WHEN s.Status IN ('Loaded','Shipped','Delivered') THEN 1 ELSE 0 END ELSE k.L END), 0) AS Loaded,
                            ISNULL(SUM(k.W), 0) AS Weight, ISNULL(SUM(f.Cod), 0) AS Cod
                     FROM outbound.Shipments s
                     OUTER APPLY (SELECT COUNT(*) AS N, ISNULL(SUM(CASE WHEN c.LoadedAt IS NOT NULL THEN 1 ELSE 0 END), 0) AS L, ISNULL(SUM(c.WeightKg), 0) AS W
                                  FROM outbound.Cartons c WHERE c.ShipmentId = s.Id AND c.Status = 'Closed') k
                     OUTER APPLY (SELECT TOP 1 fo.CodAmount AS Cod FROM oms.FulfillmentOrders fo WHERE fo.SalesOrderId = s.SalesOrderId) f
                     WHERE s.LoadId = l.Id) a";

    public async Task<(IReadOnlyList<LoadRowDto> Rows, int Total, IReadOnlyList<StatusCount> Counts)> ListLoadAsync(LoadFilter f, CancellationToken ct = default)
    {
        // Active filters only, VARCHAR params, and the page's ids picked before the per-load shipment totals run.
        var args = new DynamicParameters(new { wh = f.Wh, skip = (f.Page - 1) * f.Size, take = f.Size });
        var conds = new List<string> { "l.WarehouseId = @wh" };
        var pre = "";
        if (f.Statuses is { Length: > 0 }) { conds.Add("l.Status IN @stl"); args.Add("stl", SqlParam.AnsiList(f.Statuses, 20)); }
        if (Nz(f.Search) is { } q)
        {
            // Shipment-level matches first (exact number seeks its index, contains-search only when nothing matched).
            pre = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT DISTINCT s.LoadId FROM outbound.Shipments s WHERE s.WarehouseId = @wh AND s.LoadId IS NOT NULL AND s.TrackingNumber = @qA
UNION SELECT s.LoadId FROM outbound.SalesOrders so JOIN outbound.Shipments s ON s.SalesOrderId = so.Id
      WHERE so.SoNumber = @qA AND s.WarehouseId = @wh AND s.LoadId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM #hit)
INSERT #hit SELECT DISTINCT s.LoadId FROM outbound.Shipments s WHERE s.WarehouseId = @wh AND s.LoadId IS NOT NULL AND s.TrackingNumber LIKE @qlA
UNION SELECT s.LoadId FROM outbound.SalesOrders so JOIN outbound.Shipments s ON s.SalesOrderId = so.Id
      WHERE so.WarehouseId = @wh AND so.SoNumber LIKE @qlA AND s.WarehouseId = @wh AND s.LoadId IS NOT NULL;
";
            conds.Add("(l.LoadNumber LIKE @qlA OR l.Plate LIKE @ql OR l.Driver LIKE @ql OR l.Id IN (SELECT Id FROM #hit))");
            args.Add("qA", SqlParam.Ansi(q.Trim(), 100));
            args.Add("ql", "%" + q + "%");
            args.Add("qlA", SqlParam.AnsiLike(q));
        }
        if (Nz(f.Carrier) is { } carrier) { conds.Add("l.CarrierName = @carrier"); args.Add("carrier", carrier); } // NVARCHAR (Thai names)
        if (f.DockId is { } dock) { conds.Add("l.DockId = @dock"); args.Add("dock", dock); }
        var where = "WHERE " + string.Join(" AND ", conds);
        const string order = @"CASE l.Status WHEN 'Loading' THEN 0 WHEN 'Closed' THEN 1 WHEN 'Planned' THEN 2 ELSE 3 END,
         CASE WHEN l.Status IN ('Departed','Cancelled') THEN l.CreatedAt END DESC, l.CutOffAt, l.LoadNumber";
        using var m = await _db.QueryMultipleAsync(Cmd($@"{pre}
WITH pg AS (SELECT l.Id, ROW_NUMBER() OVER (ORDER BY {order}) AS rn FROM outbound.Loads l {where}
            ORDER BY {order} OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY)
SELECT {LoadCols} {LoadFrom} JOIN pg ON pg.Id = l.Id ORDER BY pg.rn;
SELECT COUNT(*) FROM outbound.Loads l {where};
SELECT l.Status, COUNT(*) AS Count FROM outbound.Loads l WHERE l.WarehouseId = @wh GROUP BY l.Status;", args, ct));
        return ((await m.ReadAsync<LoadRowDto>()).ToList(), await m.ReadSingleAsync<int>(), (await m.ReadAsync<StatusCount>()).ToList());
    }

    public async Task<LoadRowDto?> GetLoadAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<LoadRowDto>(Cmd($"SELECT {LoadCols} {LoadFrom} WHERE l.Id = @id AND l.WarehouseId = @wh;", new { wh, id }, ct));

    public async Task<IReadOnlyList<ShipRowDto>> GetLoadShipsAsync(Guid wh, Guid loadId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ShipRowDto>(Cmd($"SELECT {ShipCols} {ShipFrom} WHERE s.LoadId = @loadId AND so.WarehouseId = @wh ORDER BY so.SoNumber;", new { wh, loadId }, ct))).ToList();

    public async Task<IReadOnlyList<ShipRowDto>> ReadyForAsync(Guid wh, string carrier, DateTime? cutOff, CancellationToken ct = default) =>
        (await _db.QueryAsync<ShipRowDto>(Cmd($@"
SELECT {ShipCols} {ShipFrom}
WHERE s.WarehouseId = @wh AND s.Status = 'Ready' AND s.LoadId IS NULL AND s.CarrierName = @carrier
  AND (@cut IS NULL OR COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) <= @cut)
ORDER BY ShipBy, so.SoNumber;", new { wh, carrier, cut = cutOff }, ct))).ToList();

    public async Task<IReadOnlyList<LoadRowDto>> OpenLoadsAsync(Guid wh, string? carrier, CancellationToken ct = default) =>
        (await _db.QueryAsync<LoadRowDto>(Cmd($@"
SELECT {LoadCols} {LoadFrom}
WHERE l.WarehouseId = @wh AND l.Status IN ('Planned','Loading') AND (@carrier IS NULL OR l.CarrierName = @carrier)
ORDER BY l.CutOffAt, l.LoadNumber;", new { wh, carrier = Nz(carrier) }, ct))).ToList();

    private const string AttachSql = @"
UPDATE s SET LoadId = @load, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = s.Version + 1
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE so.WarehouseId = @wh AND s.Status = 'Ready' AND s.LoadId IS NULL AND s.CarrierName = @carrier";

    public async Task<Guid> CreateLoadAsync(Guid wh, LoadRowDto l, string take, Guid? user, CancellationToken ct = default) =>
        await Tx(async tx =>
        {
            var id = Guid.NewGuid();
            var prefix = "LD-" + DateTime.UtcNow.AddHours(7).ToString("yyMM") + "-";
            var last = await _db.ExecuteScalarAsync<int?>(Cmd(
                "SELECT MAX(TRY_CAST(RIGHT(LoadNumber, 4) AS INT)) FROM outbound.Loads WITH (UPDLOCK, HOLDLOCK) WHERE LoadNumber LIKE @p + '%';",
                new { p = prefix }, ct, tx)) ?? 0;
            l.No = prefix + (last + 1).ToString("0000");
            await _db.ExecuteAsync(Cmd(@"
INSERT INTO outbound.Loads (Id, LoadNumber, WarehouseId, DockId, Kind, CarrierName, Route, Plate, Driver, Phone, CutOffAt, Status, CreatedBy)
VALUES (@id, @no, @wh, @dock, @kind, @carrier, @route, @plate, @driver, @phone, @cut, 'Planned', @u);",
                new { id, no = l.No, wh, dock = l.DockId, kind = l.Kind, carrier = l.Carrier, route = Nz(l.Route), plate = Nz(l.Plate),
                      driver = Nz(l.Driver), phone = Nz(l.Phone), cut = l.CutOff, u = user }, ct, tx));
            if (take is "all" or "cut")
                await _db.ExecuteAsync(Cmd(AttachSql + @"
  AND (@cut IS NULL OR COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) <= @cut);",
                    new { load = id, wh, carrier = l.Carrier, cut = take == "cut" ? l.CutOff : null, u = user }, ct, tx));
            return id;
        });

    public async Task<string?> UpdateLoadAsync(Guid wh, Guid id, Guid? dockId, string? plate, string? driver, string? phone, string? seal, Guid? user, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Loads SET
    DockId = CASE WHEN Status IN ('Planned','Loading') THEN @dock ELSE DockId END,
    Plate = CASE WHEN Status IN ('Planned','Loading') THEN @plate ELSE Plate END,
    Driver = CASE WHEN Status IN ('Planned','Loading') THEN @driver ELSE Driver END,
    Phone = CASE WHEN Status IN ('Planned','Loading') THEN @phone ELSE Phone END,
    Seal = @seal, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @id AND WarehouseId = @wh AND Status IN ('Planned','Loading','Closed');",
            new { wh, id, dock = dockId, plate = Nz(plate), driver = Nz(driver), phone = Nz(phone), seal = Nz(seal), u = user }, ct));
        return n == 1 ? null : "รอบรถนี้ออกไปแล้วหรือถูกยกเลิก แก้ไม่ได้";
    }

    private Task<LoadRowDto?> LockLoadAsync(Guid wh, Guid id, IDbTransaction tx, CancellationToken ct) =>
        _db.QuerySingleOrDefaultAsync<LoadRowDto>(Cmd(
            "SELECT Id, LoadNumber AS No, Status, CarrierName AS Carrier, Kind, DockId FROM outbound.Loads WITH (UPDLOCK) WHERE Id = @id AND WarehouseId = @wh;",
            new { wh, id }, ct, tx));

    public async Task<(int Added, string? Error)> AddToLoadAsync(Guid wh, Guid loadId, IReadOnlyCollection<Guid> shipIds, Guid? user, CancellationToken ct = default) =>
        await Tx<(int, string?)>(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return (0, "ไม่พบรอบรถ");
            if (l.Status is not ("Planned" or "Loading")) return (0, $"รอบรถ {l.No} ปิดแล้ว เพิ่มออเดอร์ไม่ได้");
            var n = await _db.ExecuteAsync(Cmd(AttachSql + " AND s.Id IN @ids;", new { load = loadId, wh, carrier = l.Carrier, ids = shipIds, u = user }, ct, tx));
            return (n, n == 0 ? $"เพิ่มได้เฉพาะออเดอร์ที่พร้อมโหลด ขนส่ง {l.Carrier} และยังไม่อยู่ในรอบรถ" : null);
        });

    // Back to "ready": off the load, cartons off the truck.
    private const string DetachSql = @"
UPDATE c SET LoadedAt = NULL, LoadedBy = NULL
FROM outbound.Cartons c JOIN outbound.Shipments s ON s.Id = c.ShipmentId
WHERE s.LoadId = @load AND s.Id IN @ids;
UPDATE outbound.Shipments SET LoadId = NULL, Status = 'Ready', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE LoadId = @load AND Id IN @ids;";

    public async Task<string?> RemoveFromLoadAsync(Guid wh, Guid loadId, Guid shipId, Guid? user, CancellationToken ct = default) =>
        await Tx<string?>(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return "ไม่พบรอบรถ";
            if (l.Status is not ("Planned" or "Loading")) return $"รอบรถ {l.No} ปิดแล้ว เอาออเดอร์ออกไม่ได้";
            await _db.ExecuteAsync(Cmd(DetachSql, new { load = loadId, ids = new[] { shipId }, u = user }, ct, tx));
            return null;
        });

    private sealed class NextCarton { public Guid Id { get; set; } public string No { get; set; } = ""; }

    private sealed class ScanHit
    {
        public Guid ShipmentId { get; set; }
        public string So { get; set; } = "";
        public string? Customer { get; set; }
        public string? Carrier { get; set; }
        public string Status { get; set; } = "";
        public Guid? LoadId { get; set; }
        public string? LoadNo { get; set; }
        public Guid? CartonId { get; set; }
        public string? CartonNo { get; set; }
        public DateTime? LoadedAt { get; set; }
        public bool ByCarton { get; set; }
    }

    // Carton label (CTN-…), tracking number or SO number. A ready order of the same carrier that is not on a load yet
    // joins this load on its first scan (orders packed while the truck is loading).
    public async Task<ScanResult> ScanAsync(Guid wh, Guid loadId, string code, Guid? user, CancellationToken ct = default) =>
        await Tx(async tx =>
        {
            var v = code.Trim();
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return new ScanResult("err", "ไม่พบรอบรถ", "");
            if (l.Status is not ("Planned" or "Loading")) return new ScanResult("err", $"รอบรถ {l.No} ปิดแล้ว", "สแกนเพิ่มไม่ได้");
            var hit = await _db.QueryFirstOrDefaultAsync<ScanHit>(Cmd(@"
SELECT TOP 1 s.Id AS ShipmentId, so.SoNumber AS So, COALESCE(x.RecipientName, cu.Name) AS Customer, s.CarrierName AS Carrier, s.Status, s.LoadId,
       ld.LoadNumber AS LoadNo, c.Id AS CartonId, c.CartonNumber AS CartonNo, c.LoadedAt, CAST(CASE WHEN c.Id IS NULL THEN 0 ELSE 1 END AS BIT) AS ByCarton
FROM outbound.Shipments s
JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
LEFT JOIN master.Customers cu ON cu.Id = so.CustomerId
LEFT JOIN outbound.Loads ld ON ld.Id = s.LoadId
LEFT JOIN outbound.Cartons c ON c.ShipmentId = s.Id AND c.Status = 'Closed' AND c.CartonNumber = @v
OUTER APPLY (SELECT TOP 1 co.RecipientName FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId WHERE fo.SalesOrderId = so.Id) x
WHERE so.WarehouseId = @wh AND s.Status <> 'Cancelled'
  AND (c.Id IS NOT NULL OR s.TrackingNumber = @v OR so.SoNumber = @v)
ORDER BY CASE WHEN c.Id IS NOT NULL THEN 0 ELSE 1 END;", new { wh, v }, ct, tx));
            if (hit is null)
            {
                var packing = await _db.ExecuteScalarAsync<string?>(Cmd(@"
SELECT TOP 1 so.SoNumber FROM outbound.Cartons c JOIN outbound.PackTasks pt ON pt.Id = c.PackTaskId JOIN outbound.SalesOrders so ON so.Id = pt.SalesOrderId
WHERE c.CartonNumber = @v AND so.WarehouseId = @wh;", new { wh, v }, ct, tx));
                return packing is not null
                    ? new ScanResult("err", "กล่องนี้ยังแพ็กไม่เสร็จ", $"{v} ของ {packing} · ปิดออเดอร์ที่โต๊ะแพ็กก่อน ห้ามขึ้นรถ")
                    : new ScanResult("err", "ไม่รู้จักรหัสนี้", "สแกนป้ายกล่อง (CTN-…) เลขพัสดุ หรือเลขที่ SO");
            }
            var added = false;
            if (hit.LoadId != loadId)
            {
                if (hit.LoadId is not null)
                    return new ScanResult("err", "ไม่ใช่กล่องของรอบนี้", $"{hit.So} อยู่ในรอบรถ {hit.LoadNo} · ห้ามขึ้นรถคันนี้", hit.CartonNo, hit.So);
                if (hit.Carrier != l.Carrier)
                    return new ScanResult("err", "ขนส่งไม่ตรงกับรอบนี้", $"{hit.So} ส่งกับ {hit.Carrier ?? "ยังไม่ระบุขนส่ง"} · รอบนี้ {l.Carrier}", hit.CartonNo, hit.So);
                if (hit.Status != "Ready")
                    return new ScanResult("err", "ออเดอร์ยังไม่พร้อมโหลด", hit.Status == "Pending" ? $"{hit.So} ยังไม่มีเลขพัสดุ / ป้ายจ่าหน้า" : $"{hit.So} สถานะ {hit.Status}", hit.CartonNo, hit.So);
                await _db.ExecuteAsync(Cmd("UPDATE outbound.Shipments SET LoadId = @load, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1 WHERE Id = @s;",
                    new { load = loadId, s = hit.ShipmentId, u = user }, ct, tx));
                added = true;
            }
            string? cartonNo = hit.CartonNo;
            if (hit.ByCarton)
            {
                if (hit.LoadedAt is not null)
                    return new ScanResult("dup", "สแกนซ้ำ", $"{hit.CartonNo} ขึ้นรถไปแล้วตอน {hit.LoadedAt.Value.AddHours(7):HH:mm}", hit.CartonNo, hit.So);
                await _db.ExecuteAsync(Cmd("UPDATE outbound.Cartons SET LoadedAt = SYSUTCDATETIME(), LoadedBy = @u WHERE Id = @c;", new { c = hit.CartonId, u = user }, ct, tx));
            }
            else
            {
                // tracking / SO: next carton not on the truck yet (or the whole order when it has no cartons).
                var next = await _db.QueryFirstOrDefaultAsync<NextCarton>(Cmd(@"
SELECT TOP 1 Id, CartonNumber AS No FROM outbound.Cartons WHERE ShipmentId = @s AND Status = 'Closed' AND LoadedAt IS NULL ORDER BY Seq;",
                    new { s = hit.ShipmentId }, ct, tx));
                var any = await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM outbound.Cartons WHERE ShipmentId = @s AND Status = 'Closed';", new { s = hit.ShipmentId }, ct, tx));
                if (next is not null)
                {
                    var n = next;
                    await _db.ExecuteAsync(Cmd("UPDATE outbound.Cartons SET LoadedAt = SYSUTCDATETIME(), LoadedBy = @u WHERE Id = @c;", new { c = n.Id, u = user }, ct, tx));
                    cartonNo = n.No;
                }
                else if (any > 0 || hit.Status == "Loaded")
                    return new ScanResult("dup", "สแกนซ้ำ", $"{hit.So} ขึ้นรถครบทุกกล่องแล้ว", null, hit.So);
                else cartonNo = hit.So;
            }
            var left = await SyncShipmentAsync(hit.ShipmentId, user, tx, ct);
            await StartLoadingAsync(loadId, l.DockId, user, tx, ct);
            return new ScanResult("ok", $"{cartonNo} ขึ้นรถแล้ว",
                $"{hit.So} · {hit.Customer}{(left > 0 ? $" · เหลืออีก {left} กล่องในออเดอร์นี้" : " · ออเดอร์นี้ครบแล้ว")}{(added ? " · เพิ่มเข้ารอบนี้แล้ว" : "")}",
                cartonNo, hit.So, added);
        });

    public async Task<ScanResult> UnscanAsync(Guid wh, Guid loadId, string cartonNo, Guid? user, CancellationToken ct = default) =>
        await Tx(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null || l.Status is not ("Planned" or "Loading")) return new ScanResult("err", "รอบรถนี้ปิดแล้ว", "ยกกล่องลงไม่ได้");
            var sid = await _db.ExecuteScalarAsync<Guid?>(Cmd(@"
SELECT c.ShipmentId FROM outbound.Cartons c JOIN outbound.Shipments s ON s.Id = c.ShipmentId
WHERE c.CartonNumber = @no AND s.LoadId = @load AND c.LoadedAt IS NOT NULL;", new { no = cartonNo, load = loadId }, ct, tx));
            if (sid is null)
            {
                // order packed without cartons: the SO number stands for the parcel
                sid = await _db.ExecuteScalarAsync<Guid?>(Cmd(@"
SELECT s.Id FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE so.SoNumber = @no AND s.LoadId = @load AND s.Status = 'Loaded';", new { no = cartonNo, load = loadId }, ct, tx));
                if (sid is null) return new ScanResult("err", "ไม่พบกล่องนี้บนรถ", cartonNo);
                await _db.ExecuteAsync(Cmd("UPDATE outbound.Shipments SET Status = 'Ready', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @s;", new { s = sid, u = user }, ct, tx));
            }
            else
            {
                await _db.ExecuteAsync(Cmd("UPDATE outbound.Cartons SET LoadedAt = NULL, LoadedBy = NULL WHERE CartonNumber = @no AND ShipmentId = @s;", new { no = cartonNo, s = sid }, ct, tx));
                await SyncShipmentAsync(sid.Value, user, tx, ct);
            }
            return new ScanResult("warn", $"ยก {cartonNo} ลงจากรถ", "กล่องกลับเป็นรอสแกน", cartonNo);
        });

    // Shipment status from its carton scans; returns cartons still to load.
    private async Task<int> SyncShipmentAsync(Guid shipmentId, Guid? user, IDbTransaction tx, CancellationToken ct) =>
        await _db.ExecuteScalarAsync<int>(Cmd(@"
DECLARE @n INT, @l INT;
SELECT @n = COUNT(*), @l = ISNULL(SUM(CASE WHEN LoadedAt IS NOT NULL THEN 1 ELSE 0 END), 0) FROM outbound.Cartons WHERE ShipmentId = @s AND Status = 'Closed';
UPDATE outbound.Shipments SET Status = CASE WHEN @n = 0 OR @l = @n THEN 'Loaded' WHEN @l > 0 THEN 'Loading' ELSE 'Ready' END,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @s;
SELECT @n - @l;", new { s = shipmentId, u = user }, ct, tx));

    private async Task StartLoadingAsync(Guid loadId, Guid? dockId, Guid? user, IDbTransaction tx, CancellationToken ct) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Loads SET Status = 'Loading', StartedAt = SYSUTCDATETIME(), StartedBy = @u, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @load AND Status = 'Planned';
IF @dock IS NOT NULL UPDATE master.WarehouseDocks SET Status = 'Occupied', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @dock AND Status = 'Available';",
            new { load = loadId, dock = dockId, u = user }, ct, tx));

    private async Task ReleaseDockAsync(Guid? dockId, Guid? user, IDbTransaction tx, CancellationToken ct)
    {
        if (dockId is null) return;
        await _db.ExecuteAsync(Cmd(@"
UPDATE master.WarehouseDocks SET Status = 'Available', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @dock AND Status = 'Occupied' AND NOT EXISTS (SELECT 1 FROM outbound.Loads WHERE DockId = @dock AND Status IN ('Loading','Closed'));",
            new { dock = dockId, u = user }, ct, tx));
    }

    // Orders not fully on the truck leave the load (back to ready, cartons off) for the next trip.
    public async Task<(int Removed, string? Error)> CloseLoadAsync(Guid wh, Guid loadId, string? seal, Guid? user, CancellationToken ct = default) =>
        await Tx<(int, string?)>(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return (0, "ไม่พบรอบรถ");
            if (l.Status is not ("Planned" or "Loading")) return (0, $"รอบรถ {l.No} ปิดไปแล้ว");
            var part = (await _db.QueryAsync<Guid>(Cmd("SELECT Id FROM outbound.Shipments WHERE LoadId = @load AND Status <> 'Loaded';", new { load = loadId }, ct, tx))).ToList();
            var full = await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM outbound.Shipments WHERE LoadId = @load AND Status = 'Loaded';", new { load = loadId }, ct, tx));
            if (full == 0) return (0, "ยังไม่มีออเดอร์ที่ขึ้นรถครบ · สแกนกล่องขึ้นรถก่อนปิดรถ");
            if (part.Count > 0) await _db.ExecuteAsync(Cmd(DetachSql, new { load = loadId, ids = part, u = user }, ct, tx));
            await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Loads SET Status = 'Closed', Seal = COALESCE(@seal, Seal), ClosedAt = SYSUTCDATETIME(), ClosedBy = @u,
       StartedAt = ISNULL(StartedAt, SYSUTCDATETIME()), StartedBy = ISNULL(StartedBy, @u),
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @load;", new { load = loadId, seal = Nz(seal), u = user }, ct, tx));
            return (part.Count, null);
        });

    // Driver signed: every order on the truck is shipped (SO Shipped, OMS parcel handed over).
    public async Task<string?> DepartAsync(Guid wh, Guid loadId, Guid? user, CancellationToken ct = default) =>
        await Tx<string?>(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return "ไม่พบรอบรถ";
            if (l.Status != "Closed") return "ต้องปิดรถก่อน แล้วให้คนขับเซ็นรับ";
            await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Shipments SET Status = 'Shipped', ShippedAt = SYSUTCDATETIME(), ShippedBy = @u,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE LoadId = @load AND Status = 'Loaded';
UPDATE so SET Status = 'Shipped', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = so.Version + 1
FROM outbound.SalesOrders so JOIN outbound.Shipments s ON s.SalesOrderId = so.Id
WHERE s.LoadId = @load AND so.Status = 'Packed';
UPDATE p SET Status = 'HandedOver', HandedOverAt = SYSUTCDATETIME(), ShipmentId = s.Id, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
FROM shipping.Parcels p JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
JOIN outbound.Shipments s ON s.SalesOrderId = fo.SalesOrderId
WHERE s.LoadId = @load AND p.Status IN ('Created','LabelReady');
UPDATE outbound.Loads SET Status = 'Departed', DepartedAt = SYSUTCDATETIME(), DepartedBy = @u, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @load;" + SerialShipSql.For("SELECT SalesOrderId, Id, ShipmentNumber FROM outbound.Shipments WHERE LoadId = @load AND Status = 'Shipped'"),
                new { load = loadId, u = user }, ct, tx));
            await ReleaseDockAsync(l.DockId, user, tx, ct);
            return null;
        });

    public async Task<string?> CancelLoadAsync(Guid wh, Guid loadId, string? reason, Guid? user, CancellationToken ct = default) =>
        await Tx<string?>(async tx =>
        {
            var l = await LockLoadAsync(wh, loadId, tx, ct);
            if (l is null) return "ไม่พบรอบรถ";
            if (l.Status is not ("Planned" or "Loading" or "Closed")) return $"รอบรถ {l.No} ออกไปแล้วหรือยกเลิกแล้ว";
            var ids = (await _db.QueryAsync<Guid>(Cmd("SELECT Id FROM outbound.Shipments WHERE LoadId = @load;", new { load = loadId }, ct, tx))).ToList();
            if (ids.Count > 0) await _db.ExecuteAsync(Cmd(DetachSql, new { load = loadId, ids, u = user }, ct, tx));
            await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Loads SET Status = 'Cancelled', CancelledAt = SYSUTCDATETIME(), CancelledBy = @u, CancelReason = @r,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1 WHERE Id = @load;", new { load = loadId, r = Nz(reason), u = user }, ct, tx));
            await ReleaseDockAsync(l.DockId, user, tx, ct);
            return null;
        });

    // ---------- docks ----------
    private const string DockSql = @"
SELECT d.Id, d.Code, d.Name, d.Type, d.Status, d.Capacity, d.IsActive, d.CreatedAt, d.UpdatedAt,
       (SELECT COUNT(*) FROM outbound.Loads l WHERE l.DockId = d.Id AND l.Status IN ('Planned','Loading','Closed')) AS OpenLoads,
       (SELECT TOP 1 l.LoadNumber FROM outbound.Loads l WHERE l.DockId = d.Id AND l.Status IN ('Loading','Closed') ORDER BY l.StartedAt DESC) AS CurrentLoad,
       (SELECT COUNT(*) FROM outbound.Loads l WHERE l.DockId = d.Id AND l.CreatedAt >= DATEADD(HOUR, -7, CAST(CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE) AS DATETIME2))) AS LoadsToday
FROM master.WarehouseDocks d";

    public async Task<IReadOnlyList<DockRow>> ListDocksAsync(Guid wh, string? search, CancellationToken ct = default) =>
        (await _db.QueryAsync<DockRow>(Cmd(DockSql + @"
WHERE d.WarehouseId = @wh AND (@q IS NULL OR d.Code LIKE @ql OR d.Name LIKE @ql) ORDER BY d.Code;",
            new { wh, q = Nz(search), ql = "%" + (Nz(search) ?? "") + "%" }, ct))).ToList();

    public async Task<DockRow?> GetDockAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<DockRow>(Cmd(DockSql + " WHERE d.WarehouseId = @wh AND d.Id = @id;", new { wh, id }, ct));

    public async Task<(Guid Id, string? Error)> SaveDockAsync(Guid wh, DockRow d, Guid? user, CancellationToken ct = default)
    {
        var dup = await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM master.WarehouseDocks WHERE WarehouseId = @wh AND Code = @code AND Id <> @id;",
            new { wh, code = d.Code.Trim(), id = d.Id }, ct));
        if (dup > 0) return (d.Id, $"รหัสช่องโหลด {d.Code} มีอยู่แล้วในคลังนี้");
        var p = new { wh, id = d.Id == Guid.Empty ? Guid.NewGuid() : d.Id, code = d.Code.Trim().ToUpperInvariant(), name = Nz(d.Name), d.Type, d.Status, d.Capacity, d.IsActive, u = user };
        if (d.Id == Guid.Empty)
        {
            await _db.ExecuteAsync(Cmd(@"INSERT INTO master.WarehouseDocks (Id, WarehouseId, Code, Name, Type, Status, Capacity, IsActive, CreatedAt, CreatedBy)
VALUES (@id, @wh, @code, @name, @Type, @Status, @Capacity, @IsActive, SYSUTCDATETIME(), @u);", p, ct));
            return (p.id, null);
        }
        var n = await _db.ExecuteAsync(Cmd(@"UPDATE master.WarehouseDocks SET Code = @code, Name = @name, Type = @Type, Status = @Status, Capacity = @Capacity,
       IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @id AND WarehouseId = @wh;", p, ct));
        return n == 1 ? (p.id, null) : (p.id, "ไม่พบช่องโหลด");
    }
}
