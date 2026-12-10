using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

internal sealed class OmsCatalogRepository : IOmsCatalogRepository
{
    // Owner's products today: active ProductOwners link inside its effective window,
    // active product. DefaultPrice = oms.OwnerProductPrices for the base UOM.
    private const string OwnerProducts = @"
        FROM master.ProductOwners po
        JOIN master.Products p         ON p.Id = po.ProductId AND p.Status = 'Active'
        JOIN master.UnitsOfMeasure bu  ON bu.Id = p.BaseUomId
        LEFT JOIN oms.OwnerProductPrices pr ON pr.OwnerId = po.OwnerId AND pr.ProductId = p.Id AND pr.UomId = p.BaseUomId
        OUTER APPLY (SELECT TOP (1) b.Barcode FROM master.ProductBarcodes b
                     WHERE b.ProductId = p.Id AND b.IsActive = 1 ORDER BY b.IsPrimary DESC, b.Barcode) bc
        WHERE po.OwnerId = @ownerId AND po.IsActive = 1
          AND po.EffectiveFrom <= CAST(SYSUTCDATETIME() AS DATE)
          AND (po.EffectiveTo IS NULL OR po.EffectiveTo >= CAST(SYSUTCDATETIME() AS DATE))";

    private const string HitColumns = @"
        p.Id AS ProductId, p.Code, p.Name, po.OwnerSku, bc.Barcode, p.Brand,
        p.BaseUomId, bu.Code AS BaseUomCode, pr.BasePrice AS DefaultPrice";

    private readonly IDbConnection _db;

    public OmsCatalogRepository(IDbConnection db) => _db = db;

