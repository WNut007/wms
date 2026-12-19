using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Inventory.Flow;

// Lots / LPN / move docs / stock ledger for the signed-in warehouse (set 3, migration 082).
// Index use:
//   lots + LPN lists  master.Locations (WarehouseId) -> IX_Stock_Location (LocationId INCLUDE LotId, PalletId, qty; rebuilt in 082)
//   LPN list          IX_Pallets_Warehouse (082) + IX_Stock_Pallet (PalletId INCLUDE qty)
//   lot detail        IX_Stock_Lot (082, LotId INCLUDE qty) + IX_OrderAllocations by StockId
//   ledger            IX_StockMovements_PerformedAt (range, newest first) -> PK seeks; balance-after per page row uses
//                     IX_Stock_Product + IX_StockMovements_Stock (StockId, PerformedAt)
//   moves             IX_MoveDocs_Wh_Status (list + counts), UX_MoveDocLines_Doc_Line, IX_MoveDocLines_OpenStock (available)
public interface IInventoryFlowRepository
{
    Task<FlowPage<LotListRow>> GetLotsAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default);
    Task<LotDetail?> GetLotAsync(Guid warehouseId, Guid lotId, CancellationToken ct = default);
    Task<FlowPage<LpnListRow>> GetLpnsAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default);
    Task<LpnDetail?> GetLpnAsync(Guid warehouseId, Guid palletId, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetOwnerCodesAsync(Guid warehouseId, CancellationToken ct = default);
    Task<bool> SaveLotAsync(Guid lotId, LotSave s, Guid? userId, CancellationToken ct = default);
    Task<(Guid? OwnerId, Guid? LocationId)?> LpnPlaceAsync(Guid warehouseId, Guid palletId, CancellationToken ct = default);

    Task<FlowPage<MoveListRow>> GetMovesAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default);
    Task<MoveDetail?> GetMoveAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<MovePickRow>> PickAsync(Guid warehouseId, string? search, bool lpn, Guid? excludeMoveId, CancellationToken ct = default);
    Task<IReadOnlyList<MoveUserPick>> GetUsersAsync(CancellationToken ct = default);
    Task<Guid?> FindLocationAsync(Guid warehouseId, string code, CancellationToken ct = default);
    Task<Guid> SaveMoveAsync(Guid warehouseId, Guid? id, MoveHead head, IReadOnlyList<MoveLineRow> lines, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<MoveLineWork>> GetOpenLinesAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task MarkLineDoneAsync(Guid lineId, decimal qty, Guid? userId, CancellationToken ct = default);
    Task<string> FinishMoveAsync(Guid id, Guid? userId, CancellationToken ct = default);
    Task<bool> CancelMoveAsync(Guid warehouseId, Guid id, string reason, Guid? userId, CancellationToken ct = default);
    Task<bool> SetMoveStatusAsync(Guid warehouseId, Guid id, string from, string to, Guid? userId, CancellationToken ct = default);

    Task<FlowPage<LedgerRow>> GetLedgerAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default);
    Task<LedgerDetail?> GetLedgerRowAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
}

public sealed record MoveLineWork(Guid Id, Guid? FromStockId, Guid? PalletId, Guid ToLocationId, decimal Quantity, string MoveType, string MoveNumber);

public interface IInventoryFlowRepositoryFactory
{
    IInventoryFlowRepository For(Guid tenantId);
}

public sealed class InventoryFlowRepositoryFactory : IInventoryFlowRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public InventoryFlowRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IInventoryFlowRepository For(Guid tenantId) => new InventoryFlowRepository(_connections.CreateConnection(tenantId));
}

internal sealed partial class InventoryFlowRepository : IInventoryFlowRepository
{
    private readonly IDbConnection _db;
    public InventoryFlowRepository(IDbConnection db) => _db = db;

