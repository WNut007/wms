using WMS.DAL.Repositories.Inventory.Serials;
using System.Data;
using Dapper;
using WMS.DAL.Common;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Shipping + loading (migration 20261216_046): shipments (one per packed order), truck trips (outbound.Loads),
// carton scans onto the truck, docks (master.WarehouseDocks). Every read and write is scoped to one warehouse
// (SalesOrders.WarehouseId / Loads.WarehouseId / WarehouseDocks.WarehouseId).
// Multi-step writes run on one open connection with a local SqlTransaction (no TransactionScope -> no MSDTC).
public interface IShipLoadRepository
{
    // shipments
    Task EnsureShipmentsAsync(Guid wh, CancellationToken ct = default);
    /// <summary>Hand a packed order over without a truck trip (customer pick-up, carrier collects at the counter, own delivery).
    /// Returns (shipment number, error).</summary>
    Task<(string? No, string? Error)> ShipDirectAsync(Guid wh, Guid salesOrderId, string method, string? receiver, string? note, Guid? user, CancellationToken ct = default);
    Task<(IReadOnlyList<ShipRowDto> Rows, int Total, IReadOnlyList<StatusCount> Counts)> ListShipAsync(ShipFilter f, CancellationToken ct = default);
    Task<ShipRowDto?> GetShipAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ShipCartonDto>> GetCartonsAsync(Guid wh, Guid? shipmentId, Guid? loadId, CancellationToken ct = default);
    Task<IReadOnlyList<TrackEventDto>> GetTrackingEventsAsync(Guid shipmentId, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetCarriersAsync(Guid wh, CancellationToken ct = default);
    Task<string?> SetTrackingAsync(Guid wh, Guid id, string? tracking, Guid? user, CancellationToken ct = default);
    Task<int> RequestTrackingAsync(Guid wh, IReadOnlyCollection<Guid> ids, Guid? user, CancellationToken ct = default);
    Task<int> ChangeCarrierAsync(Guid wh, IReadOnlyCollection<Guid> ids, string carrier, Guid? user, CancellationToken ct = default);
    Task MarkLabelPrintedAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<string?> SetDeliveryAsync(Guid wh, Guid id, bool delivered, string? note, Guid? user, CancellationToken ct = default);

    // loads
    Task<(IReadOnlyList<LoadRowDto> Rows, int Total, IReadOnlyList<StatusCount> Counts)> ListLoadAsync(LoadFilter f, CancellationToken ct = default);
    Task<LoadRowDto?> GetLoadAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ShipRowDto>> GetLoadShipsAsync(Guid wh, Guid loadId, CancellationToken ct = default);
    Task<IReadOnlyList<ShipRowDto>> ReadyForAsync(Guid wh, string carrier, DateTime? cutOff, CancellationToken ct = default);
    Task<IReadOnlyList<LoadRowDto>> OpenLoadsAsync(Guid wh, string? carrier, CancellationToken ct = default);
    Task<Guid> CreateLoadAsync(Guid wh, LoadRowDto l, string take, Guid? user, CancellationToken ct = default);
    Task<string?> UpdateLoadAsync(Guid wh, Guid id, Guid? dockId, string? plate, string? driver, string? phone, string? seal, Guid? user, CancellationToken ct = default);
    Task<(int Added, string? Error)> AddToLoadAsync(Guid wh, Guid loadId, IReadOnlyCollection<Guid> shipIds, Guid? user, CancellationToken ct = default);
    Task<string?> RemoveFromLoadAsync(Guid wh, Guid loadId, Guid shipId, Guid? user, CancellationToken ct = default);
    Task<ScanResult> ScanAsync(Guid wh, Guid loadId, string code, Guid? user, CancellationToken ct = default);
    Task<ScanResult> UnscanAsync(Guid wh, Guid loadId, string cartonNo, Guid? user, CancellationToken ct = default);
    Task<(int Removed, string? Error)> CloseLoadAsync(Guid wh, Guid loadId, string? seal, Guid? user, CancellationToken ct = default);
    Task<string?> DepartAsync(Guid wh, Guid loadId, Guid? user, CancellationToken ct = default);
    Task<string?> CancelLoadAsync(Guid wh, Guid loadId, string? reason, Guid? user, CancellationToken ct = default);

    // docks
    Task<IReadOnlyList<DockRow>> ListDocksAsync(Guid wh, string? search, CancellationToken ct = default);
    Task<DockRow?> GetDockAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<(Guid Id, string? Error)> SaveDockAsync(Guid wh, DockRow d, Guid? user, CancellationToken ct = default);
}

public interface IShipLoadRepositoryFactory { IShipLoadRepository For(Guid tenantId); }

public sealed class ShipLoadRepositoryFactory : IShipLoadRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public ShipLoadRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IShipLoadRepository For(Guid tenantId) => new ShipLoadRepository(_cf.CreateConnection(tenantId));
}

