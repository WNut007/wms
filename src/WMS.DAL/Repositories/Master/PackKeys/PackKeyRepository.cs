using System.Data;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Master.PackKeys;

// Pack Keys + product barcodes (migration 040).
// Index use: list search on UX_PackKeys_Code / IX_PackKeys_Owner; level reads on
// UX_PackKeyLevels_Key_Level; SKU counts on IX_Products_PackKey; barcodes on
// IX_ProductBarcodes_Product / IX_ProductBarcodes_Barcode.
internal sealed class PackKeyRepository : IPackKeyRepository
{
    private const string LevelSummarySql = @"
        (SELECT STRING_AGG(CONCAT(u.Code, ' ', FORMAT(l.QtyPerBase, '0.####')), ' · ') WITHIN GROUP (ORDER BY l.LevelNo)
         FROM master.PackKeyLevels l JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
         WHERE l.PackKeyId = k.Id AND l.IsActive = 1)";

    private readonly IDbConnection _db;
    public PackKeyRepository(IDbConnection db) => _db = db;

    public async Task<PagedResult<PackKeyListRow>> GetPagedAsync(PackKeyFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var where = @"
            WHERE (@search IS NULL OR k.Code LIKE @like OR k.Name LIKE @like)
              AND (@status IS NULL OR k.Status = @status)
              AND (@sharedOnly = 0 OR k.OwnerId IS NULL)
              AND (@ownerId IS NULL OR k.OwnerId = @ownerId OR k.OwnerId IS NULL)";
        var args = new
        {
            search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim(),
            like = $"%{f.Search?.Trim()}%",
            status = string.IsNullOrWhiteSpace(f.Status) ? null : f.Status,
            sharedOnly = f.SharedOnly,
            ownerId = f.OwnerId,
            skip = (page - 1) * size,
            take = size,
        };
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) FROM master.PackKeys k {where};
            SELECT k.Id, k.Code, k.Name, k.OwnerId, o.Code AS OwnerCode, o.Name AS OwnerName,
                   bu.Code AS BaseUomCode, k.Status,
                   (SELECT COUNT(*) FROM master.PackKeyLevels l WHERE l.PackKeyId = k.Id AND l.IsActive = 1) AS LevelCount,
                   {LevelSummarySql} AS LevelSummary,
                   (SELECT COUNT(*) FROM master.Products p WHERE p.PackKeyId = k.Id) AS SkuCount,
                   COALESCE(k.UpdatedAt, k.CreatedAt) AS UpdatedAt
            FROM master.PackKeys k
            JOIN master.UnitsOfMeasure bu ON bu.Id = k.BaseUomId
            LEFT JOIN master.Owners o ON o.Id = k.OwnerId
            {where}
            ORDER BY k.Code
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<PackKeyListRow>()).ToList();
        return new PagedResult<PackKeyListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size,
            TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<PackKeyDetail?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT k.Id, k.Code, k.Name, k.OwnerId, k.BaseUomId, k.Status, k.Notes, k.CreatedAt, k.UpdatedAt,
                   (SELECT COUNT(*) FROM master.Products p WHERE p.PackKeyId = k.Id) AS SkuCount
            FROM master.PackKeys k WHERE k.Id = @id;
            SELECT l.Id, l.LevelNo, l.LevelType, l.UomId, u.Code AS UomCode, l.QtyPerBase, l.Label,
                   l.LengthCm, l.WidthCm, l.HeightCm, l.WeightKg, l.Ti, l.Hi,
                   l.UseReceive, l.UsePick, l.UsePack, l.IsActive
            FROM master.PackKeyLevels l JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
            WHERE l.PackKeyId = @id ORDER BY l.LevelNo;", new { id }, cancellationToken: ct));
        var header = await multi.ReadSingleOrDefaultAsync<PackKeyHeader>();
        if (header is null) return null;
        return new PackKeyDetail(header, (await multi.ReadAsync<PackKeyLevelRow>()).ToList());
    }

    public async Task<IReadOnlyList<PackKeyPickItem>> GetPickerAsync(Guid? ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PackKeyPickItem>(new CommandDefinition($@"
            SELECT k.Id, k.Code, k.Name, k.OwnerId, k.BaseUomId, {LevelSummarySql} AS LevelSummary
            FROM master.PackKeys k
            WHERE k.Status = 'Active' AND (k.OwnerId IS NULL OR k.OwnerId = @ownerId)
            ORDER BY CASE WHEN k.OwnerId IS NULL THEN 1 ELSE 0 END, k.Code;",
            new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<Guid> SaveAsync(PackKeySave save, Guid? userId, CancellationToken ct = default)
    {
        Validate(save);
        var levels = save.Levels.OrderBy(l => l.LevelNo).ToList();
        var baseUom = levels[0].UomId;
        var id = save.Id ?? Guid.NewGuid();

        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        if (save.Id is { } existingId)
        {
            var current = await GetByIdAsync(existingId, ct)
                ?? throw new InvalidOperationException("ไม่พบ Pack Key");
            if (save.OwnerId is { } newOwner && newOwner != current.Header.OwnerId)
            {
                var others = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM master.Products WHERE PackKeyId = @id AND OwnerId <> @newOwner;",
                    new { id = existingId, newOwner }, cancellationToken: ct));
                if (others > 0)
                    throw new InvalidOperationException($"มี SKU ของเจ้าของสินค้าอื่นใช้ Pack Key นี้อยู่ {others} รายการ ผูกกับเจ้าเดียวไม่ได้");
            }
            if (current.Header.BaseUomId != baseUom && current.Header.SkuCount > 0)
                throw new InvalidOperationException(
                    "หน่วยฐาน (ระดับ 1) เปลี่ยนไม่ได้ เพราะมี SKU ใช้ Pack Key นี้อยู่ — สต็อกเก็บเป็นหน่วยฐาน");

            // A unit whose factor changes or that disappears must not be in use by open documents.
            var changed = current.Levels
                .Where(o => o.LevelNo != 1)
                .Where(o => !levels.Any(n => n.UomId == o.UomId && n.QtyPerBase == o.QtyPerBase))
                .Select(o => o.UomId).Distinct().ToList();
            if (changed.Count > 0)
            {
                var used = await _db.QueryAsync<string>(new CommandDefinition(@"
                    WITH prod AS (SELECT Id FROM master.Products WHERE PackKeyId = @id)
                    SELECT DISTINCT TOP (5) CONCAT(u.Code, N' ใน ', x.Doc) FROM (
                        SELECT pl.UomId, N'PO ' + po.PoNumber AS Doc FROM inbound.PurchaseOrderLines pl
                        JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId
                        WHERE pl.ProductId IN (SELECT Id FROM prod) AND pl.UomId IN @changed
                          AND po.Status IN ('Open', 'Receiving') AND pl.Status IN ('Open', 'PartiallyReceived')
                        UNION ALL
                        SELECT tl.UomId, N'โอนย้าย ' + t.TransferNumber FROM inventory.TransferOrderLines tl
                        JOIN inventory.TransferOrders t ON t.Id = tl.TransferId
                        WHERE tl.ProductId IN (SELECT Id FROM prod) AND tl.UomId IN @changed
                          AND t.Status IN ('Draft', 'Submitted', 'Approved', 'InTransit')
                        UNION ALL
                        SELECT fl.UomId, N'ออเดอร์ ' + fo.FulfillmentNumber FROM oms.FulfillmentOrderLines fl
                        JOIN oms.FulfillmentOrders fo ON fo.Id = fl.FulfillmentOrderId
                        WHERE fl.ProductId IN (SELECT Id FROM prod) AND fl.UomId IN @changed
                          AND fo.Status NOT IN ('Cancelled', 'Shipped', 'Delivered', 'Returned')
                    ) x JOIN master.UnitsOfMeasure u ON u.Id = x.UomId;",
                    new { id = existingId, changed }, cancellationToken: ct));
                var list = used.ToList();
                if (list.Count > 0)
                    throw new InvalidOperationException(
                        "แก้จำนวนต่อหน่วยหรือลบหน่วยนี้ไม่ได้ ยังมีเอกสารค้างใช้อยู่: " + string.Join(", ", list));
            }

            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE master.PackKeys SET Code = @Code, Name = @Name, OwnerId = @OwnerId, BaseUomId = @baseUom,
                       Status = @Status, Notes = @Notes, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE Id = @id;
                DELETE master.PackKeyLevels WHERE PackKeyId = @id;",
                new { id, save.Code, save.Name, save.OwnerId, baseUom, save.Status, save.Notes, userId },
                cancellationToken: ct));
        }
        else
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM master.PackKeys WHERE Code = @Code;", new { save.Code }, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"รหัส Pack Key {save.Code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT master.PackKeys (Id, Code, Name, OwnerId, BaseUomId, Status, Notes, CreatedBy)
                VALUES (@id, @Code, @Name, @OwnerId, @baseUom, @Status, @Notes, @userId);",
                new { id, save.Code, save.Name, save.OwnerId, baseUom, save.Status, save.Notes, userId },
                cancellationToken: ct));
        }

        foreach (var l in levels)
        {
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, Label,
                    LengthCm, WidthCm, HeightCm, WeightKg, Ti, Hi, UseReceive, UsePick, UsePack, IsActive, CreatedBy)
                VALUES (@id, @LevelNo, @LevelType, @UomId, @QtyPerBase, @Label,
                    @LengthCm, @WidthCm, @HeightCm, @WeightKg, @Ti, @Hi, @UseReceive, @UsePick, @UsePack, @IsActive, @userId);",
                new
                {
                    id, l.LevelNo, l.LevelType, l.UomId,
                    QtyPerBase = l.LevelNo == 1 ? 1m : l.QtyPerBase,
                    l.Label, l.LengthCm, l.WidthCm, l.HeightCm, l.WeightKg, l.Ti, l.Hi,
                    l.UseReceive, l.UsePick, l.UsePack, IsActive = l.LevelNo == 1 || l.IsActive, userId,
                }, cancellationToken: ct));
        }

        // Products on this key keep BaseUomId in step with the key's base unit.
        await _db.ExecuteAsync(new CommandDefinition(
            "UPDATE master.Products SET BaseUomId = @baseUom WHERE PackKeyId = @id AND BaseUomId <> @baseUom;",
            new { id, baseUom }, cancellationToken: ct));

        scope.Complete();
        return id;
    }

    private static void Validate(PackKeySave s)
    {
        if (string.IsNullOrWhiteSpace(s.Code)) throw new ArgumentException("ใส่รหัส Pack Key");
        if (string.IsNullOrWhiteSpace(s.Name)) throw new ArgumentException("ใส่ชื่อ Pack Key");
        if (s.Levels.Count == 0) throw new ArgumentException("ต้องมีอย่างน้อยระดับหน่วยฐาน");
        var levels = s.Levels.OrderBy(l => l.LevelNo).ToList();
        if (levels[0].LevelNo != 1) throw new ArgumentException("ต้องมีระดับ 1 (หน่วยฐาน)");
        if (levels.Select(l => l.LevelNo).Distinct().Count() != levels.Count)
            throw new ArgumentException("เลขระดับซ้ำกัน");
        if (levels.Select(l => l.UomId).Distinct().Count() != levels.Count)
            throw new ArgumentException("หน่วยเดียวกันใส่ได้ครั้งเดียวใน Pack Key");
        foreach (var l in levels.Skip(1))
            if (l.QtyPerBase <= 0) throw new ArgumentException($"ระดับ {l.LevelNo}: จำนวนต่อหน่วยฐานต้องมากกว่า 0");
    }

    public async Task<IReadOnlyList<ProductUnitRow>> GetProductUnitsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        if (productIds.Count == 0) return Array.Empty<ProductUnitRow>();
        return (await _db.QueryAsync<ProductUnitRow>(new CommandDefinition(@"
            SELECT p.Id AS ProductId, l.UomId, u.Code AS UomCode, l.Label, l.QtyPerBase,
                   CAST(CASE WHEN l.UomId = p.BaseUomId THEN 1 ELSE 0 END AS BIT) AS IsBase,
                   l.UseReceive, l.UsePick
            FROM master.Products p
            JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND (l.IsActive = 1 OR l.UomId = p.BaseUomId)
            JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
            WHERE p.Id IN @productIds
            ORDER BY p.Id, l.LevelNo;", new { productIds }, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<ProductBarcodeRow>> GetBarcodesAsync(Guid productId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ProductBarcodeRow>(new CommandDefinition(@"
            SELECT Id, ProductId, Barcode, BarcodeType, IsPrimary, IsActive, Note
            FROM master.ProductBarcodes WHERE ProductId = @productId
            ORDER BY IsPrimary DESC, CreatedAt;", new { productId }, cancellationToken: ct))).AsList();

    public async Task ReplaceBarcodesAsync(Guid productId, IReadOnlyList<ProductBarcodeRow> barcodes, Guid? userId, CancellationToken ct = default)
    {
        var clean = barcodes
            .Where(b => !string.IsNullOrWhiteSpace(b.Barcode))
            .Select(b => { b.Barcode = b.Barcode.Trim(); return b; })
            .ToList();
        if (clean.Select(b => b.Barcode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != clean.Count)
            throw new InvalidOperationException("บาร์โค้ดซ้ำกันในรายการ");
        if (clean.Count(b => b.IsPrimary) > 1)
            throw new InvalidOperationException("ตั้งบาร์โค้ดหลักได้แค่ 1 ตัว");
        if (clean.Count > 0 && !clean.Any(b => b.IsPrimary && b.IsActive))
        {
            // no primary chosen: the first active non-customer code becomes primary
            var pick = clean.FirstOrDefault(b => b.IsActive && b.BarcodeType != "Customer")
                       ?? clean.FirstOrDefault(b => b.IsActive);
            if (pick is not null) pick.IsPrimary = true;
        }

        var codes = clean.Select(b => b.Barcode).ToList();
        if (codes.Count > 0)
        {
            var clash = await _db.QueryFirstOrDefaultAsync<string>(new CommandDefinition(@"
                SELECT TOP (1) CONCAT(b.Barcode, N' ใช้อยู่กับ SKU ', p.Code)
                FROM master.ProductBarcodes b JOIN master.Products p ON p.Id = b.ProductId
                WHERE b.Barcode IN @codes AND b.ProductId <> @productId;",
                new { codes, productId }, cancellationToken: ct));
            if (clash is not null) throw new InvalidOperationException("บาร์โค้ดซ้ำ: " + clash);
        }

        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);
        var keep = clean.Where(b => b.Id != Guid.Empty).Select(b => b.Id).ToList();
        await _db.ExecuteAsync(new CommandDefinition(@"
            DELETE master.ProductBarcodes WHERE ProductId = @productId AND Id NOT IN @keep;
            UPDATE master.ProductBarcodes SET IsPrimary = 0 WHERE ProductId = @productId AND IsPrimary = 1;",
            new { productId, keep = keep.Count == 0 ? new List<Guid> { Guid.Empty } : keep }, cancellationToken: ct));
        foreach (var b in clean.OrderBy(b => b.IsPrimary))   // primary last: the filtered unique index sees one at a time
        {
            try
            {
                await _db.ExecuteAsync(new CommandDefinition(@"
                    IF EXISTS (SELECT 1 FROM master.ProductBarcodes WHERE Id = @Id AND ProductId = @productId)
                        UPDATE master.ProductBarcodes SET Barcode = @Barcode, BarcodeType = @BarcodeType, IsPrimary = @IsPrimary,
                               IsActive = @IsActive, Note = @Note, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                        WHERE Id = @Id;
                    ELSE
                        INSERT master.ProductBarcodes (ProductId, Barcode, BarcodeType, IsPrimary, IsActive, Note, CreatedAt, CreatedBy)
                        VALUES (@productId, @Barcode, @BarcodeType, @IsPrimary, @IsActive, @Note, SYSUTCDATETIME(), @userId);",
                    new { b.Id, productId, b.Barcode, b.BarcodeType, b.IsPrimary, b.IsActive, b.Note, userId },
                    cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601)
            {
                throw new InvalidOperationException($"บาร์โค้ดซ้ำ: {b.Barcode}");
            }
        }
        scope.Complete();
    }
}

public sealed class PackKeyRepositoryFactory : IPackKeyRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public PackKeyRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IPackKeyRepository For(Guid tenantId) => new PackKeyRepository(_connections.CreateConnection(tenantId));
}
