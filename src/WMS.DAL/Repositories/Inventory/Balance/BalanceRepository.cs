using System.Data;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Flow;

namespace WMS.DAL.Repositories.Inventory.Balance;

// /Inventory/Balance (real): stock on hand of the signed-in warehouse by SKU+Storer, by location or by lot/expiry.
// Row status: Damaged (LPN damaged) > Hold (lot Hold/Quarantine, LPN hold, blocked bin, quarantine zone) > Expired > Available.
// Available-to-sell = on hand - allocated, only on Available rows. Reads: master.Locations by WarehouseId (UQ WarehouseId, Code)
// -> IX_Stock_Location; pane: IX_Stock_Product, IX_OrderAllocations_Stock, IX_StockMovements_Stock. No new indexes needed.
public class BalRow
{
    public string Id { get; set; } = ""; public Guid? RowId { get; set; } public string? Loc { get; set; } public string? Zone { get; set; }
    public string Sku { get; set; } = ""; public string Name { get; set; } = ""; public string Uom { get; set; } = ""; public string Owner { get; set; } = "";
    public string? Lot { get; set; } public DateTime? Exp { get; set; } public string? Lpn { get; set; }
    public decimal OnHand { get; set; } public decimal Alloc { get; set; } public decimal Avail { get; set; } public decimal Hold { get; set; }
    public string? Status { get; set; } public int Locs { get; set; } public int Lots { get; set; } public int? Days { get; set; }
}

public sealed class BalHead
{
    public string Sku { get; set; } = ""; public string Name { get; set; } = ""; public string Uom { get; set; } = ""; public string Owner { get; set; } = "";
    public string? OwnerName { get; set; } public decimal Cost { get; set; }
}

public sealed class BalStockRow
{
    public Guid Id { get; set; } public long? StockNo { get; set; } public string Loc { get; set; } = ""; public string? Zone { get; set; } public string? Lot { get; set; }
    public DateTime? Exp { get; set; } public string? Lpn { get; set; } public decimal OnHand { get; set; } public decimal Alloc { get; set; } public string Status { get; set; } = "";
    public DateTime? Received { get; set; } public int? Days { get; set; }
}
public sealed class BalSoRow { public string So { get; set; } = ""; public Guid SoId { get; set; } public string Status { get; set; } = ""; public decimal Qty { get; set; } public string Loc { get; set; } = ""; public string? Lot { get; set; } public DateTime? Ship { get; set; } }
public sealed class BalMoveRow { public DateTime At { get; set; } public string Type { get; set; } = ""; public decimal Qty { get; set; } public string? Loc { get; set; } public string? RefType { get; set; } public string? Ref { get; set; } public string? By { get; set; } }
public sealed class BalOwner { public string Code { get; set; } = ""; public string Name { get; set; } = ""; }

public interface IBalanceRepository
{
    Task<FlowPage<BalRow>> ListAsync(Guid warehouseId, string view, string tab, string? q, string? owner, int page, int size, CancellationToken ct = default);
    Task<(BalHead? Head, IReadOnlyList<BalStockRow> Rows, IReadOnlyList<BalSoRow> Sos, IReadOnlyList<BalMoveRow> Moves)> GetAsync(Guid warehouseId, Guid productId, Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<BalOwner>> OwnersAsync(Guid warehouseId, CancellationToken ct = default);
}

public interface IBalanceRepositoryFactory { IBalanceRepository For(Guid tenantId); }

public sealed class BalanceRepositoryFactory : IBalanceRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public BalanceRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IBalanceRepository For(Guid tenantId) => new BalanceRepository(_cf.CreateConnection(tenantId));
}

internal sealed class BalanceRepository : IBalanceRepository
{
    private readonly IDbConnection _db;
    public BalanceRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct) => new(sql, p, cancellationToken: ct, commandTimeout: 60);

    private const string Rows = @"
