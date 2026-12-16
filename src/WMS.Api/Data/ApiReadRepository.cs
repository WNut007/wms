using System.Data;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.Contracts.V1;

namespace WMS.Api.Data;

// Read side of /wms/v1 against the data DB (live tenant DB, or its _Sandbox copy on sandbox-api).
// Index use: products by sku -> UX on Products.Code; changed-since sync -> IX_Products_Owner_Changed;
// barcodes -> IX_ProductBarcodes_Product; units -> UX_PackKeyLevels_Key_Level; balances -> IX_Stock_Owner.
public sealed class ApiReadRepository
{
    private readonly ITenantConnectionFactory _cf;
    public ApiReadRepository(ITenantConnectionFactory cf) => _cf = cf;

    public async Task<IReadOnlyList<WarehouseDto>> WarehousesAsync(Guid tenantId, CancellationToken ct)
    {
        using var db = _cf.CreateConnection(tenantId);
        return (await db.QueryAsync<WarehouseRow>(new CommandDefinition(
            "SELECT Code, Name, Type, IsActive FROM master.Warehouses ORDER BY Code;", cancellationToken: ct)))
            .Select(r => new WarehouseDto(r.Code, r.Name, r.Type, r.IsActive)).ToList();
    }

    public async Task<IReadOnlyList<UomDto>> UomsAsync(Guid tenantId, CancellationToken ct)
    {
        using var db = _cf.CreateConnection(tenantId);
        return (await db.QueryAsync<UomRow>(new CommandDefinition(
            "SELECT Code, Name, Type FROM master.UnitsOfMeasure WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct)))
            .Select(r => new UomDto(r.Code, r.Name, r.Type)).ToList();
    }

    public async Task<IReadOnlyList<CarrierDto>> CarriersAsync(Guid tenantId, CancellationToken ct)
    {
        using var db = _cf.CreateConnection(tenantId);
        return (await db.QueryAsync<UomRow>(new CommandDefinition(
            "SELECT Code, Name FROM master.Carriers WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct)))
            .Select(r => new CarrierDto(r.Code, r.Name)).ToList();
    }

    private const string ProductSelect = @"
        SELECT p.Id, p.PackKeyId, o.Code AS Owner, p.Code AS Sku, p.Name, p.NameEn, c.Code AS Category, p.Brand,
               COALESCE(k.Code, '') AS PackKey, u.Code AS BaseUom, p.TrackingMethod, p.ShelfLifeDays, p.Status, p.ChangedAt
        FROM master.Products p
        JOIN master.Owners o ON o.Id = p.OwnerId
        JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
        LEFT JOIN master.ProductCategories c ON c.Id = p.CategoryId
        LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId";

    public async Task<ProductDto?> ProductAsync(Guid tenantId, Guid ownerId, string sku, CancellationToken ct)
    {
        using var db = _cf.CreateConnection(tenantId);
        var row = await db.QuerySingleOrDefaultAsync<ProductRow>(new CommandDefinition(
            ProductSelect + " WHERE p.Code = @sku AND p.OwnerId = @ownerId;", new { sku, ownerId }, cancellationToken: ct));
        if (row is null) return null;
        return (await ExpandAsync(db, new[] { row }, ct))[0];
    }

    public async Task<(IReadOnlyList<ProductDto> Items, string? Next)> ProductsAsync(Guid tenantId, Guid ownerId,
        DateTime? updatedSince, DateTime? afterAt, Guid? afterId, int limit, CancellationToken ct)
    {
        // DateTime params must go as datetime2: Dapper's default (datetime, 3 ms) never equals ChangedAt, so the cursor would not advance.
        DynamicParameters Args()
        {
            var a = new DynamicParameters(new { ownerId, afterId, take = limit + 1 });
            a.Add("since", updatedSince, System.Data.DbType.DateTime2);
            a.Add("afterAt", afterAt, System.Data.DbType.DateTime2);
            return a;
        }
        using var db = _cf.CreateConnection(tenantId);
        var rows = (await db.QueryAsync<ProductRow>(new CommandDefinition(ProductSelect + @"
            WHERE p.OwnerId = @ownerId
              AND (@since IS NULL OR p.ChangedAt > @since)
              AND (@afterAt IS NULL OR p.ChangedAt > @afterAt OR (p.ChangedAt = @afterAt AND p.Id > @afterId))
            ORDER BY p.ChangedAt, p.Id
            OFFSET 0 ROWS FETCH NEXT @take ROWS ONLY;",
            Args(), cancellationToken: ct))).AsList();
        string? next = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(limit);
            next = Cursor.Keyset(rows[^1].ChangedAt, rows[^1].Id);
        }
        return (await ExpandAsync(db, rows, ct), next);
    }

    private static async Task<List<ProductDto>> ExpandAsync(IDbConnection db, IReadOnlyList<ProductRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return new();
        var ids = rows.Select(r => r.Id).ToList();
        var keys = rows.Where(r => r.PackKeyId is not null).Select(r => r.PackKeyId!.Value).Distinct().ToList();
        using var m = await db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT ProductId, Barcode, BarcodeType, IsPrimary FROM master.ProductBarcodes
            WHERE ProductId IN @ids AND IsActive = 1 ORDER BY IsPrimary DESC, CreatedAt;
            SELECT l.PackKeyId, l.LevelType, u.Code AS Uom, l.QtyPerBase, l.LengthCm, l.WidthCm, l.HeightCm, l.WeightKg
            FROM master.PackKeyLevels l JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
            WHERE l.PackKeyId IN @keys AND l.IsActive = 1 ORDER BY l.PackKeyId, l.LevelNo;",
            new { ids, keys = keys.Count == 0 ? new List<Guid> { Guid.Empty } : keys }, cancellationToken: ct));
        var barcodes = (await m.ReadAsync<BarcodeRow>()).ToLookup(b => b.ProductId);
        var units = (await m.ReadAsync<UnitRow>()).ToLookup(u => u.PackKeyId);
        return rows.Select(r => new ProductDto(r.Owner, r.Sku, r.Name, r.NameEn, r.Category, r.Brand, r.PackKey, r.BaseUom,
            r.TrackingMethod, r.ShelfLifeDays, r.Status,
            barcodes[r.Id].Select(b => new BarcodeDto(b.Barcode, b.BarcodeType, b.IsPrimary)).ToList(),
            r.PackKeyId is { } k ? units[k].Select(u => new UnitDto(u.LevelType, u.Uom, u.QtyPerBase, u.LengthCm, u.WidthCm, u.HeightCm, u.WeightKg)).ToList()
                                 : new List<UnitDto>(),
            DateTime.SpecifyKind(r.ChangedAt, DateTimeKind.Utc))).ToList();
    }

    // onHold = quarantine / returns zones or non-Active locations; available never below 0.
    public async Task<(IReadOnlyList<BalanceDto> Items, string? Next)> BalancesAsync(Guid tenantId, Guid ownerId,
        string? sku, string? warehouse, bool byLot, int skip, int limit, CancellationToken ct)
    {
        using var db = _cf.CreateConnection(tenantId);
        var rows = (await db.QueryAsync<BalanceRow>(new CommandDefinition(@"
            SELECT o.Code AS Owner, p.Code AS Sku, w.Code AS Warehouse,
                   CASE WHEN @byLot = 1 THEN lt.LotNumber END AS Lot,
                   CASE WHEN @byLot = 1 THEN lt.ExpiryDate END AS ExpiryDate,
                   SUM(s.QuantityOnHand) AS OnHand, SUM(s.QuantityAllocated) AS Allocated,
                   SUM(CASE WHEN z.Type IN ('Quarantine', 'Returns') OR l.Status <> 'Active'
                            THEN s.QuantityOnHand - s.QuantityAllocated ELSE 0 END) AS OnHold,
                   u.Code AS BaseUom, MAX(s.LastMovementAt) AS LastMovementAt
            FROM inventory.Stock s
            JOIN master.Products p ON p.Id = s.ProductId
            JOIN master.Owners o ON o.Id = s.OwnerId
            JOIN master.Locations l ON l.Id = s.LocationId
            JOIN master.Zones z ON z.Id = l.ZoneId
            JOIN master.Warehouses w ON w.Id = l.WarehouseId
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
            WHERE s.OwnerId = @ownerId AND s.QuantityOnHand <> 0
              AND (@sku IS NULL OR p.Code = @sku) AND (@warehouse IS NULL OR w.Code = @warehouse)
            GROUP BY o.Code, p.Code, w.Code, CASE WHEN @byLot = 1 THEN lt.LotNumber END,
                     CASE WHEN @byLot = 1 THEN lt.ExpiryDate END, u.Code
            ORDER BY p.Code, w.Code, Lot
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;",
            new { ownerId, sku, warehouse, byLot, skip, take = limit + 1 }, cancellationToken: ct))).AsList();
        string? next = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(limit);
            next = Cursor.Offset(skip + limit);
        }
        return (rows.Select(r => new BalanceDto(r.Owner, r.Sku, r.Warehouse, r.Lot,
            r.ExpiryDate is { } d ? DateOnly.FromDateTime(d) : null, r.OnHand, r.Allocated, Math.Max(0, r.OnHold),
            Math.Max(0, r.OnHand - r.Allocated - Math.Max(0, r.OnHold)), r.BaseUom,
            r.LastMovementAt is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null)).ToList(), next);
    }

    private sealed class WarehouseRow { public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string? Type { get; set; } public bool IsActive { get; set; } }
    private sealed class UomRow { public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string? Type { get; set; } }
    private sealed class ProductRow
    {
        public Guid Id { get; set; }
        public Guid? PackKeyId { get; set; }
        public string Owner { get; set; } = "";
        public string Sku { get; set; } = "";
        public string Name { get; set; } = "";
        public string? NameEn { get; set; }
        public string? Category { get; set; }
        public string? Brand { get; set; }
        public string PackKey { get; set; } = "";
        public string BaseUom { get; set; } = "";
        public string TrackingMethod { get; set; } = "None";
        public int? ShelfLifeDays { get; set; }
        public string Status { get; set; } = "";
        public DateTime ChangedAt { get; set; }
    }
    private sealed class BarcodeRow { public Guid ProductId { get; set; } public string Barcode { get; set; } = ""; public string? BarcodeType { get; set; } public bool IsPrimary { get; set; } }
    private sealed class UnitRow
    {
        public Guid PackKeyId { get; set; }
        public string LevelType { get; set; } = "";
        public string Uom { get; set; } = "";
        public decimal QtyPerBase { get; set; }
        public decimal? LengthCm { get; set; }
        public decimal? WidthCm { get; set; }
        public decimal? HeightCm { get; set; }
        public decimal? WeightKg { get; set; }
    }
    private sealed class BalanceRow
    {
        public string Owner { get; set; } = "";
        public string Sku { get; set; } = "";
        public string Warehouse { get; set; } = "";
        public string? Lot { get; set; }
        public DateTime? ExpiryDate { get; set; }
        public decimal OnHand { get; set; }
        public decimal Allocated { get; set; }
        public decimal OnHold { get; set; }
        public string BaseUom { get; set; } = "";
        public DateTime? LastMovementAt { get; set; }
    }
}
