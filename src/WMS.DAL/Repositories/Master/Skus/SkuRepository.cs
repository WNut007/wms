using System.Data;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Master.PackKeys;

namespace WMS.DAL.Repositories.Master.Skus;

public interface ISkuRepository
{
    Task<PagedResult<SkuListRow>> GetPagedAsync(SkuFilter filter, CancellationToken ct = default);
    Task<SkuEdit?> GetAsync(Guid id, CancellationToken ct = default);
    // Owners, categories, lot templates for the form dropdowns.
    Task<SkuLookups> GetLookupsAsync(CancellationToken ct = default);
    // Insert or update product + product-level inventory policy + barcodes in one transaction.
    // InvalidOperationException carries a Thai message for the operator.
    Task<Guid> SaveAsync(SkuEdit sku, Guid? userId, CancellationToken ct = default);
    // BOM entry row: Storer's active SKUs (code / name / barcode), not the kit itself, with Pack Key units.
    Task<(IReadOnlyList<BomComponentHit> Rows, IReadOnlyList<BomUnit> Units)> FindComponentsAsync(
        Guid ownerId, Guid? excludeId, string? search, int take, CancellationToken ct = default);
}

public interface ISkuRepositoryFactory
{
    ISkuRepository For(Guid tenantId);
}

public sealed class SkuRepositoryFactory : ISkuRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public SkuRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ISkuRepository For(Guid tenantId) => new SkuRepository(_cf.CreateConnection(tenantId));
}

// Index use: list filter by owner -> IX_Products_Owner (covers Status, Code, Name, PackKeyId,
// BaseUomId); by status -> IX_Products_Status; code search -> IX_Products_Code; barcode
// search -> IX_ProductBarcodes_Barcode; barcode counts -> IX_ProductBarcodes_Product;
// policy row -> IX_InventoryPolicies_Product.
internal sealed class SkuRepository : ISkuRepository
{
    private static readonly string[] Trackings = { "None", "Lot", "LotAndSerial" };
    private static readonly string[] Kits = KitTypes.All;
    private static readonly string[] Statuses = { "Active", "Inactive", "Discontinued", "Draft" };

    private readonly IDbConnection _db;
    public SkuRepository(IDbConnection db) => _db = db;

