using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Mobile;

// Read side of the scan app /M (home counts, "what did I scan", locate, putaway queue + suggestions).
// Everything is scoped to the signed-in warehouse. Writes go through the same BLL services the desktop uses.
// Indexes used: UQ Locations (WarehouseId, Code), Pallets PalletNumber, Products Code, ProductBarcodes Barcode,
// IX_Stock_Location / IX_Stock_Product, IX_Stock_Pallet, IX_PurchaseOrders_Warehouse, UX_Lots_Product_Number.
public sealed record MScanHit(string Kind, Guid Id, string Code, string? Name);

public sealed class MKitLink
{
    public Guid StockId { get; init; } public Guid HeaderId { get; init; } public string ReceivingNumber { get; init; } = "";
    public Guid KitProductId { get; init; } public string KitCode { get; init; } = ""; public string KitName { get; init; } = "";
}

public sealed class MKitPart
{
    public Guid HeaderId { get; init; } public Guid KitProductId { get; init; } public Guid ProductId { get; init; } public decimal QtyPerKit { get; init; }
}

public sealed class MStockRow
{
    public Guid StockId { get; init; } public decimal OnHand { get; init; } public decimal Allocated { get; init; }
    public Guid LocationId { get; init; } public string LocationCode { get; init; } = ""; public string ZoneType { get; init; } = ""; public string? ZoneName { get; init; }
    public Guid ProductId { get; init; } public string ProductCode { get; init; } = ""; public string ProductName { get; init; } = "";
    public Guid OwnerId { get; init; } public string OwnerCode { get; init; } = ""; public Guid UomId { get; init; } public string UomCode { get; init; } = "";
    public Guid? LotId { get; init; } public string? LotNumber { get; init; } public DateTime? ExpiryDate { get; init; } public string? LotStatus { get; init; }
    public Guid? PalletId { get; init; } public string? PalletNumber { get; init; } public string? PalletStatus { get; init; }
    public DateTime Since { get; init; }
}

public sealed record MSuggest(Guid LocationId, string Code, string? ZoneName, int SameSku, int Items, bool Empty);
// An existing lot of the SKU (receive wizard: a known lot fills the other lot fields, they stay as they are).
public sealed class MLot
{
    public Guid Id { get; init; } public string LotNumber { get; init; } = ""; public DateTime ReceivedDate { get; init; } public string Status { get; init; } = "";
    public DateTime? ExpiryDate { get; init; } public DateTime? ManufactureDate { get; init; } public string? SupplierLotNumber { get; init; }
    public string? Attr01 { get; init; } public string? Attr02 { get; init; } public string? Attr03 { get; init; } public string? Attr04 { get; init; } public string? Attr05 { get; init; }
    public string? Attr06 { get; init; } public string? Attr07 { get; init; } public string? Attr08 { get; init; } public string? Attr09 { get; init; } public string? Attr10 { get; init; }
}

// Orders waiting at pack in this warehouse: pack task Pending (IX_PackTasks_Status + IX_PackTasks_SalesOrder) or SO picked with no pack
// task yet (IX_SalesOrders_Warehouse leads WarehouseId, Status).
public sealed class MPackRow
{
    public Guid? Id { get; init; } public string? PackNumber { get; init; } public string SoNumber { get; init; } = "";
    public string? Customer { get; init; } public string? Channel { get; init; } public string? Carrier { get; init; } public string? Tote { get; init; }
    public DateTime? ShipBy { get; init; } public DateTime GeneratedAt { get; init; }
    public int Lines { get; init; } public decimal Pieces { get; init; } public decimal Packed { get; init; } public int Cartons { get; init; } public bool Mine { get; init; }
}

public sealed record MHomeCounts(int Receipts, int Putaway, int Picks, int Packs, int Counts);

public interface IMobileScanRepository
{
    Task<IReadOnlyList<MScanHit>> ResolveAsync(Guid warehouseId, string code, CancellationToken ct = default);
    Task<IReadOnlyList<MStockRow>> StockAsync(Guid warehouseId, Guid? productId, Guid? locationId, Guid? palletId, CancellationToken ct = default);
    Task<IReadOnlyList<MStockRow>> PutQueueAsync(Guid warehouseId, CancellationToken ct = default);
    Task<(IReadOnlyList<MKitLink> Links, IReadOnlyList<MKitPart> Parts)> PutKitsAsync(IReadOnlyCollection<Guid> stockIds, CancellationToken ct = default);
    Task<IReadOnlyList<MSuggest>> SuggestAsync(Guid warehouseId, Guid productId, Guid? excludeLocationId, bool lpn, int take, CancellationToken ct = default, WMS.DAL.Repositories.Inventory.Putaway.PutRule? rule = null);
    Task<MHomeCounts> HomeAsync(Guid warehouseId, CancellationToken ct = default);
    Task<MLot?> LotAsync(Guid productId, string lotNumber, CancellationToken ct = default);
    Task<IReadOnlyList<MPackRow>> PackQueueAsync(Guid warehouseId, Guid? userId, string? q, CancellationToken ct = default);
}