WITH r AS (
    SELECT s.Id, s.StockNo, l.Code Loc, z.Code Zone, s.ProductId, p.Code Sku, p.Name, u.Code Uom, s.OwnerId, o.Code Owner,
           lt.LotNumber Lot, CAST(lt.ExpiryDate AS DATETIME2) Exp, pl.PalletNumber Lpn, s.QuantityOnHand OnHand, s.QuantityAllocated Alloc,
           CASE WHEN pl.Status = 'Damaged' THEN 'Damaged'
                WHEN lt.Status IN ('Hold', 'Quarantine') OR pl.Status = 'Hold' OR l.Status <> 'Active' OR z.Type = 'Quarantine' THEN 'Hold'
                WHEN lt.Status = 'Expired' OR lt.ExpiryDate < CAST(SYSUTCDATETIME() AS DATE) THEN 'Expired' ELSE 'Available' END Status,
           DATEDIFF(DAY, CAST(SYSUTCDATETIME() AS DATE), lt.ExpiryDate) Days, CAST(lt.ReceivedDate AS DATETIME2) Received
    FROM inventory.Stock s
    JOIN master.Locations l ON l.Id = s.LocationId
    LEFT JOIN master.Zones z ON z.Id = l.ZoneId
    JOIN master.Products p ON p.Id = s.ProductId
    JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
    JOIN master.Owners o ON o.Id = s.OwnerId
    LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
    LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
    WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND (@owner IS NULL OR o.Code = @owner)),