    private static DateTime Today => DateTime.UtcNow.AddHours(7).Date;
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static FlowPage<T> Page<T>(List<T> items, int total, int page, int size, IEnumerable<FlowCount> counts)
    {
        var pages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
        return new FlowPage<T> { Items = items, Total = total, Page = page, PageSize = size, TotalPages = pages, Counts = counts.ToList() };
    }

    private static (int Page, int Size) Paging(FlowFilter f) => (Math.Max(1, f.Page), Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max));

    // ---------------- lots ----------------
    // lot UI status: Active -> Available (or Expired once past the date), Hold / Quarantine / Expired as stored
    private const string LotBase = @"
WITH s AS (
    SELECT st.LotId, SUM(st.QuantityOnHand) Qty, SUM(st.QuantityAllocated) Alloc, COUNT(DISTINCT st.LocationId) Locs,
           COUNT(DISTINCT st.PalletId) Lpns, MIN(CONVERT(CHAR(36), st.OwnerId)) OwnerId, MIN(CONVERT(CHAR(36), st.UomId)) UomId
    FROM master.Locations l
    JOIN inventory.Stock st ON st.LocationId = l.Id
    WHERE l.WarehouseId = @wh AND st.QuantityOnHand > 0 AND st.LotId IS NOT NULL
    GROUP BY st.LotId),