    public async Task<PagedResult<SkuListRow>> GetPagedAsync(SkuFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        // Only the active filters go into the WHERE (a catch-all "(@x IS NULL OR ...)" kept one generic plan), and
        // codes/barcodes are sent as ANSI so the varchar indexes can seek (speed review 2026-12-17).
        var w = new List<string>();
        var args = new DynamicParameters();
        if (f.OwnerId is { } ownerId) { w.Add("p.OwnerId = @ownerId"); args.Add("ownerId", ownerId); }
        if (f.PackKeyId is { } packKeyId) { w.Add("p.PackKeyId = @packKeyId"); args.Add("packKeyId", packKeyId); }
        if (!string.IsNullOrWhiteSpace(f.Status)) { w.Add("p.Status = @status"); args.Add("status", f.Status, DbType.AnsiString, size: 20); }
        if (search is not null)
        {
            w.Add(@"(p.Code LIKE @likeA OR p.Name LIKE @like OR p.NameEn LIKE @like
                     OR p.Id IN (SELECT b.ProductId FROM master.ProductBarcodes b WHERE b.Barcode = @searchA))");
            args.Add("like", $"%{search}%");
            args.Add("likeA", $"%{search}%", DbType.AnsiString, size: 200);
            args.Add("searchA", search, DbType.AnsiString, size: 100);
        }
        var where = w.Count == 0 ? "" : "WHERE " + string.Join(" AND ", w);
        args.Add("skip", (page - 1) * size);
        args.Add("take", size);
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) FROM master.Products p {where};
            WITH pg AS (SELECT p.Id FROM master.Products p {where} ORDER BY p.Code OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY)
            SELECT p.Id, p.Code, p.Name, p.NameEn, p.OwnerId, o.Code AS OwnerCode, p.PackKeyId, k.Code AS PackKeyCode,
                   u.Code AS BaseUomCode, p.TrackingMethod, p.Status, p.KitType,
                   (SELECT COUNT(*) FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.IsActive = 1) AS BarcodeCount
            FROM pg
            JOIN master.Products p ON p.Id = pg.Id
            JOIN master.Owners o ON o.Id = p.OwnerId
            JOIN master.PackKeys k ON k.Id = p.PackKeyId
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            ORDER BY p.Code
            OPTION (USE HINT('DISABLE_OPTIMIZER_ROWGOAL'));", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<SkuListRow>()).AsList();
        return new PagedResult<SkuListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size,
            TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<SkuEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var sku = await _db.QueryFirstOrDefaultAsync<SkuEdit>(new CommandDefinition(@"
            SELECT p.Id, p.Code, p.Name, p.NameEn, p.OwnerId, p.CategoryId, p.Brand, p.SellPrice, p.CostPrice, p.VelocityClass,
                   p.Status, p.TrackingMethod, p.UseCatchWeight, p.ShelfLifeDays, p.PackKeyId, p.KitType,
                   (SELECT COALESCE(SUM(s.QuantityOnHand - s.QuantityAllocated), 0) FROM inventory.Stock s WHERE s.ProductId = p.Id) AS Available,
                   pol.LotAttributeTemplateId AS LotTemplateId, pol.MinRemainingShelfLifeDays,
                   pol.SerialInbound, pol.SerialOutbound, pol.SerialCheck, pol.SerialCheckLocation, pol.SerialCheckLot,
                   pol.SerialPerLevel, pol.SerialPattern, pol.SerialMinLen, pol.SerialMaxLen, pol.SerialLegacy,
                   COALESCE(p.UpdatedAt, p.CreatedAt) AS UpdatedAt,
                   COALESCE(uu.FullName, uu.Email, cu.FullName, cu.Email) AS UpdatedByName,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM inventory.Stock s WHERE s.ProductId = p.Id AND s.QuantityOnHand <> 0)
                        THEN 1 ELSE 0 END AS BIT) AS HasStock,
                   COALESCE((SELECT SUM(s.QuantityOnHand) FROM inventory.Stock s WHERE s.ProductId = p.Id), 0) AS StockQty
            FROM master.Products p
            LEFT JOIN master.InventoryPolicies pol ON pol.ProductId = p.Id AND pol.OwnerId IS NULL
            LEFT JOIN security.Users uu ON uu.Id = p.UpdatedBy
            LEFT JOIN security.Users cu ON cu.Id = p.CreatedBy
            WHERE p.Id = @id;", new { id }, cancellationToken: ct));
        if (sku is null) return null;
        sku.Barcodes = (await new PackKeyRepository(_db).GetBarcodesAsync(id, ct)).ToList();
        var bom = new BomRepository(_db);
        sku.Bom = await bom.GetActiveAsync(id, ct);
        sku.BomVersions = (await bom.GetVersionsAsync(id, ct)).ToList();
        sku.WhereUsed = (await bom.GetWhereUsedAsync(id, ct)).ToList();
        if (sku.Bom is { } b)
            sku.BomUnits = (await bom.GetUnitsAsync(b.Lines.Select(l => l.ComponentProductId)
                .Concat(b.Lines.SelectMany(l => l.Substitutes.Select(x => x.SubstituteProductId))), ct)).ToList();
        return sku;
    }

    public async Task<(IReadOnlyList<BomComponentHit> Rows, IReadOnlyList<BomUnit> Units)> FindComponentsAsync(
        Guid ownerId, Guid? excludeId, string? search, int take, CancellationToken ct = default)
    {
        var bom = new BomRepository(_db);
        var rows = await bom.FindComponentsAsync(ownerId, excludeId, search, take, ct);
        return (rows, await bom.GetUnitsAsync(rows.Select(r => r.ProductId), ct));
    }

    public async Task<SkuLookups> GetLookupsAsync(CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Code;
            SELECT Id, Code, Name FROM master.ProductCategories WHERE IsActive = 1 ORDER BY Code;
            SELECT Id, Code, Name FROM master.LotAttributeTemplates WHERE IsActive = 1 ORDER BY Code;",
            cancellationToken: ct));
        return new SkuLookups(
            (await multi.ReadAsync<SkuLookupItem>()).AsList(),
            (await multi.ReadAsync<SkuLookupItem>()).AsList(),
            (await multi.ReadAsync<SkuLookupItem>()).AsList());
    }

    public async Task<Guid> SaveAsync(SkuEdit s, Guid? userId, CancellationToken ct = default)
    {
        s.Code = (s.Code ?? "").Trim();
        s.Name = (s.Name ?? "").Trim();
        s.NameEn = Blank(s.NameEn?.Trim());
        var errors = new List<string>();
        if (s.Code.Length == 0) errors.Add("ใส่รหัส SKU");
        if (s.Code.Length > 50) errors.Add("รหัส SKU ยาวเกิน 50 ตัว");
        if (s.Name.Length == 0) errors.Add("ใส่ชื่อสินค้า (ไทย)");
        if (s.Name.Length > 200 || (s.NameEn?.Length ?? 0) > 200) errors.Add("ชื่อสินค้ายาวเกิน 200 ตัว");
        if (s.OwnerId == Guid.Empty) errors.Add("เลือกเจ้าของสินค้า (Storer)");
        if (s.CategoryId == Guid.Empty) errors.Add("เลือกหมวดสินค้า");
        if (s.PackKeyId == Guid.Empty) errors.Add("เลือก Pack Key");
        if (!Trackings.Contains(s.TrackingMethod)) errors.Add("การติดตามไม่ถูกต้อง");
        if (!Statuses.Contains(s.Status)) errors.Add("สถานะไม่ถูกต้อง");
        if (string.IsNullOrEmpty(s.KitType)) s.KitType = KitTypes.None;
        if (!Kits.Contains(s.KitType)) errors.Add("ชนิดชุดสินค้าไม่ถูกต้อง");
        if (s.SellPrice < 0 || s.CostPrice < 0) errors.Add("ราคาติดลบไม่ได้");
        if (s.ShelfLifeDays < 0 || s.MinRemainingShelfLifeDays < 0) errors.Add("จำนวนวันติดลบไม่ได้");
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" · ", errors));

        var key = await _db.QueryFirstOrDefaultAsync<(Guid? OwnerId, Guid BaseUomId, string Status)>(new CommandDefinition(
            "SELECT OwnerId, BaseUomId, Status FROM master.PackKeys WHERE Id = @id;", new { id = s.PackKeyId }, cancellationToken: ct));
        if (key == default) throw new InvalidOperationException("ไม่พบ Pack Key");
        if (key.OwnerId is { } ko && ko != s.OwnerId) throw new InvalidOperationException("Pack Key นี้เป็นของเจ้าของสินค้าอื่น");

        if (s.Id is { } existingId)
        {
            var cur = await _db.QueryFirstOrDefaultAsync<(Guid OwnerId, Guid BaseUomId)>(new CommandDefinition(
                "SELECT OwnerId, BaseUomId FROM master.Products WHERE Id = @id;", new { id = existingId }, cancellationToken: ct));
            if (cur == default) throw new InvalidOperationException("ไม่พบสินค้า");
            if (cur.OwnerId != s.OwnerId || cur.BaseUomId != key.BaseUomId)
            {
                var used = await _db.ExecuteScalarAsync<int>(new CommandDefinition(@"
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM inventory.Stock WHERE ProductId = @id AND QuantityOnHand <> 0)
                             OR EXISTS (SELECT 1 FROM outbound.SalesOrderLines WHERE ProductId = @id)
                             OR EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines WHERE ProductId = @id) THEN 1 ELSE 0 END;",
                    new { id = existingId }, cancellationToken: ct));
                if (used == 1)
                    throw new InvalidOperationException(cur.OwnerId != s.OwnerId
                        ? "สินค้านี้มีสต็อกหรือเอกสารแล้ว เปลี่ยนเจ้าของสินค้าไม่ได้"
                        : "สินค้านี้มีสต็อกหรือเอกสารแล้ว เปลี่ยนเป็น Pack Key ที่หน่วยฐานต่างกันไม่ได้");
            }
        }

        if (s.Id is { } kitId && s.KitType == KitTypes.Virtual)
        {
            var stock = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM inventory.Stock WHERE ProductId = @kitId AND QuantityOnHand <> 0) THEN 1 ELSE 0 END;",
                new { kitId }, cancellationToken: ct));
            if (stock == 1) throw new InvalidOperationException("สินค้านี้มีสต็อกของตัวเองอยู่ ตั้งเป็นชุดเสมือนไม่ได้ (ชุดเสมือนเก็บสต็อกที่ชิ้นส่วน) ใช้ชุดประกอบจริงแทน");
        }

        var id = s.Id ?? Guid.NewGuid();
        var args = new
        {
            id, s.Code, s.Name, s.NameEn, s.OwnerId, s.CategoryId, Brand = Blank(s.Brand), s.SellPrice, s.CostPrice,
            VelocityClass = Blank(s.VelocityClass), s.Status, s.TrackingMethod, s.UseCatchWeight, s.ShelfLifeDays,
            s.PackKeyId, baseUom = key.BaseUomId, userId, s.KitType,
            lot = s.LotTemplateId == Guid.Empty ? null : s.LotTemplateId, s.MinRemainingShelfLifeDays,
        };
        using (var scope = new TransactionScope(TransactionScopeOption.Required,
                   new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                   TransactionScopeAsyncFlowOption.Enabled))
        {
            try
            {
                await _db.ExecuteAsync(new CommandDefinition(s.Id is null ? @"
                    INSERT master.Products (Id, Code, Name, NameEn, CategoryId, BaseUomId, TrackingMethod, VelocityClass, UseCatchWeight,
                           Status, Brand, OwnerId, PackKeyId, SellPrice, CostPrice, Currency, ShelfLifeDays, KitType, CreatedAt, CreatedBy)
                    VALUES (@id, @Code, @Name, @NameEn, @CategoryId, @baseUom, @TrackingMethod, @VelocityClass, @UseCatchWeight,
                           @Status, @Brand, @OwnerId, @PackKeyId, @SellPrice, @CostPrice, 'THB', @ShelfLifeDays, @KitType, SYSUTCDATETIME(), @userId);" : @"
                    UPDATE master.Products SET Code = @Code, Name = @Name, NameEn = @NameEn, CategoryId = @CategoryId, BaseUomId = @baseUom,
                           TrackingMethod = @TrackingMethod, VelocityClass = @VelocityClass, UseCatchWeight = @UseCatchWeight,
                           Status = @Status, Brand = @Brand, OwnerId = @OwnerId, PackKeyId = @PackKeyId, SellPrice = @SellPrice,
                           CostPrice = @CostPrice, Currency = COALESCE(Currency, 'THB'), ShelfLifeDays = @ShelfLifeDays, KitType = @KitType,
                           UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                    WHERE Id = @id;", args, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601)
            {
                throw new InvalidOperationException($"รหัส SKU {s.Code} มีอยู่แล้ว");
            }

            // Product-level policy row: kept only while it carries a value.
            await _db.ExecuteAsync(new CommandDefinition(@"
                IF @lot IS NULL AND @MinRemainingShelfLifeDays IS NULL
                BEGIN
                    DELETE master.InventoryPolicies
                    WHERE ProductId = @id AND OwnerId IS NULL AND AllocationStrategy IS NULL
                      AND SerialInbound IS NULL AND SerialOutbound IS NULL AND SerialCheck IS NULL AND SerialCheckLocation IS NULL
                      AND SerialCheckLot IS NULL AND SerialPerLevel IS NULL AND SerialPattern IS NULL AND SerialMinLen IS NULL
                      AND SerialMaxLen IS NULL AND SerialLegacy IS NULL;
                    UPDATE master.InventoryPolicies SET LotAttributeTemplateId = NULL, MinRemainingShelfLifeDays = NULL
                    WHERE ProductId = @id AND OwnerId IS NULL;
                END
                ELSE IF EXISTS (SELECT 1 FROM master.InventoryPolicies WHERE ProductId = @id AND OwnerId IS NULL)
                    UPDATE master.InventoryPolicies SET LotAttributeTemplateId = @lot,
                           MinRemainingShelfLifeDays = @MinRemainingShelfLifeDays, IsActive = 1,
                           UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                    WHERE ProductId = @id AND OwnerId IS NULL;
                ELSE
                    INSERT master.InventoryPolicies (Id, OwnerId, ProductId, MinRemainingShelfLifeDays, LotAttributeTemplateId,
                           IsActive, CreatedAt, CreatedBy)
                    VALUES (NEWID(), NULL, @id, @MinRemainingShelfLifeDays, @lot, 1, SYSUTCDATETIME(), @userId);",
                args, cancellationToken: ct));

            await new PackKeyRepository(_db).ReplaceBarcodesAsync(id, s.Barcodes ?? new(), userId, ct);
            await new BomRepository(_db).SaveAsync(id, s.OwnerId, s.KitType, s.Bom, s.NewBomVersion, userId, ct);
            scope.Complete();
        }
        return id;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