public interface IMobileScanRepositoryFactory { IMobileScanRepository For(Guid tenantId); }

public sealed class MobileScanRepositoryFactory : IMobileScanRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public MobileScanRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IMobileScanRepository For(Guid tenantId) => new MobileScanRepository(_cf.CreateConnection(tenantId));
}

internal sealed class MobileScanRepository : IMobileScanRepository
{
    private readonly IDbConnection _c;
    public MobileScanRepository(IDbConnection c) => _c = c;

    // A scan may be a location, an LPN, a SKU code or a product barcode (several Storers can share one barcode).
    public async Task<IReadOnlyList<MScanHit>> ResolveAsync(Guid warehouseId, string code, CancellationToken ct = default) =>
        (await _c.QueryAsync<MScanHit>(new CommandDefinition(@"
SELECT 'loc' Kind, l.Id, l.Code, z.Name FROM master.Locations l LEFT JOIN master.Zones z ON z.Id = l.ZoneId
WHERE l.WarehouseId = @wh AND l.Code = @code
UNION ALL
SELECT 'lpn', p.Id, p.PalletNumber, NULL FROM inventory.Pallets p
WHERE p.PalletNumber = @code AND (p.WarehouseId = @wh OR p.WarehouseId IS NULL)
UNION ALL
SELECT 'sku', p.Id, p.Code, p.Name FROM master.Products p WHERE p.Code = @code
UNION ALL
SELECT 'sku', p.Id, p.Code, p.Name FROM master.ProductBarcodes b JOIN master.Products p ON p.Id = b.ProductId
WHERE b.Barcode = @code AND b.IsActive = 1 AND p.Code <> @code;",
            new { wh = warehouseId, code }, cancellationToken: ct))).AsList();

    private const string StockSql = @"
SELECT s.Id StockId, s.QuantityOnHand OnHand, s.QuantityAllocated Allocated, l.Id LocationId, l.Code LocationCode, ISNULL(z.Type, '') ZoneType, z.Name ZoneName,
       p.Id ProductId, p.Code ProductCode, p.Name ProductName, o.Id OwnerId, o.Code OwnerCode, u.Id UomId, u.Code UomCode,
       lt.Id LotId, lt.LotNumber, CAST(lt.ExpiryDate AS datetime2) ExpiryDate, lt.Status LotStatus, pl.Id PalletId, pl.PalletNumber, pl.Status PalletStatus,
       COALESCE(s.LastMovementAt, s.CreatedAt) Since
FROM inventory.Stock s
JOIN master.Locations l ON l.Id = s.LocationId LEFT JOIN master.Zones z ON z.Id = l.ZoneId
JOIN master.Products p ON p.Id = s.ProductId JOIN master.Owners o ON o.Id = s.OwnerId JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0";

    public async Task<IReadOnlyList<MStockRow>> StockAsync(Guid warehouseId, Guid? productId, Guid? locationId, Guid? palletId, CancellationToken ct = default) =>
        (await _c.QueryAsync<MStockRow>(new CommandDefinition(StockSql + @"
  AND (@pid IS NULL OR s.ProductId = @pid) AND (@lid IS NULL OR s.LocationId = @lid) AND (@pal IS NULL OR s.PalletId = @pal)
ORDER BY CASE WHEN lt.ExpiryDate IS NULL THEN 1 ELSE 0 END, lt.ExpiryDate, l.Code, p.Code;",
            new { wh = warehouseId, pid = productId, lid = locationId, pal = palletId }, cancellationToken: ct))).AsList();