    public async Task<IReadOnlyList<OwnerProductHit>> SearchOwnerProductsAsync(
        Guid ownerId, string term, int top, CancellationToken ct = default)
    {
        term = (term ?? "").Trim();
        top = Math.Clamp(top, 1, 50);
        var prefix = EscapeLike(term) + "%";
        // Codes / SKU / barcode by prefix. Name by contains only from 2 characters:
        // the Owner filter keeps the scanned set to one client's catalogue.
        var sql = $@"SELECT DISTINCT TOP (@top) {HitColumns}
            {OwnerProducts}
              AND (@term = ''
                   OR p.Code LIKE @prefix ESCAPE '\'
                   OR po.OwnerSku LIKE @prefix ESCAPE '\'
                   OR EXISTS (SELECT 1 FROM master.ProductBarcodes b2
                              WHERE b2.ProductId = p.Id AND b2.IsActive = 1 AND b2.Barcode LIKE @prefix ESCAPE '\')
                   OR (LEN(@term) >= 2 AND p.Name LIKE @contains ESCAPE '\'))
            ORDER BY p.Code";
        return (await _db.QueryAsync<OwnerProductHit>(new CommandDefinition(sql,
            new { ownerId, top, term, prefix, contains = "%" + EscapeLike(term) + "%" },
            cancellationToken: ct))).AsList();
    }

    // Sell units of a set of products (the "prod" CTE: Id, BaseUomId, already limited
    // to the Owner's products). Base UOM first, then every active conversion into the
    // base UOM. Weight: the conversion's own WeightKg, else the base weight × factor.
    private const string UomsFromProd = @"
        , bw AS (
            SELECT prod.Id, w.WeightKg
            FROM prod
            OUTER APPLY (SELECT TOP (1) CASE WHEN uc.FromUomId = uc.ToUomId THEN uc.WeightKg
                                             ELSE uc.WeightKg / NULLIF(uc.Factor, 0) END AS WeightKg
                         FROM master.UomConversions uc
                         WHERE uc.ProductId = prod.Id AND uc.ToUomId = prod.BaseUomId AND uc.IsActive = 1
                           AND uc.WeightKg IS NOT NULL
                         ORDER BY CASE WHEN uc.FromUomId = uc.ToUomId THEN 0 ELSE 1 END, uc.Factor) w)
        SELECT prod.Id AS ProductId, u.Id AS UomId, u.Code, u.Name, CAST(1 AS DECIMAL(18,6)) AS Factor, CAST(1 AS BIT) AS IsBase,
               pr.BasePrice AS Price, CAST(bw.WeightKg AS DECIMAL(18,4)) AS WeightKg
        FROM prod
        JOIN bw ON bw.Id = prod.Id
        JOIN master.UnitsOfMeasure u ON u.Id = prod.BaseUomId
        LEFT JOIN oms.OwnerProductPrices pr ON pr.OwnerId = @ownerId AND pr.ProductId = prod.Id AND pr.UomId = u.Id
        UNION ALL
        SELECT prod.Id, u.Id, u.Code, u.Name, CAST(uc.Factor AS DECIMAL(18,6)), CAST(0 AS BIT), pr.BasePrice,
               CAST(COALESCE(uc.WeightKg, bw.WeightKg * uc.Factor) AS DECIMAL(18,4))
        FROM prod
        JOIN bw ON bw.Id = prod.Id
        JOIN master.UomConversions uc ON uc.ProductId = prod.Id AND uc.IsActive = 1
                                      AND uc.ToUomId = prod.BaseUomId AND uc.FromUomId <> prod.BaseUomId
        JOIN master.UnitsOfMeasure u ON u.Id = uc.FromUomId AND u.IsActive = 1
        LEFT JOIN oms.OwnerProductPrices pr ON pr.OwnerId = @ownerId AND pr.ProductId = prod.Id AND pr.UomId = u.Id";

    public Task<IReadOnlyList<ProductUomOption>> GetProductUomsAsync(
        Guid ownerId, Guid productId, CancellationToken ct = default) =>
        GetProductUomsAsync(ownerId, new[] { productId }, ct);

    public async Task<IReadOnlyList<ProductUomOption>> GetProductUomsAsync(
        Guid ownerId, IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        var ids = productIds.Where(i => i != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return Array.Empty<ProductUomOption>();
        var result = new List<ProductUomOption>();
        foreach (var chunk in ids.Chunk(1000))
        {
            var sql = @"WITH prod AS (
                  SELECT p.Id, p.BaseUomId
                  FROM OPENJSON(@ids) WITH (Id UNIQUEIDENTIFIER '$') j
                  JOIN master.Products p ON p.Id = j.Id AND p.Status = 'Active'
                  WHERE EXISTS (SELECT 1 FROM master.ProductOwners po
                                WHERE po.ProductId = p.Id AND po.OwnerId = @ownerId AND po.IsActive = 1))" + UomsFromProd + @"
                ORDER BY ProductId, IsBase DESC, Factor";
            result.AddRange(await _db.QueryAsync<ProductUomOption>(new CommandDefinition(sql,
                new { ownerId, ids = System.Text.Json.JsonSerializer.Serialize(chunk) }, cancellationToken: ct)));
        }
        return result;
    }

    public async Task<IReadOnlyList<OwnerProductKeyHit>> FindOwnerProductsAsync(
        Guid ownerId, IReadOnlyCollection<string> codes, CancellationToken ct = default)
    {
        var keys = codes.Select(c => (c ?? "").Trim()).Where(c => c.Length is > 0 and <= 100)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keys.Length == 0) return Array.Empty<OwnerProductKeyHit>();
        var result = new List<OwnerProductKeyHit>();
        foreach (var chunk in keys.Chunk(500))
        {
            // Same preference as FindOwnerProductAsync: code, then Owner SKU, then barcode.
            var sql = $@"SELECT k.[Key], x.*
                FROM OPENJSON(@keys) WITH ([Key] VARCHAR(100) '$') k
                CROSS APPLY (SELECT TOP (1) {HitColumns}
                             {OwnerProducts}
                               AND (p.Code = k.[Key] OR po.OwnerSku = k.[Key]
                                    OR EXISTS (SELECT 1 FROM master.ProductBarcodes b2
                                               WHERE b2.ProductId = p.Id AND b2.IsActive = 1 AND b2.Barcode = k.[Key]))
                             ORDER BY CASE WHEN p.Code = k.[Key] THEN 0 WHEN po.OwnerSku = k.[Key] THEN 1 ELSE 2 END) x";
            result.AddRange(await _db.QueryAsync<OwnerProductKeyHit>(new CommandDefinition(sql,
                new { ownerId, keys = System.Text.Json.JsonSerializer.Serialize(chunk) }, cancellationToken: ct)));
        }
        return result;
    }

    public async Task<OwnerCatalog> GetOwnerCatalogAsync(Guid ownerId, int maxProducts, CancellationToken ct = default)
    {
        maxProducts = Math.Clamp(maxProducts, 1, 20000);
        // One round trip: the products (most ordered first), then their units.
        var sql = $@"
            SELECT DISTINCT p.Id, p.BaseUomId, p.Code, p.Name, po.OwnerSku, bc.Barcode
            INTO #prod
            {OwnerProducts};

            SELECT TOP (@top) pr.Id AS ProductId, pr.Code, pr.Name, pr.OwnerSku, pr.Barcode, pr.BaseUomId,
                   ISNULL(f.Cnt, 0) AS RecentOrders
            INTO #pick
            FROM #prod pr
            LEFT JOIN (SELECT sm.ProductId, COUNT(*) AS Cnt
                       FROM oms.ChannelOrderLines l
                       JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId
                       JOIN oms.SkuMappings sm ON sm.Id = l.SkuMappingId
                       WHERE o.OwnerId = @ownerId AND o.OrderedAt >= DATEADD(DAY, -90, SYSUTCDATETIME())
                         AND sm.ProductId IS NOT NULL
                       GROUP BY sm.ProductId) f ON f.ProductId = pr.Id
            ORDER BY ISNULL(f.Cnt, 0) DESC, pr.Code;

            SELECT * FROM #pick ORDER BY RecentOrders DESC, Code;
            SELECT COUNT(*) FROM #prod;

            WITH prod AS (SELECT ProductId AS Id, BaseUomId FROM #pick)" + UomsFromProd + @"
            ORDER BY ProductId, IsBase DESC, Factor;

            DROP TABLE #pick; DROP TABLE #prod;";
        var opened = _db.State != ConnectionState.Open;
        if (opened) _db.Open();
        try
        {
            using var grid = await _db.QueryMultipleAsync(new CommandDefinition(sql, new { ownerId, top = maxProducts }, cancellationToken: ct));
            var products = (await grid.ReadAsync<OwnerCatalogProduct>()).AsList();
            var total = await grid.ReadSingleAsync<int>();
            var uoms = (await grid.ReadAsync<ProductUomOption>()).AsList();
            return new OwnerCatalog(products, uoms, total <= products.Count);
        }
        finally
        {
            if (opened) _db.Close();
        }
    }

    public Task<OwnerProductHit?> FindOwnerProductAsync(Guid ownerId, string codeOrSku, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<OwnerProductHit?>(new CommandDefinition(
            $@"SELECT TOP (1) {HitColumns}
               {OwnerProducts}
                 AND (p.Code = @code OR po.OwnerSku = @code
                      OR EXISTS (SELECT 1 FROM master.ProductBarcodes b2
                                 WHERE b2.ProductId = p.Id AND b2.IsActive = 1 AND b2.Barcode = @code))
               ORDER BY CASE WHEN p.Code = @code THEN 0 WHEN po.OwnerSku = @code THEN 1 ELSE 2 END",
            new { ownerId, code = codeOrSku.Trim() }, cancellationToken: ct));

    internal static string EscapeLike(string s) =>
        s.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");
}