x AS (
    SELECT 'L:' + CONVERT(VARCHAR(36), lot.Id) Id, lot.LotNumber No, p.Code Sku, p.Name, u.Code Uom, o.Code Owner,
           CAST(lot.ManufactureDate AS DATETIME2) Mfg, CAST(lot.ExpiryDate AS DATETIME2) Exp, DATEDIFF(DAY, @today, lot.ExpiryDate) [Left],
           CASE WHEN lot.Status = 'Active' AND lot.ExpiryDate < @today THEN 'Expired' WHEN lot.Status = 'Active' THEN 'Available' ELSE lot.Status END Status,
           s.Qty, s.Alloc, s.Qty - s.Alloc Free, s.Locs, s.Lpns
    FROM s
    JOIN inventory.Lots lot ON lot.Id = s.LotId
    JOIN master.Products p ON p.Id = lot.ProductId
    JOIN master.UnitsOfMeasure u ON u.Id = CONVERT(UNIQUEIDENTIFIER, s.UomId)
    LEFT JOIN master.Owners o ON o.Id = CONVERT(UNIQUEIDENTIFIER, s.OwnerId)
    WHERE (@owner IS NULL OR o.Code = @owner)
      AND (@q IS NULL OR lot.LotNumber LIKE @like OR p.Code LIKE @like OR p.Name LIKE @like OR lot.SupplierLotNumber LIKE @like))";

    private const string LotTab = @"(@tab = 'all' OR (@tab = 'avail' AND Status = 'Available') OR (@tab = 'near' AND Status = 'Available' AND [Left] <= 30)
        OR (@tab = 'hold' AND Status IN ('Hold', 'Quarantine')) OR (@tab = 'exp' AND Status = 'Expired'))";

    public async Task<FlowPage<LotListRow>> GetLotsAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default)
    {
        var (page, size) = Paging(f);
        var q = Blank(f.Search);
        var p = new { wh = warehouseId, today = Today, owner = Blank(f.Owner), q, like = $"%{q}%", tab = f.Tab ?? "all", skip = (page - 1) * size, size };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(LotBase + @"
SELECT 'all' Status, COUNT(*) Count FROM x UNION ALL
SELECT 'avail', SUM(CASE WHEN Status = 'Available' THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'near', SUM(CASE WHEN Status = 'Available' AND [Left] <= 30 THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'hold', SUM(CASE WHEN Status IN ('Hold', 'Quarantine') THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'exp', SUM(CASE WHEN Status = 'Expired' THEN 1 ELSE 0 END) FROM x;
" + LotBase + @"
SELECT *, COUNT(*) OVER () Total FROM x WHERE " + LotTab + @"
ORDER BY CASE WHEN Exp IS NULL THEN 1 ELSE 0 END, Exp, No
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, cancellationToken: ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<LotListRowT>()).ToList();
        var total = rows.FirstOrDefault()?.Total ?? 0;
        if (rows.Count == 0 && page > 1) total = counts.FirstOrDefault(c => c.Status == (f.Tab ?? "all"))?.Count ?? 0;
        return Page(rows.Select(r => (LotListRow)r).ToList(), total, page, size, counts);
    }

    private sealed class LotListRowT
    {
        public string Id { get; set; } = ""; public string No { get; set; } = ""; public string Sku { get; set; } = ""; public string Name { get; set; } = "";
        public string Uom { get; set; } = ""; public string? Owner { get; set; } public DateTime? Mfg { get; set; } public DateTime? Exp { get; set; }
        public int? Left { get; set; } public string Status { get; set; } = ""; public decimal Qty { get; set; } public decimal Alloc { get; set; }
        public decimal Free { get; set; } public int Locs { get; set; } public int Lpns { get; set; } public int Total { get; set; }
        public static explicit operator LotListRow(LotListRowT r) => new()
        {
            Id = r.Id, No = r.No, Sku = r.Sku, Name = r.Name, Uom = r.Uom, Owner = r.Owner, Mfg = r.Mfg, Exp = r.Exp, Left = r.Left,
            Status = r.Status, Qty = r.Qty, Alloc = r.Alloc, Free = r.Free, Locs = r.Locs, Lpns = r.Lpns,
        };
    }

    public async Task<LotDetail?> GetLotAsync(Guid warehouseId, Guid lotId, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT lot.Id LotId, lot.LotNumber Code, p.Code Sku, p.Name, u.Code Uom, o.Code Owner,
       CAST(lot.ManufactureDate AS DATETIME2) Mfg, CAST(lot.ExpiryDate AS DATETIME2) Exp, CAST(lot.ReceivedDate AS DATETIME2) Recv,
       DATEDIFF(DAY, @today, lot.ExpiryDate) [Left],
       CASE WHEN lot.Status = 'Active' AND lot.ExpiryDate < @today THEN 'Expired' WHEN lot.Status = 'Active' THEN 'Available' ELSE lot.Status END Status,
       lot.StatusReason Reason, ISNULL(s.Qty, 0) Qty, ISNULL(s.Alloc, 0) Alloc, ISNULL(s.Locs, 0) Locs, ISNULL(s.Lpns, 0) Lpns,
       lot.SupplierLotNumber SupplierLot, p.ShelfLifeDays Shelf, par.LotNumber Parent, rh.ReceivingNumber RecvDoc,
       lot.Attr01 Attr1, lot.Attr02 Attr2, lot.Attr03 Attr3, lot.Attr04 Attr4
FROM inventory.Lots lot
JOIN master.Products p ON p.Id = lot.ProductId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
LEFT JOIN master.Owners o ON o.Id = p.OwnerId
LEFT JOIN inventory.Lots par ON par.Id = lot.ParentLotId
OUTER APPLY (SELECT SUM(st.QuantityOnHand) Qty, SUM(st.QuantityAllocated) Alloc, COUNT(DISTINCT st.LocationId) Locs, COUNT(DISTINCT st.PalletId) Lpns
             FROM inventory.Stock st JOIN master.Locations l ON l.Id = st.LocationId
             WHERE st.LotId = lot.Id AND l.WarehouseId = @wh AND st.QuantityOnHand > 0) s
OUTER APPLY (SELECT TOP 1 h.ReceivingNumber FROM inbound.ReceivingLines rl JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId
             WHERE rl.LotId = lot.Id ORDER BY h.ReceivedAt) rh
WHERE lot.Id = @id;

SELECT st.Id StockId, st.StockNo, l.Code Loc, z.Code Zone, pl.PalletNumber Lpn, st.QuantityOnHand Qty, st.QuantityAllocated Alloc,
       CASE WHEN pl.Status IN ('Hold', 'Damaged') THEN 'Hold' WHEN l.IsActive = 0 OR l.Status <> 'Active' THEN 'Blocked'
            WHEN z.Type IN ('Staging', 'Shipping') THEN 'Staged' WHEN z.Type = 'Transit' THEN 'InTransit' ELSE 'Stored' END Status
FROM inventory.Stock st
JOIN master.Locations l ON l.Id = st.LocationId
LEFT JOIN master.Zones z ON z.Id = l.ZoneId
LEFT JOIN inventory.Pallets pl ON pl.Id = st.PalletId
WHERE st.LotId = @id AND l.WarehouseId = @wh AND st.QuantityOnHand > 0
ORDER BY l.Code;

SELECT so.SoNumber So, so.Id SoId, c.Name Shop, SUM(oa.AllocatedQuantity) Qty, so.Status Stage
FROM inventory.Stock st
JOIN master.Locations l ON l.Id = st.LocationId
JOIN outbound.OrderAllocations oa ON oa.StockId = st.Id AND oa.Status = 'Active'
JOIN outbound.SalesOrderLines sol ON sol.Id = oa.SalesOrderLineId
JOIN outbound.SalesOrders so ON so.Id = sol.SalesOrderId
LEFT JOIN master.Customers c ON c.Id = so.CustomerId
WHERE st.LotId = @id AND l.WarehouseId = @wh
GROUP BY so.SoNumber, so.Id, c.Name, so.Status
ORDER BY so.SoNumber;", new { id = lotId, wh = warehouseId, today = Today }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<LotHead>();
        if (head is null) return null;
        return new LotDetail
        {
            Id = "L:" + lotId, Head = head,
            Stock = (await m.ReadAsync<LotStockRow>()).ToList(),
            Orders = (await m.ReadAsync<LotOrderRow>()).ToList(),
        };
    }

    public async Task<IReadOnlyList<string>> GetOwnerCodesAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<string>(new CommandDefinition(@"
SELECT o.Code FROM master.Owners o
WHERE o.IsActive = 1 AND o.OwnerType IN ('Self', 'Customer3PL', 'VMI')
  AND EXISTS (SELECT 1 FROM inventory.Stock st JOIN master.Locations l ON l.Id = st.LocationId WHERE st.OwnerId = o.Id AND l.WarehouseId = @wh)
ORDER BY o.Code", new { wh = warehouseId }, cancellationToken: ct))).AsList();

    // ---------------- LPN ----------------
    // UI status: Hold / Damaged -> Hold; on a staging / shipping zone -> Staged; transit zone -> InTransit; nothing on it -> Empty; else Stored
    private const string LpnBase = @"
WITH x AS (
    SELECT 'P:' + CONVERT(VARCHAR(36), pl.Id) Id, pl.PalletNumber No, pl.LpnType Type, l.Code Loc, z.Code Zone,
           CASE WHEN pl.Status IN ('Hold', 'Damaged') THEN 'Hold' WHEN z.Type = 'Transit' THEN 'InTransit'
                WHEN ISNULL(s.Qty, 0) = 0 THEN 'Empty' WHEN z.Type IN ('Staging', 'Shipping') THEN 'Staged' ELSE 'Stored' END Status,
           CASE WHEN s.Lots = 1 THEN s.Lot END Lot, o.Code Owner, ISNULL(s.Skus, 0) Skus, ISNULL(s.Qty, 0) Qty, pl.WeightKg Kg, pl.CreatedAt Created
    FROM inventory.Pallets pl
    LEFT JOIN master.Locations l ON l.Id = pl.LocationId
    LEFT JOIN master.Zones z ON z.Id = l.ZoneId
    LEFT JOIN master.Owners o ON o.Id = pl.OwnerId
    OUTER APPLY (SELECT SUM(st.QuantityOnHand) Qty, COUNT(DISTINCT st.ProductId) Skus, COUNT(DISTINCT st.LotId) Lots,
                        MIN(lt.LotNumber) Lot
                 FROM inventory.Stock st LEFT JOIN inventory.Lots lt ON lt.Id = st.LotId
                 WHERE st.PalletId = pl.Id AND st.QuantityOnHand > 0) s
    WHERE pl.WarehouseId = @wh AND pl.Status NOT IN ('Retired', 'Shipped')
      AND (@owner IS NULL OR o.Code = @owner)
      AND (@q IS NULL OR pl.PalletNumber LIKE @like OR l.Code LIKE @like
           OR EXISTS (SELECT 1 FROM inventory.Stock st JOIN inventory.Lots lt ON lt.Id = st.LotId WHERE st.PalletId = pl.Id AND lt.LotNumber LIKE @like)))";

    private const string LpnTab = @"(@tab = 'all' OR (@tab = 'stored' AND Status = 'Stored') OR (@tab = 'staged' AND Status = 'Staged')
        OR (@tab = 'mixed' AND Skus > 1) OR (@tab = 'hold' AND Status IN ('Hold', 'InTransit')))";

    public async Task<FlowPage<LpnListRow>> GetLpnsAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default)
    {
        var (page, size) = Paging(f);
        var q = Blank(f.Search);
        var p = new { wh = warehouseId, owner = Blank(f.Owner), q, like = $"%{q}%", tab = f.Tab ?? "all", skip = (page - 1) * size, size };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(LpnBase + @"
SELECT 'all' Status, COUNT(*) Count FROM x UNION ALL
SELECT 'stored', SUM(CASE WHEN Status = 'Stored' THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'staged', SUM(CASE WHEN Status = 'Staged' THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'mixed', SUM(CASE WHEN Skus > 1 THEN 1 ELSE 0 END) FROM x UNION ALL
SELECT 'hold', SUM(CASE WHEN Status IN ('Hold', 'InTransit') THEN 1 ELSE 0 END) FROM x;
" + LpnBase + @"
SELECT x.*, COUNT(*) OVER () Total FROM x WHERE " + LpnTab + @"
ORDER BY Loc, No OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, cancellationToken: ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<LpnListRowT>()).ToList();
        return Page(rows.Select(r => r.Row()).ToList(), rows.FirstOrDefault()?.Total ?? 0, page, size, counts);
    }

    private sealed class LpnListRowT
    {
        public string Id { get; set; } = ""; public string No { get; set; } = ""; public string Type { get; set; } = ""; public string? Loc { get; set; }
        public string? Zone { get; set; } public string Status { get; set; } = ""; public string? Lot { get; set; } public string? Owner { get; set; }
        public int Skus { get; set; } public decimal Qty { get; set; } public decimal? Kg { get; set; } public DateTime Created { get; set; } public int Total { get; set; }
        public LpnListRow Row() => new() { Id = Id, No = No, Type = Type, Loc = Loc, Zone = Zone, Status = Status, Lot = Lot, Owner = Owner, Skus = Skus, Qty = Qty, Kg = Kg, Created = Created };
    }

    public async Task<LpnDetail?> GetLpnAsync(Guid warehouseId, Guid palletId, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT pl.Id PalletId, pl.PalletNumber Code, pl.LpnType Type, l.Code Loc, z.Code Zone, pl.Status RawStatus, pl.StatusReason Reason,
       CASE WHEN pl.Status IN ('Hold', 'Damaged') THEN 'Hold' WHEN z.Type = 'Transit' THEN 'InTransit'
            WHEN ISNULL(s.Qty, 0) = 0 THEN 'Empty' WHEN z.Type IN ('Staging', 'Shipping') THEN 'Staged' ELSE 'Stored' END Status,
       o.Code Owner, ISNULL(s.Skus, 0) Skus, ISNULL(s.Qty, 0) Qty, pl.WeightKg Kg, pl.CreatedAt Created, par.PalletNumber Parent
FROM inventory.Pallets pl
LEFT JOIN master.Locations l ON l.Id = pl.LocationId
LEFT JOIN master.Zones z ON z.Id = l.ZoneId
LEFT JOIN master.Owners o ON o.Id = pl.OwnerId
LEFT JOIN inventory.Pallets par ON par.Id = pl.ParentPalletId
OUTER APPLY (SELECT SUM(st.QuantityOnHand) Qty, COUNT(DISTINCT st.ProductId) Skus FROM inventory.Stock st WHERE st.PalletId = pl.Id AND st.QuantityOnHand > 0) s
WHERE pl.Id = @id AND (pl.WarehouseId = @wh OR pl.WarehouseId IS NULL);

SELECT st.Id StockId, st.StockNo, p.Code Sku, p.Name, u.Code Uom, lt.LotNumber Lot, CAST(lt.ExpiryDate AS DATETIME2) Exp,
       st.QuantityOnHand Qty, st.QuantityAllocated Alloc
FROM inventory.Stock st
JOIN master.Products p ON p.Id = st.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = st.UomId
LEFT JOIN inventory.Lots lt ON lt.Id = st.LotId
WHERE st.PalletId = @id AND st.QuantityOnHand > 0
ORDER BY p.Code, lt.ExpiryDate;", new { id = palletId, wh = warehouseId }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<LpnHead>();
        if (head is null) return null;
        var lines = (await m.ReadAsync<LpnLineRow>()).ToList();
        return new LpnDetail { Id = "P:" + palletId, Head = head, Lines = lines, Moves = (await LpnMovesAsync(warehouseId, palletId, ct)).ToList() };
    }

    // only the editable lot fields; Attr05..08 untouched. Change-guarded so a no-op save writes no audit row.
    public async Task<bool> SaveLotAsync(Guid lotId, LotSave v, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.Lots SET SupplierLotNumber = @sup, ManufactureDate = @mfg, ExpiryDate = @exp,
       Attr01 = @a1, Attr02 = @a2, Attr03 = @a3, Attr04 = @a4, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @lotId AND NOT (ISNULL(SupplierLotNumber, N'') = ISNULL(@sup, N'') AND ISNULL(ManufactureDate, '19000101') = ISNULL(@mfg, '19000101')
      AND ISNULL(ExpiryDate, '19000101') = ISNULL(@exp, '19000101') AND ISNULL(Attr01, N'') = ISNULL(@a1, N'') AND ISNULL(Attr02, N'') = ISNULL(@a2, N'')
      AND ISNULL(Attr03, N'') = ISNULL(@a3, N'') AND ISNULL(Attr04, N'') = ISNULL(@a4, N''));",
            new { lotId, sup = Blank(v.SupplierLot), mfg = v.Mfg?.Date, exp = v.Exp?.Date, a1 = Blank(v.Attr1), a2 = Blank(v.Attr2), a3 = Blank(v.Attr3), a4 = Blank(v.Attr4), userId },
            cancellationToken: ct)) > 0;

    public async Task<(Guid? OwnerId, Guid? LocationId)?> LpnPlaceAsync(Guid warehouseId, Guid palletId, CancellationToken ct = default)
    {
        var r = await _db.QuerySingleOrDefaultAsync<(Guid? OwnerId, Guid? LocationId, int Hit)>(new CommandDefinition(
            "SELECT OwnerId, LocationId, 1 Hit FROM inventory.Pallets WHERE Id = @palletId AND (WarehouseId = @wh OR WarehouseId IS NULL)",
            new { palletId, wh = warehouseId }, cancellationToken: ct));
        return r.Hit == 1 ? (r.OwnerId, r.LocationId) : null;
    }
}