    // Waiting for putaway = stock sitting in a Receiving / Staging zone, oldest first.
    public async Task<IReadOnlyList<MStockRow>> PutQueueAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _c.QueryAsync<MStockRow>(new CommandDefinition(StockSql + @"
  AND z.Type IN ('Receiving', 'Staging')
ORDER BY COALESCE(s.LastMovementAt, s.CreatedAt), pl.PalletNumber, p.Code;", new { wh = warehouseId }, cancellationToken: ct))).AsList();

    // Which virtual-kit receipt brought each loose stock row in (its latest receive movement -> ReceivingLines kit columns), plus
    // every part of those kits on those receipts, so the putaway queue can show "kit x n" groups (PutGroups.Build).
    // IX_StockMovements_Stock (StockId, PerformedAt) then ReceivingLines PK; parts read by UX_ReceivingLines_Header_LineNumber (leading ReceivingHeaderId).
    public async Task<(IReadOnlyList<MKitLink> Links, IReadOnlyList<MKitPart> Parts)> PutKitsAsync(IReadOnlyCollection<Guid> stockIds, CancellationToken ct = default)
    {
        if (stockIds.Count == 0) return (Array.Empty<MKitLink>(), Array.Empty<MKitPart>());
        var links = (await _c.QueryAsync<MKitLink>(new CommandDefinition(@"
SELECT x.StockId, h.Id HeaderId, h.ReceivingNumber, rl.KitProductId, k.Code KitCode, k.Name KitName
FROM (SELECT m.StockId, m.ReferenceId, ROW_NUMBER() OVER (PARTITION BY m.StockId ORDER BY m.PerformedAt DESC) rn
      FROM inventory.StockMovements m WHERE m.StockId IN @ids AND m.ReferenceType = 'ReceivingLine' AND m.QuantityDelta > 0) x
JOIN inbound.ReceivingLines rl ON rl.Id = x.ReferenceId
JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId
JOIN master.Products k ON k.Id = rl.KitProductId
WHERE x.rn = 1;", new { ids = stockIds }, cancellationToken: ct))).AsList();
        if (links.Count == 0) return (links, Array.Empty<MKitPart>());
        var parts = (await _c.QueryAsync<MKitPart>(new CommandDefinition(@"
SELECT rl.ReceivingHeaderId HeaderId, rl.KitProductId, rl.ProductId, MAX(rl.QtyPerKit) QtyPerKit
FROM inbound.ReceivingLines rl
WHERE rl.ReceivingHeaderId IN @hs AND rl.KitProductId IS NOT NULL
GROUP BY rl.ReceivingHeaderId, rl.KitProductId, rl.ProductId;", new { hs = links.Select(l => l.HeaderId).Distinct().ToList() }, cancellationToken: ct))).AsList();
        return (links, parts);
    }

    // Storage bins for a SKU (an LPN only goes where MaxLpnCount still has room): bins already holding it first (keeps one SKU together), then empty bins, then low BinRank.
    // Bin choice follows the Putaway Strategy rule (PutRule; null = built-in default: same SKU > empty > mixed, pick faces last, BinRank).
    public async Task<IReadOnlyList<MSuggest>> SuggestAsync(Guid warehouseId, Guid productId, Guid? excludeLocationId, bool lpn, int take, CancellationToken ct = default, WMS.DAL.Repositories.Inventory.Putaway.PutRule? rule = null)
    {
        var r = rule ?? WMS.DAL.Repositories.Inventory.Putaway.PutRule.Default;
        return (await _c.QueryAsync<MSuggest>(new CommandDefinition($@"
SELECT TOP (@take) l.Id LocationId, l.Code, z.Name ZoneName, ISNULL(x.Same, 0) SameSku, ISNULL(x.Items, 0) Items, CAST(CASE WHEN ISNULL(x.Items, 0) = 0 THEN 1 ELSE 0 END AS bit) Empty
FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
OUTER APPLY (SELECT SUM(CASE WHEN s.ProductId = @pid THEN 1 ELSE 0 END) Same, COUNT(*) Items, COUNT(DISTINCT s.PalletId) Lpns FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) x
WHERE l.WarehouseId = @wh AND l.IsActive = 1 AND l.Status = 'Active' AND (@ex IS NULL OR l.Id <> @ex)
  AND {r.Where}
  AND (@lpn = 0 OR l.MaxLpnCount IS NULL OR ISNULL(x.Lpns, 0) < l.MaxLpnCount)
ORDER BY {r.OrderBy};",
            new { wh = warehouseId, pid = productId, ex = excludeLocationId, lpn, take }, cancellationToken: ct))).AsList();
    }

    public async Task<MHomeCounts> HomeAsync(Guid warehouseId, CancellationToken ct = default) =>
        await _c.QuerySingleAsync<MHomeCounts>(new CommandDefinition(@"
SELECT
 (SELECT COUNT(*) FROM inbound.PurchaseOrders WHERE WarehouseId = @wh AND Status IN ('Open', 'Receiving')) Receipts,
 (SELECT COUNT(DISTINCT COALESCE(CAST(s.PalletId AS varchar(36)), CAST(s.Id AS varchar(36)))) FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
    JOIN master.Zones z ON z.Id = l.ZoneId WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND z.Type IN ('Receiving', 'Staging')) Putaway,
 (SELECT COUNT(*) FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId WHERE so.WarehouseId = @wh AND t.Status IN ('Pending', 'InProgress')) Picks,
 (SELECT COUNT(*) FROM outbound.PackTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId WHERE so.WarehouseId = @wh AND t.Status = 'Pending')
 + (SELECT COUNT(*) FROM outbound.SalesOrders so WHERE so.WarehouseId = @wh AND so.Status IN ('Picked', 'PartiallyPicked')
    AND NOT EXISTS (SELECT 1 FROM outbound.PackTasks x WHERE x.SalesOrderId = so.Id AND x.Status <> 'Cancelled')
    AND EXISTS (SELECT 1 FROM outbound.SalesOrderLines x WHERE x.SalesOrderId = so.Id AND x.PickedQuantity > 0)) Packs,
 (SELECT COUNT(*) FROM counts.CycleCounts WHERE WarehouseId = @wh AND Status = 'Counting') Counts;",
            new { wh = warehouseId }, cancellationToken: ct));

    // UX_Lots_Product_Number seek.
    public async Task<MLot?> LotAsync(Guid productId, string lotNumber, CancellationToken ct = default) =>
        await _c.QuerySingleOrDefaultAsync<MLot>(new CommandDefinition(@"
SELECT Id, LotNumber, ReceivedDate, Status, ExpiryDate, ManufactureDate, SupplierLotNumber,
       Attr01, Attr02, Attr03, Attr04, Attr05, Attr06, Attr07, Attr08, Attr09, Attr10
FROM inventory.Lots WHERE ProductId = @productId AND LotNumber = @lotNumber",
            new { productId, lotNumber }, cancellationToken: ct));

    public async Task<IReadOnlyList<MPackRow>> PackQueueAsync(Guid warehouseId, Guid? userId, string? q, CancellationToken ct = default) =>
        (await _c.QueryAsync<MPackRow>(new CommandDefinition(@"
WITH w AS (
    SELECT pt.Id, pt.PackNumber, pt.SalesOrderId, pt.AssignedTo, pt.GeneratedAt
    FROM outbound.PackTasks pt JOIN outbound.SalesOrders so ON so.Id = pt.SalesOrderId
    WHERE pt.Status = 'Pending' AND so.WarehouseId = @wh
    UNION ALL   -- picked orders nobody opened at pack yet (scanning them creates the pack task, as on /PackStation)
    SELECT NULL, NULL, so.Id, NULL, so.UpdatedAt
    FROM outbound.SalesOrders so
    WHERE so.WarehouseId = @wh AND so.Status IN ('Picked', 'PartiallyPicked')
      AND NOT EXISTS (SELECT 1 FROM outbound.PackTasks x WHERE x.SalesOrderId = so.Id AND x.Status <> 'Cancelled')
      AND EXISTS (SELECT 1 FROM outbound.SalesOrderLines x WHERE x.SalesOrderId = so.Id AND x.PickedQuantity > 0))
SELECT TOP 100 w.Id, w.PackNumber, so.SoNumber,
       COALESCE(co.RecipientName, cu.Name) Customer, ch.Name Channel,
       COALESCE(fo.CarrierName, co.PlatformCarrierName) Carrier,
       (SELECT TOP 1 pk.Tote FROM outbound.PickTasks pk WHERE pk.SalesOrderId = so.Id AND pk.Status IN ('Picked','PartiallyPicked') ORDER BY pk.GeneratedAt DESC) Tote,
       COALESCE(co.ShipByDeadline, so.ShipByDeadline) ShipBy, ISNULL(w.GeneratedAt, so.CreatedAt) GeneratedAt,
       l.Lines, l.Pieces, ISNULL(c.Packed, 0) Packed, ISNULL(c.Cartons, 0) Cartons,
       CAST(CASE WHEN w.AssignedTo = @me THEN 1 ELSE 0 END AS bit) Mine
FROM w
JOIN outbound.SalesOrders so ON so.Id = w.SalesOrderId
JOIN master.Customers cu ON cu.Id = so.CustomerId
OUTER APPLY (SELECT COUNT(*) Lines, SUM(x.PickedQuantity) Pieces FROM outbound.SalesOrderLines x WHERE x.SalesOrderId = so.Id AND x.PickedQuantity > 0) l
OUTER APPLY (SELECT COUNT(DISTINCT cc.Id) Cartons, SUM(cl.Quantity) Packed FROM outbound.Cartons cc
             LEFT JOIN outbound.CartonLines cl ON cl.CartonId = cc.Id WHERE cc.PackTaskId = w.Id AND cc.Status <> 'Voided') c
LEFT JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = so.Id
LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
WHERE (@q IS NULL OR w.PackNumber LIKE @q + '%' OR so.SoNumber LIKE @q + '%' OR co.ExternalOrderNumber LIKE @q + '%')
ORDER BY CASE WHEN w.AssignedTo = @me THEN 0 ELSE 1 END, ISNULL(c.Packed, 0) DESC, COALESCE(co.ShipByDeadline, so.ShipByDeadline), ISNULL(w.GeneratedAt, so.CreatedAt);",
            new { wh = warehouseId, me = userId, q }, cancellationToken: ct))).AsList();
}
