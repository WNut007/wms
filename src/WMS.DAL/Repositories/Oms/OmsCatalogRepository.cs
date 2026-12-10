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

    // Base UOM first, then every active conversion into the base UOM. Only when
    // the product is one of the Owner's (active ProductOwners link).
    public async Task<IReadOnlyList<ProductUomOption>> GetProductUomsAsync(
        Guid ownerId, Guid productId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ProductUomOption>(new CommandDefinition(
            @"WITH prod AS (
                  SELECT p.Id, p.BaseUomId
                  FROM master.Products p
                  WHERE p.Id = @productId AND p.Status = 'Active'
                    AND EXISTS (SELECT 1 FROM master.ProductOwners po
                                WHERE po.ProductId = p.Id AND po.OwnerId = @ownerId AND po.IsActive = 1))
              SELECT u.Id AS UomId, u.Code, u.Name, CAST(1 AS DECIMAL(18,6)) AS Factor, CAST(1 AS BIT) AS IsBase, pr.BasePrice AS Price
              FROM prod
              JOIN master.UnitsOfMeasure u ON u.Id = prod.BaseUomId
              LEFT JOIN oms.OwnerProductPrices pr ON pr.OwnerId = @ownerId AND pr.ProductId = prod.Id AND pr.UomId = u.Id
              UNION ALL
              SELECT u.Id, u.Code, u.Name, CAST(uc.Factor AS DECIMAL(18,6)), CAST(0 AS BIT), pr.BasePrice
              FROM prod
              JOIN master.UomConversions uc ON uc.ProductId = prod.Id AND uc.IsActive = 1
                                            AND uc.ToUomId = prod.BaseUomId AND uc.FromUomId <> prod.BaseUomId
              JOIN master.UnitsOfMeasure u ON u.Id = uc.FromUomId AND u.IsActive = 1
              LEFT JOIN oms.OwnerProductPrices pr ON pr.OwnerId = @ownerId AND pr.ProductId = prod.Id AND pr.UomId = u.Id
              ORDER BY IsBase DESC, Factor",
            new { ownerId, productId }, cancellationToken: ct))).AsList();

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