public sealed record StatusCount(string Status, int Count);
public sealed record ShipFilter(Guid Wh, string[]? Statuses, string? Search, string? Carrier, string? InLoad, string? Sort, int Page, int Size);
public sealed record LoadFilter(Guid Wh, string[]? Statuses, string? Search, string? Carrier, Guid? DockId, int Page, int Size);

public sealed class ShipRowDto
{
    public Guid Id { get; set; }
    public string No { get; set; } = "";
    public string So { get; set; } = "";
    public Guid SalesOrderId { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public string? Customer { get; set; }
    public string? Province { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public string? Carrier { get; set; }
    public string? Tracking { get; set; }
    public DateTime? LabelPrintedAt { get; set; }
    public decimal Cod { get; set; }
    public string Status { get; set; } = "";
    public DateTime PackedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? ShipBy { get; set; }
    public DateTime? ShippedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? ProblemAt { get; set; }
    public string? ProblemNote { get; set; }
    public string? Notes { get; set; }
    public int Cartons { get; set; }
    public int Loaded { get; set; }
    public decimal Weight { get; set; }
    public Guid? LoadId { get; set; }
    public string? LoadNo { get; set; }
    public string? PackedBy { get; set; }
}

public sealed class ShipCartonDto
{
    public Guid? Id { get; set; }
    public string No { get; set; } = "";
    public Guid ShipmentId { get; set; }
    public string So { get; set; } = "";
    public string? Tracking { get; set; }
    public string? Customer { get; set; }
    public string? Province { get; set; }
    public decimal Weight { get; set; }
    public string? Box { get; set; }
    public string? Dims { get; set; }
    public DateTime? LoadedAt { get; set; }
    public string? LoadedBy { get; set; }
    public DateTime? ClosedAt { get; set; }
}

public sealed class TrackEventDto
{
    public DateTime OccurredAt { get; set; }
    public string? EventCode { get; set; }
    public string? Description { get; set; }
    public string? Location { get; set; }
}

public sealed class LoadRowDto
{
    public Guid Id { get; set; }
    public string No { get; set; } = "";
    public string Status { get; set; } = "Planned";
    public Guid? DockId { get; set; }
    public string? Dock { get; set; }
    public string Kind { get; set; } = "carrier";
    public string Carrier { get; set; } = "";
    public string? Route { get; set; }
    public string? Plate { get; set; }
    public string? Driver { get; set; }
    public string? Phone { get; set; }
    public string? Seal { get; set; }
    public DateTime? CutOff { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? StartedAt { get; set; }
    public string? StartedBy { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
    public DateTime? DepartedAt { get; set; }
    public string? DepartedBy { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    public int Ships { get; set; }
    public int Cartons { get; set; }
    public int Loaded { get; set; }
    public decimal Weight { get; set; }
    public decimal Cod { get; set; }
}

public sealed class DockRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string? Name { get; set; }
    public string Type { get; set; } = "Shipping";
    public string Status { get; set; } = "Available";
    public int? Capacity { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int OpenLoads { get; set; }
    public string? CurrentLoad { get; set; }
    public int LoadsToday { get; set; }
}

// Ok: loaded. Dup: already on the truck. Err: refused. Message is shown to the loader as is.
public sealed record ScanResult(string Kind, string Title, string Detail, string? CartonNo = null, string? So = null, bool Added = false);

public sealed partial class ShipLoadRepository : IShipLoadRepository
{
    public const string OwnTruck = "รถบริษัท";
    private readonly IDbConnection _db;
    public ShipLoadRepository(IDbConnection db) => _db = db;

    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct, IDbTransaction? tx = null) => new(sql, p, tx, cancellationToken: ct);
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

    // Shipment row (one per sales order). Status 'Pending' is shown as 'Packed' (waiting label / tracking).
    // Orders packed without cartons (legacy desktop pack) count as one parcel, loaded when the shipment is Loaded.
    internal const string ShipCols = @"
        s.Id, s.ShipmentNumber AS No, so.SoNumber AS So, so.Id AS SalesOrderId, x.ChannelCode, x.ChannelName,
        COALESCE(x.RecipientName, cu.Name) AS Customer, x.Province, x.Address, x.RecipientPhone AS Phone,
        s.CarrierName AS Carrier, s.TrackingNumber AS Tracking, s.LabelPrintedAt, ISNULL(x.CodAmount, 0) AS Cod,
        CASE s.Status WHEN 'Pending' THEN 'Packed' ELSE s.Status END AS Status,
        s.GeneratedAt AS PackedAt, s.ReadyAt, COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2)) AS ShipBy,
        s.ShippedAt, s.DeliveredAt, s.ProblemAt, s.ProblemNote, s.Notes,
        CASE WHEN k.N = 0 THEN 1 ELSE k.N END AS Cartons,
        CASE WHEN k.N = 0 THEN CASE WHEN s.Status IN ('Loaded','Shipped','Delivered') THEN 1 ELSE 0 END ELSE k.L END AS Loaded,
        k.W AS Weight, s.LoadId, ld.LoadNumber AS LoadNo";

    internal const string ShipFrom = @"
        FROM outbound.Shipments s
        JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
        LEFT JOIN master.Customers cu ON cu.Id = so.CustomerId
        LEFT JOIN outbound.Loads ld ON ld.Id = s.LoadId
        OUTER APPLY (SELECT TOP 1 ch.Code AS ChannelCode, ch.Name AS ChannelName, co.RecipientName, co.RecipientPhone, co.Province,
                            CONCAT_WS(' ', co.AddressLine, co.SubDistrict, co.District, co.Province, co.PostalCode) AS Address,
                            fo.CodAmount
                     FROM oms.FulfillmentOrders fo
                     JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                     LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
                     WHERE fo.SalesOrderId = so.Id) x
        OUTER APPLY (SELECT COUNT(*) AS N, ISNULL(SUM(CASE WHEN c.LoadedAt IS NOT NULL THEN 1 ELSE 0 END), 0) AS L,
                            ISNULL(SUM(c.WeightKg), 0) AS W
                     FROM outbound.Cartons c WHERE c.ShipmentId = s.Id AND c.Status = 'Closed') k";

    // Shipment for every packed order of the warehouse that has none yet (pack station / desktop pack both end at
    // SO Packed); carrier from the OMS order, tracking from the OMS parcel when the label already exists.
    public static readonly IReadOnlyDictionary<string, string> DirectMethods = new Dictionary<string, string>
    {
        ["pickup"] = "ลูกค้ามารับเอง", ["counter"] = "ขนส่งมารับที่คลัง", ["own"] = "ส่งเอง (ไม่ผ่านรอบรถ)", ["other"] = "อื่น ๆ",
    };

    public async Task<(string? No, string? Error)> ShipDirectAsync(Guid wh, Guid salesOrderId, string method, string? receiver, string? note, Guid? user, CancellationToken ct = default)
    {
        if (!DirectMethods.TryGetValue(method ?? "", out var label)) return (null, "เลือกวิธีส่งมอบ");
        await EnsureShipmentsAsync(wh, ct);
        return await Tx<(string?, string?)>(async tx =>
        {
            var x = await _db.QueryFirstOrDefaultAsync<(Guid? Id, string? No, string? SStatus, Guid? LoadId, string? LoadNo, string SoStatus)>(Cmd(@"
SELECT s.Id, s.ShipmentNumber, s.Status, s.LoadId, l.LoadNumber, so.Status
FROM outbound.SalesOrders so WITH (UPDLOCK, ROWLOCK)
LEFT JOIN outbound.Shipments s ON s.SalesOrderId = so.Id AND s.Status <> 'Cancelled'
LEFT JOIN outbound.Loads l ON l.Id = s.LoadId
WHERE so.Id = @so AND so.WarehouseId = @wh;", new { so = salesOrderId, wh }, ct, tx));
            if (x.SoStatus is null) return (null, "ไม่พบออเดอร์ในคลังนี้");
            if (x.SoStatus == "Shipped") return (x.No, "ส่งไปแล้ว");
            if (x.SoStatus != "Packed") return (null, "ต้องแพ็กเสร็จก่อนจึงส่งมอบได้");
            if (x.Id is null) return (null, "ยังไม่มีใบจัดส่ง ลองเปิดหน้าใหม่อีกครั้ง");
            if (x.LoadId is not null) return (null, $"อยู่ในรอบรถ {x.LoadNo} · เอาออกจากรอบก่อน หรือส่งพร้อมรอบรถ");
            var memo = "ส่งมอบไม่ผ่านรอบรถ: " + label + (string.IsNullOrWhiteSpace(receiver) ? "" : " · ผู้รับ " + receiver!.Trim()) + (string.IsNullOrWhiteSpace(note) ? "" : " · " + note!.Trim());
            if (memo.Length > 1000) memo = memo[..1000];
            await _db.ExecuteAsync(Cmd(@"
UPDATE outbound.Shipments SET Status = 'Shipped', ShippedAt = SYSUTCDATETIME(), ShippedBy = @u,
       Notes = CASE WHEN Notes IS NULL OR Notes = '' THEN @memo ELSE LEFT(Notes + CHAR(10) + @memo, 1000) END,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @s;
UPDATE outbound.Cartons SET LoadedAt = SYSUTCDATETIME(), LoadedBy = @u WHERE ShipmentId = @s AND LoadedAt IS NULL;
UPDATE outbound.SalesOrders SET Status = 'Shipped', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @so AND Status = 'Packed';
UPDATE p SET Status = 'HandedOver', HandedOverAt = SYSUTCDATETIME(), ShipmentId = @s, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
FROM shipping.Parcels p JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
WHERE fo.SalesOrderId = @so AND p.Status IN ('Created','LabelReady');" + SerialShipSql.For("SELECT @so, @s, ShipmentNumber FROM outbound.Shipments WHERE Id = @s"),
                new { s = x.Id, so = salesOrderId, memo, u = user }, ct, tx));
            return (x.No, null);
        });
    }

    public async Task EnsureShipmentsAsync(Guid wh, CancellationToken ct = default)
    {
        await _db.ExecuteAsync(Cmd(@"
SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM outbound.SalesOrders so WHERE so.WarehouseId = @wh AND so.Status = 'Packed'
           AND NOT EXISTS (SELECT 1 FROM outbound.Shipments s WHERE s.SalesOrderId = so.Id))
BEGIN
    BEGIN TRAN;
    DECLARE @p VARCHAR(9) = 'SHP-' + FORMAT(SYSUTCDATETIME(), 'yyMM') + '-';
    DECLARE @n INT = ISNULL((SELECT MAX(TRY_CAST(RIGHT(ShipmentNumber, 4) AS INT)) FROM outbound.Shipments WITH (UPDLOCK, HOLDLOCK)
                             WHERE ShipmentNumber LIKE @p + '%'), 0);
    INSERT INTO outbound.Shipments (Id, ShipmentNumber, SalesOrderId, WarehouseId, Status, CarrierName, TrackingNumber, GeneratedAt, ReadyAt, CreatedAt)
    SELECT NEWID(), @p + RIGHT('0000' + CAST(@n + ROW_NUMBER() OVER (ORDER BY so.SoNumber) AS VARCHAR(10)), 4), so.Id, so.WarehouseId,
           CASE WHEN x.Trk IS NOT NULL OR x.Carrier = @own THEN 'Ready' ELSE 'Pending' END, x.Carrier, x.Trk,
           ISNULL(pk.PackedAt, SYSUTCDATETIME()), CASE WHEN x.Trk IS NOT NULL OR x.Carrier = @own THEN SYSUTCDATETIME() END, SYSUTCDATETIME()
    FROM outbound.SalesOrders so
    OUTER APPLY (SELECT MAX(pt.PackedAt) AS PackedAt FROM outbound.PackTasks pt WHERE pt.SalesOrderId = so.Id AND pt.Status = 'Packed') pk
    OUTER APPLY (SELECT TOP 1 COALESCE(fo.CarrierName, co.PlatformCarrierName) AS Carrier,
                        (SELECT TOP 1 p.TrackingNumber FROM shipping.Parcels p WHERE p.FulfillmentOrderId = fo.Id AND p.TrackingNumber IS NOT NULL ORDER BY p.CreatedAt) AS Trk
                 FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                 WHERE fo.SalesOrderId = so.Id) x
    WHERE so.WarehouseId = @wh AND so.Status = 'Packed' AND NOT EXISTS (SELECT 1 FROM outbound.Shipments s WHERE s.SalesOrderId = so.Id);
    COMMIT;
END;
UPDATE c SET ShipmentId = s.Id
FROM outbound.Cartons c JOIN outbound.PackTasks pt ON pt.Id = c.PackTaskId
JOIN outbound.Shipments s ON s.SalesOrderId = pt.SalesOrderId
JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE c.ShipmentId IS NULL AND c.Status = 'Closed' AND so.WarehouseId = @wh;", new { wh, own = OwnTruck }, ct));
    }

    public async Task<(IReadOnlyList<ShipRowDto> Rows, int Total, IReadOnlyList<StatusCount> Counts)> ListShipAsync(ShipFilter f, CancellationToken ct = default)
    {
        // Only active filters go into the WHERE (catch-all "@x IS NULL OR" predicates defeat the indexes), code
        // params are VARCHAR (SqlParam), and the page's 50 ids are picked before the per-row APPLYs run.
        var args = new DynamicParameters(new { wh = f.Wh, skip = (f.Page - 1) * f.Size, take = f.Size });
        var conds = new List<string> { "s.WarehouseId = @wh" };
        var pre = "";
        if (f.Statuses is { Length: > 0 }) { conds.Add("s.Status IN @stl"); args.Add("stl", SqlParam.AnsiList(f.Statuses, 20)); }
        if (Nz(f.Search) is { } q)
        {
            // #hit (not a table variable): inserts into a table variable force a serial plan for the LIKE scans.
            // A scanned / typed full number (shipment, tracking, SO, carton) seeks its index first; the contains-search
            // (a scan of every number column) only runs when nothing matched exactly.
            pre = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT s.Id FROM outbound.Shipments s WHERE s.WarehouseId = @wh AND s.ShipmentNumber = @qa
UNION SELECT s.Id FROM outbound.Shipments s WHERE s.WarehouseId = @wh AND s.TrackingNumber = @qa
UNION SELECT s.Id FROM outbound.SalesOrders so JOIN outbound.Shipments s ON s.SalesOrderId = so.Id WHERE so.SoNumber = @qa AND s.WarehouseId = @wh
UNION SELECT c.ShipmentId FROM outbound.Cartons c WHERE c.CartonNumber = @qa AND c.ShipmentId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM #hit)
INSERT #hit SELECT s.Id FROM outbound.Shipments s WHERE s.WarehouseId = @wh AND (s.ShipmentNumber LIKE @ql OR s.TrackingNumber LIKE @ql)
UNION SELECT s.Id FROM outbound.SalesOrders so JOIN outbound.Shipments s ON s.SalesOrderId = so.Id WHERE so.WarehouseId = @wh AND so.SoNumber LIKE @ql
UNION SELECT c.ShipmentId FROM outbound.Cartons c WHERE c.CartonNumber LIKE @ql AND c.ShipmentId IS NOT NULL;
";
            args.Add("qa", SqlParam.Ansi(q.Trim(), 100));
            conds.Add("s.Id IN (SELECT Id FROM #hit)");
            args.Add("ql", SqlParam.AnsiLike(q));
        }
        if (Nz(f.Carrier) is { } carrier) { conds.Add("s.CarrierName = @carrier"); args.Add("carrier", carrier); } // NVARCHAR (Thai names)
        if (Nz(f.InLoad) == "none") conds.Add("s.LoadId IS NULL");
        else if (Nz(f.InLoad) == "any") conds.Add("s.LoadId IS NOT NULL");
        var where = "WHERE " + string.Join(" AND ", conds);
        const string sb = "COALESCE(so.ShipByDeadline, CAST(so.RequestedShipDate AS DATETIME2))";
        var pageOrder = f.Sort switch
        {
            "no" => "so.SoNumber", "-no" => "so.SoNumber DESC", "-sb" => sb + " DESC", "-shipped" => "s.ShippedAt DESC, s.Id", _ => $"CASE WHEN {sb} IS NULL THEN 1 ELSE 0 END, {sb}, so.SoNumber",
        };
        using var m = await _db.QueryMultipleAsync(Cmd($@"{pre}
WITH pg AS (SELECT s.Id, ROW_NUMBER() OVER (ORDER BY {pageOrder}) AS rn
            FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId {where}
            ORDER BY {pageOrder} OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY)
SELECT {ShipCols} {ShipFrom} JOIN pg ON pg.Id = s.Id ORDER BY pg.rn;
SELECT COUNT(*) FROM outbound.Shipments s {where};
SELECT CASE s.Status WHEN 'Pending' THEN 'Packed' ELSE s.Status END AS Status, COUNT(*) AS Count
FROM outbound.Shipments s WHERE s.WarehouseId = @wh GROUP BY s.Status;", args, ct));
        var rows = (await m.ReadAsync<ShipRowDto>()).ToList();
        var total = await m.ReadSingleAsync<int>();
        var counts = (await m.ReadAsync<StatusCount>()).ToList();
        return (rows, total, counts);
    }

    public async Task<ShipRowDto?> GetShipAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<ShipRowDto>(Cmd($@"
SELECT {ShipCols}, (SELECT TOP 1 COALESCE(u.FullName, u.Email) FROM outbound.PackTasks pt JOIN security.Users u ON u.Id = pt.PackedBy
                    WHERE pt.SalesOrderId = so.Id AND pt.Status = 'Packed' ORDER BY pt.PackedAt DESC) AS PackedBy
{ShipFrom} WHERE s.Id = @id AND so.WarehouseId = @wh;", new { wh, id }, ct));

    // Cartons of one shipment or one load (+ a pseudo carton per shipment packed without cartons).
    public async Task<IReadOnlyList<ShipCartonDto>> GetCartonsAsync(Guid wh, Guid? shipmentId, Guid? loadId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ShipCartonDto>(Cmd(@"
SELECT c.Id, c.CartonNumber AS No, s.Id AS ShipmentId, so.SoNumber AS So, s.TrackingNumber AS Tracking,
       COALESCE(x.RecipientName, cu.Name) AS Customer, x.Province, ISNULL(c.WeightKg, 0) AS Weight,
       bt.Code AS Box, CASE WHEN bt.ExternalLengthCm IS NOT NULL THEN CONCAT(CAST(bt.ExternalLengthCm AS INT), N'×', CAST(bt.ExternalWidthCm AS INT), N'×', CAST(bt.ExternalHeightCm AS INT)) END AS Dims,
       c.LoadedAt, COALESCE(u.FullName, u.Email) AS LoadedBy, c.ClosedAt
FROM outbound.Shipments s
JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
LEFT JOIN master.Customers cu ON cu.Id = so.CustomerId
OUTER APPLY (SELECT TOP 1 co.RecipientName, co.Province FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId WHERE fo.SalesOrderId = so.Id) x
JOIN outbound.Cartons c ON c.ShipmentId = s.Id AND c.Status = 'Closed'
LEFT JOIN master.BoxTypes bt ON bt.Id = c.BoxTypeId
LEFT JOIN security.Users u ON u.Id = c.LoadedBy
WHERE so.WarehouseId = @wh AND (@sid IS NULL OR s.Id = @sid) AND (@lid IS NULL OR s.LoadId = @lid)
UNION ALL
SELECT NULL, so.SoNumber, s.Id, so.SoNumber, s.TrackingNumber, COALESCE(x.RecipientName, cu.Name), x.Province, 0, NULL, NULL,
       CASE WHEN s.Status IN ('Loaded','Shipped','Delivered') THEN s.UpdatedAt END, NULL, NULL
FROM outbound.Shipments s
JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
LEFT JOIN master.Customers cu ON cu.Id = so.CustomerId
OUTER APPLY (SELECT TOP 1 co.RecipientName, co.Province FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId WHERE fo.SalesOrderId = so.Id) x
WHERE so.WarehouseId = @wh AND (@sid IS NULL OR s.Id = @sid) AND (@lid IS NULL OR s.LoadId = @lid)
  AND NOT EXISTS (SELECT 1 FROM outbound.Cartons c WHERE c.ShipmentId = s.Id AND c.Status = 'Closed')
ORDER BY So, No;", new { wh, sid = shipmentId, lid = loadId }, ct))).ToList();

    public async Task<IReadOnlyList<TrackEventDto>> GetTrackingEventsAsync(Guid shipmentId, CancellationToken ct = default) =>
        (await _db.QueryAsync<TrackEventDto>(Cmd(@"
SELECT e.OccurredAt, e.EventCode, e.Description, e.Location
FROM outbound.Shipments s
JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = s.SalesOrderId
JOIN shipping.Parcels p ON p.FulfillmentOrderId = fo.Id
JOIN shipping.ParcelTrackingEvents e ON e.ParcelId = p.Id
WHERE s.Id = @shipmentId ORDER BY e.OccurredAt;", new { shipmentId }, ct))).ToList();

    public async Task<IReadOnlyList<string>> GetCarriersAsync(Guid wh, CancellationToken ct = default) =>
        (await _db.QueryAsync<string>(Cmd(@"
SELECT DISTINCT n FROM (
    SELECT s.CarrierName AS n FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
    WHERE so.WarehouseId = @wh AND s.CarrierName IS NOT NULL AND s.Status NOT IN ('Shipped','Delivered','Cancelled')
    UNION SELECT Name FROM master.Carriers WHERE Code <> 'OWN'
    UNION SELECT @own) t ORDER BY n;", new { wh, own = OwnTruck }, ct))).ToList();

    public async Task<string?> SetTrackingAsync(Guid wh, Guid id, string? tracking, Guid? user, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(Cmd(@"
UPDATE s SET TrackingNumber = @t,
       Status = CASE WHEN @t IS NOT NULL OR s.CarrierName = @own THEN 'Ready' ELSE 'Pending' END,
       ReadyAt = CASE WHEN @t IS NOT NULL OR s.CarrierName = @own THEN ISNULL(s.ReadyAt, SYSUTCDATETIME()) END,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = s.Version + 1
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE s.Id = @id AND so.WarehouseId = @wh AND s.Status IN ('Pending','Ready') AND s.LoadId IS NULL;",
            new { wh, id, t = Nz(tracking), own = OwnTruck, u = user }, ct));
        return n == 1 ? null : "แก้เลขพัสดุได้เฉพาะออเดอร์ที่ยังไม่เข้ารอบรถ";
    }

    // Takes the tracking number from the OMS parcel (label already created by the channel / carrier).
    public async Task<int> RequestTrackingAsync(Guid wh, IReadOnlyCollection<Guid> ids, Guid? user, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE s SET TrackingNumber = p.TrackingNumber, Status = 'Ready', ReadyAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = s.Version + 1
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
CROSS APPLY (SELECT TOP 1 pa.TrackingNumber FROM oms.FulfillmentOrders fo JOIN shipping.Parcels pa ON pa.FulfillmentOrderId = fo.Id
             WHERE fo.SalesOrderId = so.Id AND pa.TrackingNumber IS NOT NULL ORDER BY pa.CreatedAt) p
WHERE s.Id IN @ids AND so.WarehouseId = @wh AND s.Status = 'Pending';", new { wh, ids, u = user }, ct));

    public async Task<int> ChangeCarrierAsync(Guid wh, IReadOnlyCollection<Guid> ids, string carrier, Guid? user, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE s SET CarrierName = @c, TrackingNumber = NULL, LabelPrintedAt = NULL,
       Status = CASE WHEN @c = @own THEN 'Ready' ELSE 'Pending' END, ReadyAt = CASE WHEN @c = @own THEN SYSUTCDATETIME() END,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = s.Version + 1
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE s.Id IN @ids AND so.WarehouseId = @wh AND s.Status IN ('Pending','Ready') AND s.LoadId IS NULL;",
            new { wh, ids, c = carrier.Trim(), own = OwnTruck, u = user }, ct));

    public async Task MarkLabelPrintedAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE s SET LabelPrintedAt = SYSUTCDATETIME()
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId WHERE s.Id = @id AND so.WarehouseId = @wh;", new { wh, id }, ct));

    // Manual delivery result until carrier tracking APIs are connected: delivered, or a delivery problem (note required).
    public async Task<string?> SetDeliveryAsync(Guid wh, Guid id, bool delivered, string? note, Guid? user, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(Cmd(@"
UPDATE s SET Status = CASE WHEN @ok = 1 THEN 'Delivered' ELSE 'Problem' END,
       DeliveredAt = CASE WHEN @ok = 1 THEN SYSUTCDATETIME() END,
       ProblemAt = CASE WHEN @ok = 1 THEN s.ProblemAt ELSE SYSUTCDATETIME() END,
       ProblemNote = CASE WHEN @ok = 1 THEN s.ProblemNote ELSE @note END,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = s.Version + 1
FROM outbound.Shipments s JOIN outbound.SalesOrders so ON so.Id = s.SalesOrderId
WHERE s.Id = @id AND so.WarehouseId = @wh AND s.Status IN ('Shipped','Problem','Delivered') AND s.ShippedAt IS NOT NULL;",
            new { wh, id, ok = delivered, note = Nz(note), u = user }, ct));
        return n == 1 ? null : "บันทึกผลส่งได้เฉพาะออเดอร์ที่ส่งมอบขนส่งแล้ว";
    }
}
