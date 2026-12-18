using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Mobile;

// Read side of the scan app /M (home counts, "what did I scan", locate, putaway queue + suggestions).
// Everything is scoped to the signed-in warehouse. Writes go through the same BLL services the desktop uses.
// Indexes used: UQ Locations (WarehouseId, Code), Pallets PalletNumber, Products Code, ProductBarcodes Barcode,
// IX_Stock_Location / IX_Stock_Product, IX_Stock_Pallet, IX_PurchaseOrders_Warehouse, UX_Lots_Product_Number.
public sealed record MScanHit(string Kind, Guid Id, string Code, string? Name);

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

public sealed record MHomeCounts(int Receipts, int Putaway, int Picks, int Packs, int Counts);

public interface IMobileScanRepository
{
    Task<IReadOnlyList<MScanHit>> ResolveAsync(Guid warehouseId, string code, CancellationToken ct = default);
    Task<IReadOnlyList<MStockRow>> StockAsync(Guid warehouseId, Guid? productId, Guid? locationId, Guid? palletId, CancellationToken ct = default);
    Task<IReadOnlyList<MStockRow>> PutQueueAsync(Guid warehouseId, CancellationToken ct = default);
    Task<IReadOnlyList<MSuggest>> SuggestAsync(Guid warehouseId, Guid productId, Guid? excludeLocationId, bool lpn, int take, CancellationToken ct = default);
    Task<MHomeCounts> HomeAsync(Guid warehouseId, CancellationToken ct = default);
    Task<MLot?> LotAsync(Guid productId, string lotNumber, CancellationToken ct = default);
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

    // Storage bins for a SKU (an LPN only goes where MaxLpnCount still has room): bins already holding it first (keeps one SKU together), then empty bins, then low BinRank.
    public async Task<IReadOnlyList<MSuggest>> SuggestAsync(Guid warehouseId, Guid productId, Guid? excludeLocationId, bool lpn, int take, CancellationToken ct = default) =>
        (await _c.QueryAsync<MSuggest>(new CommandDefinition(@"
SELECT TOP (@take) l.Id LocationId, l.Code, z.Name ZoneName, ISNULL(x.Same, 0) SameSku, ISNULL(x.Items, 0) Items, CAST(CASE WHEN ISNULL(x.Items, 0) = 0 THEN 1 ELSE 0 END AS bit) Empty
FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
OUTER APPLY (SELECT SUM(CASE WHEN s.ProductId = @pid THEN 1 ELSE 0 END) Same, COUNT(*) Items, COUNT(DISTINCT s.PalletId) Lpns FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) x
WHERE l.WarehouseId = @wh AND l.IsActive = 1 AND l.Status = 'Active' AND z.Type = 'Storage' AND (@ex IS NULL OR l.Id <> @ex)
  AND (ISNULL(x.Items, 0) = 0 OR ISNULL(x.Same, 0) > 0 OR l.AllowMultipleItems = 1)
  AND (@lpn = 0 OR l.MaxLpnCount IS NULL OR ISNULL(x.Lpns, 0) < l.MaxLpnCount)
ORDER BY CASE WHEN ISNULL(x.Same, 0) > 0 THEN 0 WHEN ISNULL(x.Items, 0) = 0 THEN 1 ELSE 2 END, l.IsPickface, ISNULL(l.BinRank, 999), l.Code;",
            new { wh = warehouseId, pid = productId, ex = excludeLocationId, lpn, take }, cancellationToken: ct))).AsList();

    public async Task<MHomeCounts> HomeAsync(Guid warehouseId, CancellationToken ct = default) =>
        await _c.QuerySingleAsync<MHomeCounts>(new CommandDefinition(@"
SELECT
 (SELECT COUNT(*) FROM inbound.PurchaseOrders WHERE WarehouseId = @wh AND Status IN ('Open', 'Receiving')) Receipts,
 (SELECT COUNT(DISTINCT COALESCE(CAST(s.PalletId AS varchar(36)), CAST(s.Id AS varchar(36)))) FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
    JOIN master.Zones z ON z.Id = l.ZoneId WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND z.Type IN ('Receiving', 'Staging')) Putaway,
 (SELECT COUNT(*) FROM outbound.PickTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId WHERE so.WarehouseId = @wh AND t.Status IN ('Pending', 'InProgress')) Picks,
 (SELECT COUNT(*) FROM outbound.PackTasks t JOIN outbound.SalesOrders so ON so.Id = t.SalesOrderId WHERE so.WarehouseId = @wh AND t.Status = 'Pending') Packs,
 (SELECT COUNT(*) FROM counts.CycleCounts WHERE WarehouseId = @wh AND Status = 'Counting') Counts;",
            new { wh = warehouseId }, cancellationToken: ct));

    // UX_Lots_Product_Number seek.
    public async Task<MLot?> LotAsync(Guid productId, string lotNumber, CancellationToken ct = default) =>
        await _c.QuerySingleOrDefaultAsync<MLot>(new CommandDefinition(@"
SELECT Id, LotNumber, ReceivedDate, Status, ExpiryDate, ManufactureDate, SupplierLotNumber,
       Attr01, Attr02, Attr03, Attr04, Attr05, Attr06, Attr07, Attr08, Attr09, Attr10
FROM inventory.Lots WHERE ProductId = @productId AND LotNumber = @lotNumber",
            new { productId, lotNumber }, cancellationToken: ct));
}