f AS (SELECT r.*, CASE WHEN Status = 'Available' AND OnHand > Alloc THEN OnHand - Alloc ELSE 0 END Avail FROM r)";

    private const string Match = "(@q IS NULL OR Sku LIKE @like OR Name LIKE @like OR Loc LIKE @like OR Lot LIKE @like OR Lpn LIKE @like)";
    private const string RowTab = @"(@tab = 'all' OR (@tab = 'avail' AND Avail > 0) OR (@tab = 'alloc' AND Alloc > 0)
        OR (@tab = 'exp' AND Days IS NOT NULL AND Days <= 30) OR (@tab = 'hold' AND Status <> 'Available'))";

    public async Task<FlowPage<BalRow>> ListAsync(Guid warehouseId, string view, string tab, string? q, string? owner, int page, int size, CancellationToken ct = default)
    {
        page = Math.Max(1, page); size = Math.Clamp(size, 1, WMS.DAL.Common.ExportLimit.Max);
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        owner = string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
        tab = tab is "avail" or "alloc" or "exp" or "hold" ? tab : "all";
        var p = new { wh = warehouseId, q, like = $"%{q}%", owner, tab, skip = (page - 1) * size, size };
        const string counts = @"
SELECT 'all' Status, COUNT(DISTINCT CONCAT(ProductId, OwnerId)) Count FROM f UNION ALL
SELECT 'avail', COUNT(DISTINCT CASE WHEN Avail > 0 THEN CONCAT(ProductId, OwnerId) END) FROM f UNION ALL
SELECT 'alloc', COUNT(DISTINCT CASE WHEN Alloc > 0 THEN CONCAT(ProductId, OwnerId) END) FROM f UNION ALL
SELECT 'exp', SUM(CASE WHEN Days IS NOT NULL AND Days <= 30 THEN 1 ELSE 0 END) FROM f UNION ALL
SELECT 'hold', SUM(CASE WHEN Status <> 'Available' THEN 1 ELSE 0 END) FROM f;";
        string list = view switch
        {
            "loc" or "lot" => $@"
SELECT CONCAT(ProductId, '|', OwnerId) Id, Id RowId, Loc, Zone, Sku, Name, Uom, Owner, Lot, Exp, Lpn, OnHand, Alloc, Avail,
       CASE WHEN Status <> 'Available' THEN OnHand ELSE 0 END Hold, Status, 1 Locs, CASE WHEN Lot IS NULL THEN 0 ELSE 1 END Lots, Days, COUNT(*) OVER () TotalRows
FROM f WHERE {Match} AND {RowTab}
ORDER BY {(view == "lot" ? "CASE WHEN Exp IS NULL THEN 1 ELSE 0 END, Exp, Sku, Loc" : "Loc, Sku, Lot")}
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;",
            _ => $@"
, g AS (
    SELECT ProductId, OwnerId, MIN(Sku) Sku, MIN(Name) Name, MIN(Uom) Uom, MIN(Owner) Owner, SUM(OnHand) OnHand, SUM(Alloc) Alloc, SUM(Avail) Avail,
           SUM(CASE WHEN Status <> 'Available' THEN OnHand ELSE 0 END) Hold, COUNT(DISTINCT Loc) Locs, COUNT(DISTINCT Lot) Lots, MIN(Exp) Exp, MIN(Days) Days,
           MAX(CASE WHEN {Match} THEN 1 ELSE 0 END) Hit, MAX(CASE WHEN {RowTab} THEN 1 ELSE 0 END) TabHit
    FROM f GROUP BY ProductId, OwnerId)
SELECT CONCAT(ProductId, '|', OwnerId) Id, Sku, Name, Uom, Owner, OnHand, Alloc, Avail, Hold, Locs, Lots, Exp, Days, COUNT(*) OVER () TotalRows
FROM g WHERE Hit = 1 AND TabHit = 1
ORDER BY Sku, Owner
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;",
        };
        using var m = await _db.QueryMultipleAsync(Cmd(Rows + counts + "\n" + Rows + list, p, ct));
        var cs = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<RowT>()).ToList();
        var total = rows.FirstOrDefault()?.TotalRows ?? 0;
        return new FlowPage<BalRow>
        {
            Items = rows.Cast<BalRow>().ToList(), Total = total, Page = page, PageSize = size,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)), Counts = cs,
        };
    }
    private sealed class RowT : BalRow { public int TotalRows { get; set; } }

    public async Task<(BalHead? Head, IReadOnlyList<BalStockRow> Rows, IReadOnlyList<BalSoRow> Sos, IReadOnlyList<BalMoveRow> Moves)> GetAsync(Guid warehouseId, Guid productId, Guid ownerId, CancellationToken ct = default)
    {
        var p = new { wh = warehouseId, pid = productId, oid = ownerId, owner = (string?)null };
        using var m = await _db.QueryMultipleAsync(Cmd(@"
SELECT p.Code Sku, p.Name, u.Code Uom, o.Code Owner, o.Name OwnerName, ISNULL(p.CostPrice, 0) Cost
FROM master.Products p JOIN master.Owners o ON o.Id = @oid LEFT JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId WHERE p.Id = @pid;
" + Rows.Replace("WHERE l.WarehouseId = @wh", "WHERE s.ProductId = @pid AND s.OwnerId = @oid AND l.WarehouseId = @wh") + @"
SELECT Id, StockNo, Loc, Zone, Lot, Exp, Lpn, OnHand, Alloc, Status, Received, Days FROM f
ORDER BY CASE WHEN Exp IS NULL THEN 1 ELSE 0 END, Exp, Loc;
SELECT so.SoNumber So, so.Id SoId, so.Status, a.AllocatedQuantity Qty, l.Code Loc, lt.LotNumber Lot, CAST(ISNULL(so.ShipByDeadline, so.RequestedShipDate) AS DATETIME2) Ship
FROM inventory.Stock s
JOIN master.Locations l ON l.Id = s.LocationId
JOIN outbound.OrderAllocations a ON a.StockId = s.Id AND a.Status = 'Active'
JOIN outbound.SalesOrderLines sl ON sl.Id = a.SalesOrderLineId
JOIN outbound.SalesOrders so ON so.Id = sl.SalesOrderId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
WHERE s.ProductId = @pid AND s.OwnerId = @oid AND l.WarehouseId = @wh
ORDER BY ISNULL(so.ShipByDeadline, so.RequestedShipDate), so.SoNumber;
SELECT TOP 40 m.PerformedAt At, m.MovementType Type, m.QuantityDelta Qty, l.Code Loc, m.ReferenceType RefType, m.Notes Ref, COALESCE(u.FullName, u.Email) [By]
FROM inventory.Stock s
JOIN master.Locations l ON l.Id = s.LocationId
JOIN inventory.StockMovements m ON m.StockId = s.Id
LEFT JOIN security.Users u ON u.Id = m.PerformedBy
WHERE s.ProductId = @pid AND s.OwnerId = @oid AND l.WarehouseId = @wh
ORDER BY m.PerformedAt DESC;", p, ct));
        var head = await m.ReadFirstOrDefaultAsync<BalHead>();
        var rows = (await m.ReadAsync<BalStockRow>()).AsList();
        var sos = (await m.ReadAsync<BalSoRow>()).AsList();
        var moves = (await m.ReadAsync<BalMoveRow>()).ToList();
        foreach (var x in moves) x.At = DateTime.SpecifyKind(x.At, DateTimeKind.Utc);
        return (head, rows, sos, moves);
    }

    public async Task<IReadOnlyList<BalOwner>> OwnersAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<BalOwner>(Cmd(@"
SELECT o.Code, o.Name FROM master.Owners o
WHERE EXISTS (SELECT 1 FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId WHERE s.OwnerId = o.Id AND l.WarehouseId = @wh AND s.QuantityOnHand > 0)
ORDER BY o.Code", new { wh = warehouseId }, ct))).AsList();
}
