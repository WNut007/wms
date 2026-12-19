using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Master.Skus;

// BOM of a kit SKU. Used by SkuRepository on the same connection so the product row and its BOM save in one
// transaction. Index use: active BOM -> UX_ProductBoms_Active; versions -> UX_ProductBoms_Kit_Version;
// lines -> UX_ProductBomLines_Bom_Line; where-used -> IX_ProductBomLines_Component; available per part ->
// IX_Stock_Product (QuantityOnHand, QuantityAllocated included); component search -> IX_Products_Owner.
internal sealed class BomRepository
{
    private static readonly string[] InboundModes = { "Partial", "WholeKit" };
    private static readonly string[] PriceSplits = { "ByCost", "ByPrice", "Equal", "Manual" };
    private static readonly string[] OutputLotRules = { "NewLot", "MainComponent", "Manual" };
    private static readonly string[] ExpiryRules = { "MinComponent", "ShelfLife", "Manual" };
    private static readonly string[] Shortages = { "None", "AutoWorkOrder", "ShipComponents" };

    private const string Avail = @"(SELECT COALESCE(SUM(s.QuantityOnHand - s.QuantityAllocated), 0) FROM inventory.Stock s WHERE s.ProductId = {0})";

    private readonly IDbConnection _db;
    public BomRepository(IDbConnection db) => _db = db;

    public async Task<SkuBom?> GetActiveAsync(Guid kitId, CancellationToken ct)
    {
        var bom = await _db.QueryFirstOrDefaultAsync<SkuBom>(new CommandDefinition(@"
            SELECT Id, VersionNo, Status, EffectiveFrom, AllowPartialKit, InboundMode, PriceSplit, SameLotPerComponent,
                   OutputLotRule, ExpiryRule, OnShortage, Notes
            FROM master.ProductBoms WHERE KitProductId = @kitId AND Status = 'Active';", new { kitId }, cancellationToken: ct));
        if (bom is null) return null;
        bom.Lines = await GetLinesAsync(bom.Id!.Value, ct);
        return bom;
    }

    public async Task<List<SkuBomLine>> GetLinesAsync(Guid bomId, CancellationToken ct)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT l.Id, l.LineNumber, l.ComponentProductId, l.QtyBase, l.EntryUomId, l.EntryQty, l.IsGift, l.IsPackaging, l.ScrapPct,
                   l.PricePct, l.Notes, p.Code, p.Name, k.Code AS PackKeyCode, p.BaseUomId, u.Code AS BaseUomCode, p.TrackingMethod,
                   p.KitType, p.CostPrice, p.SellPrice, {string.Format(Avail, "l.ComponentProductId")} AS Available
            FROM master.ProductBomLines l
            JOIN master.Products p ON p.Id = l.ComponentProductId
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId
            WHERE l.BomId = @bomId ORDER BY l.LineNumber;
            SELECT x.BomLineId, x.SubstituteProductId, x.Priority, x.QtyBase, p.Code, p.Name, u.Code AS BaseUomCode,
                   {string.Format(Avail, "x.SubstituteProductId")} AS Available
            FROM master.ProductBomLines l
            JOIN master.ProductBomSubstitutes x ON x.BomLineId = l.Id
            JOIN master.Products p ON p.Id = x.SubstituteProductId
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            WHERE l.BomId = @bomId ORDER BY x.BomLineId, x.Priority;", new { bomId }, cancellationToken: ct));
        var lines = (await multi.ReadAsync<SkuBomLine>()).AsList();
        var subs = (await multi.ReadAsync<SkuBomSubstitute>()).ToLookup(x => x.BomLineId);
        foreach (var l in lines) l.Substitutes = subs[l.Id].ToList();
        return lines;
    }

    public async Task<IReadOnlyList<BomVersionRow>> GetVersionsAsync(Guid kitId, CancellationToken ct) =>
        (await _db.QueryAsync<BomVersionRow>(new CommandDefinition(@"
            SELECT b.Id, b.VersionNo, b.Status, b.EffectiveFrom, b.CreatedAt,
                   (SELECT COUNT(*) FROM master.ProductBomLines l WHERE l.BomId = b.Id) AS LineCount
            FROM master.ProductBoms b WHERE b.KitProductId = @kitId ORDER BY b.VersionNo DESC;", new { kitId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<BomWhereUsedRow>> GetWhereUsedAsync(Guid productId, CancellationToken ct) =>
        (await _db.QueryAsync<BomWhereUsedRow>(new CommandDefinition(@"
            SELECT p.Id AS KitProductId, p.Code, p.Name, p.KitType, b.VersionNo, l.QtyBase, l.IsGift
            FROM master.ProductBomLines l
            JOIN master.ProductBoms b ON b.Id = l.BomId AND b.Status = 'Active'
            JOIN master.Products p ON p.Id = l.KitProductId
            WHERE l.ComponentProductId = @productId
            UNION ALL
            SELECT p.Id, p.Code, p.Name, p.KitType, b.VersionNo, x.QtyBase, CAST(0 AS BIT)
            FROM master.ProductBomSubstitutes x
            JOIN master.ProductBomLines l ON l.Id = x.BomLineId
            JOIN master.ProductBoms b ON b.Id = l.BomId AND b.Status = 'Active'
            JOIN master.Products p ON p.Id = x.KitProductId
            WHERE x.SubstituteProductId = @productId
            ORDER BY 2;", new { productId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<BomComponentHit>> FindComponentsAsync(Guid ownerId, Guid? excludeId, string? search, int take, CancellationToken ct)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var args = new DynamicParameters();
        args.Add("take", Math.Clamp(take, 1, 200));
        args.Add("ownerId", ownerId);
        args.Add("ex", excludeId);
        var w = "p.OwnerId = @ownerId AND p.Status = 'Active'" + (excludeId is null ? "" : " AND p.Id <> @ex");
        var order = "p.Code";
        if (s is not null)
        {
            args.Add("s", s, DbType.AnsiString, size: 100);
            args.Add("likeA", $"%{s}%", DbType.AnsiString, size: 200);
            args.Add("like", $"%{s}%");
            w += @" AND (p.Code LIKE @likeA OR p.Name LIKE @like OR p.NameEn LIKE @like
                         OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s))";
            order = "CASE WHEN p.Code = @s OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s) THEN 0 ELSE 1 END, p.Code";
        }
        else args.Add("s", null, DbType.AnsiString, size: 100);
        return (await _db.QueryAsync<BomComponentHit>(new CommandDefinition($@"
            SELECT TOP (@take) p.Id AS ProductId, p.Code, p.Name, k.Code AS PackKeyCode, p.BaseUomId, u.Code AS BaseUomCode,
                   p.TrackingMethod, p.KitType, p.CostPrice, p.SellPrice,
                   (SELECT TOP 1 b.Barcode FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s) AS MatchedBarcode,
                   (SELECT TOP 1 b.Barcode FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.IsActive = 1 ORDER BY b.IsPrimary DESC, b.Barcode) AS Barcode,
                   {string.Format(Avail, "p.Id")} AS Available
            FROM master.Products p
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId
            WHERE {w}
            ORDER BY {order};", args, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<BomUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return Array.Empty<BomUnit>();
        return (await _db.QueryAsync<BomUnit>(new CommandDefinition(@"
            SELECT p.Id AS ProductId, lv.UomId, u.Code, lv.QtyPerBase, lv.LevelNo, lv.LevelType, lv.UseReceive, lv.UsePick
            FROM master.Products p
            JOIN master.PackKeyLevels lv ON lv.PackKeyId = p.PackKeyId AND lv.IsActive = 1
            JOIN master.UnitsOfMeasure u ON u.Id = lv.UomId
            WHERE p.Id IN @ids ORDER BY p.Id, lv.LevelNo", new { ids }, cancellationToken: ct))).AsList();
    }

    // Runs inside the caller's transaction, after the product row is written (KitType already set).
    // KitType None -> the active BOM (if any) is retired so nothing explodes it any more.
    // Otherwise: no active BOM -> insert next version; newVersion -> retire active + insert next; else update in place.
    public async Task SaveAsync(Guid kitId, Guid ownerId, string kitType, SkuBom? bom, bool newVersion, Guid? userId, CancellationToken ct)
    {
        var active = await _db.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT Id FROM master.ProductBoms WHERE KitProductId = @kitId AND Status = 'Active';", new { kitId }, cancellationToken: ct));
        if (kitType == KitTypes.None)
        {
            if (active is not null)
                await _db.ExecuteAsync(new CommandDefinition(@"
                    UPDATE master.ProductBoms SET Status = 'Retired', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @id;",
                    new { id = active, userId }, cancellationToken: ct));
            return;
        }

        bom ??= new SkuBom();
        await ValidateAsync(kitId, ownerId, kitType, bom, ct);

        Guid bomId;
        if (active is { } cur && !newVersion)
        {
            bomId = cur;
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE master.ProductBoms SET OwnerId = @ownerId, AllowPartialKit = @AllowPartialKit, InboundMode = @InboundMode,
                       PriceSplit = @PriceSplit, SameLotPerComponent = @SameLotPerComponent, OutputLotRule = @OutputLotRule,
                       ExpiryRule = @ExpiryRule, OnShortage = @OnShortage, Notes = @Notes, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE Id = @bomId;", Args(bom, bomId, kitId, ownerId, userId), cancellationToken: ct));
        }
        else
        {
            if (active is not null)
                await _db.ExecuteAsync(new CommandDefinition(@"
                    UPDATE master.ProductBoms SET Status = 'Retired', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @id;",
                    new { id = active, userId }, cancellationToken: ct));
            bomId = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT master.ProductBoms (Id, OwnerId, KitProductId, VersionNo, Status, AllowPartialKit, InboundMode, PriceSplit,
                       SameLotPerComponent, OutputLotRule, ExpiryRule, OnShortage, EffectiveFrom, Notes, CreatedAt, CreatedBy)
                VALUES (@bomId, @ownerId, @kitId,
                       (SELECT COALESCE(MAX(VersionNo), 0) + 1 FROM master.ProductBoms WITH (UPDLOCK, HOLDLOCK) WHERE KitProductId = @kitId),
                       'Active', @AllowPartialKit, @InboundMode, @PriceSplit, @SameLotPerComponent, @OutputLotRule, @ExpiryRule, @OnShortage,
                       SYSUTCDATETIME(), @Notes, SYSUTCDATETIME(), @userId);", Args(bom, bomId, kitId, ownerId, userId), cancellationToken: ct));
        }

        await ReplaceLinesAsync(bomId, kitId, bom.Lines, userId, ct);
    }

    private static object Args(SkuBom b, Guid bomId, Guid kitId, Guid ownerId, Guid? userId) => new
    {
        bomId, kitId, ownerId, userId, b.AllowPartialKit, b.InboundMode, b.PriceSplit, b.SameLotPerComponent,
        b.OutputLotRule, b.ExpiryRule, b.OnShortage, Notes = string.IsNullOrWhiteSpace(b.Notes) ? null : b.Notes.Trim(),
    };

    // Lines are replaced (delete + insert, substitutes cascade); the audit trail records both sides under the SKU.
    // Unchanged lines keep their Id so a re-save without edits writes nothing.
    private async Task ReplaceLinesAsync(Guid bomId, Guid kitId, List<SkuBomLine> lines, Guid? userId, CancellationToken ct)
    {
        var old = (await _db.QueryAsync<SkuBomLine>(new CommandDefinition(@"
            SELECT Id, LineNumber, ComponentProductId, QtyBase, EntryUomId, EntryQty, IsGift, IsPackaging, ScrapPct, PricePct, Notes
            FROM master.ProductBomLines WHERE BomId = @bomId;", new { bomId }, cancellationToken: ct))).ToDictionary(l => l.Id!.Value);
        var oldSubs = (await _db.QueryAsync<SkuBomSubstitute>(new CommandDefinition(@"
            SELECT x.BomLineId, x.SubstituteProductId, x.Priority, x.QtyBase FROM master.ProductBomSubstitutes x
            JOIN master.ProductBomLines l ON l.Id = x.BomLineId WHERE l.BomId = @bomId;", new { bomId }, cancellationToken: ct)))
            .ToLookup(x => x.BomLineId!.Value);

        var keep = new HashSet<Guid>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            l.LineNumber = i + 1;
            if (l.Id is { } lid && old.TryGetValue(lid, out var o))
            {
                keep.Add(lid);
                if (o.LineNumber != l.LineNumber || o.ComponentProductId != l.ComponentProductId || o.QtyBase != l.QtyBase
                    || o.EntryUomId != l.EntryUomId || o.EntryQty != l.EntryQty || o.IsGift != l.IsGift || o.IsPackaging != l.IsPackaging
                    || o.ScrapPct != l.ScrapPct || o.PricePct != l.PricePct || o.Notes != Blank(l.Notes))
                    await _db.ExecuteAsync(new CommandDefinition(@"
                        UPDATE master.ProductBomLines SET LineNumber = -LineNumber WHERE Id = @id;", new { id = lid }, cancellationToken: ct));
            }
        }
        // drop removed lines, park kept ones at negative numbers so re-numbering never collides with the unique index
        await _db.ExecuteAsync(new CommandDefinition(@"
            DELETE master.ProductBomLines WHERE BomId = @bomId AND Id NOT IN @keep;",
            new { bomId, keep = keep.Count == 0 ? new[] { Guid.Empty } : keep.ToArray() }, cancellationToken: ct));

        foreach (var l in lines)
        {
            var args = new
            {
                id = l.Id is { } x && keep.Contains(x) ? x : Guid.NewGuid(), bomId, kitId, l.LineNumber, l.ComponentProductId, l.QtyBase,
                EntryUomId = l.EntryUomId == Guid.Empty ? null : l.EntryUomId, l.EntryQty, l.IsGift, l.IsPackaging, l.ScrapPct, l.PricePct,
                Notes = Blank(l.Notes), userId,
            };
            if (l.Id is { } kid && keep.Contains(kid))
            {
                var o = old[kid];
                if (o.LineNumber != l.LineNumber || o.ComponentProductId != l.ComponentProductId || o.QtyBase != l.QtyBase
                    || o.EntryUomId != args.EntryUomId || o.EntryQty != l.EntryQty || o.IsGift != l.IsGift || o.IsPackaging != l.IsPackaging
                    || o.ScrapPct != l.ScrapPct || o.PricePct != l.PricePct || o.Notes != args.Notes)
                    await _db.ExecuteAsync(new CommandDefinition(@"
                        UPDATE master.ProductBomLines SET LineNumber = @LineNumber, ComponentProductId = @ComponentProductId, QtyBase = @QtyBase,
                               EntryUomId = @EntryUomId, EntryQty = @EntryQty, IsGift = @IsGift, IsPackaging = @IsPackaging,
                               ScrapPct = @ScrapPct, PricePct = @PricePct, Notes = @Notes, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                        WHERE Id = @id;", args, cancellationToken: ct));
            }
            else
            {
                l.Id = args.id;
                await _db.ExecuteAsync(new CommandDefinition(@"
                    INSERT master.ProductBomLines (Id, BomId, KitProductId, LineNumber, ComponentProductId, QtyBase, EntryUomId, EntryQty,
                           IsGift, IsPackaging, ScrapPct, PricePct, Notes, CreatedAt, CreatedBy)
                    VALUES (@id, @bomId, @kitId, @LineNumber, @ComponentProductId, @QtyBase, @EntryUomId, @EntryQty,
                           @IsGift, @IsPackaging, @ScrapPct, @PricePct, @Notes, SYSUTCDATETIME(), @userId);", args, cancellationToken: ct));
            }

            // substitutes: rewrite only when they changed
            var want = (l.Substitutes ?? new()).Select((s, i) => (s.SubstituteProductId, Priority: (byte)(i + 1), s.QtyBase)).ToList();
            var had = l.Id is { } hid ? oldSubs[hid].OrderBy(s => s.Priority).Select(s => (s.SubstituteProductId, s.Priority, s.QtyBase)).ToList() : new();
            if (want.SequenceEqual(had)) continue;
            await _db.ExecuteAsync(new CommandDefinition("DELETE master.ProductBomSubstitutes WHERE BomLineId = @id;", new { id = l.Id }, cancellationToken: ct));
            foreach (var s in want)
                await _db.ExecuteAsync(new CommandDefinition(@"
                    INSERT master.ProductBomSubstitutes (Id, BomLineId, KitProductId, SubstituteProductId, Priority, QtyBase, CreatedAt, CreatedBy)
                    VALUES (NEWID(), @line, @kitId, @p, @prio, @q, SYSUTCDATETIME(), @userId);",
                    new { line = l.Id, kitId, p = s.SubstituteProductId, prio = s.Priority, q = s.QtyBase, userId }, cancellationToken: ct));
        }
    }

    private async Task ValidateAsync(Guid kitId, Guid ownerId, string kitType, SkuBom b, CancellationToken ct)
    {
        var errors = new List<string>();
        b.Lines ??= new();
        if (b.Lines.Count == 0) errors.Add("ชุดสินค้าต้องมีชิ้นส่วนอย่างน้อย 1 รายการ (แท็บชุดสินค้า)");
        if (!InboundModes.Contains(b.InboundMode)) b.InboundMode = "Partial";
        if (!PriceSplits.Contains(b.PriceSplit)) b.PriceSplit = "ByCost";
        if (!OutputLotRules.Contains(b.OutputLotRule)) b.OutputLotRule = "NewLot";
        if (!ExpiryRules.Contains(b.ExpiryRule)) b.ExpiryRule = "MinComponent";
        if (!Shortages.Contains(b.OnShortage)) b.OnShortage = "None";
        foreach (var l in b.Lines)
        {
            if (l.QtyBase <= 0) errors.Add("จำนวนต่อ 1 ชุดต้องมากกว่า 0");
            if (l.ScrapPct < 0 || l.ScrapPct > 100) errors.Add("เผื่อเสียต้องอยู่ระหว่าง 0-100%");
            if (l.PricePct is < 0 or > 100) errors.Add("สัดส่วนราคาต้องอยู่ระหว่าง 0-100%");
            if (l.ComponentProductId == kitId) errors.Add("ใส่สินค้าชุดเป็นชิ้นส่วนของตัวเองไม่ได้");
            if (kitType == KitTypes.Virtual) { l.ScrapPct = 0; }
            else { l.IsGift = false; }
            if (b.PriceSplit != "Manual" || l.IsGift) l.PricePct = null;
            l.Substitutes ??= new();
            if (l.Substitutes.Any(s => s.QtyBase <= 0)) errors.Add("จำนวนของสินค้าใช้แทนต้องมากกว่า 0");
            if (l.Substitutes.Any(s => s.SubstituteProductId == l.ComponentProductId || s.SubstituteProductId == kitId))
                errors.Add("สินค้าใช้แทนต้องไม่ใช่ชิ้นส่วนเดิมหรือตัวชุดเอง");
        }
        var dup = b.Lines.GroupBy(l => l.ComponentProductId).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) errors.Add("มีชิ้นส่วนซ้ำในรายการ รวมเป็นบรรทัดเดียว");
        if (kitType == KitTypes.Virtual && b.PriceSplit == "Manual")
        {
            var sum = b.Lines.Where(l => !l.IsGift).Sum(l => l.PricePct ?? 0);
            if (Math.Abs(sum - 100) > 0.01m) errors.Add($"สัดส่วนราคารวมต้องเท่ากับ 100% (ตอนนี้ {sum:0.##}%)");
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" · ", errors.Distinct()));

        var ids = b.Lines.Select(l => l.ComponentProductId)
            .Concat(b.Lines.SelectMany(l => l.Substitutes.Select(s => s.SubstituteProductId))).Distinct().ToArray();
        var parts = (await _db.QueryAsync<(Guid Id, string Code, Guid OwnerId, string KitType, string Status)>(new CommandDefinition(
            "SELECT Id, Code, OwnerId, KitType, Status FROM master.Products WHERE Id IN @ids;", new { ids }, cancellationToken: ct)))
            .ToDictionary(p => p.Id);
        foreach (var id in ids)
        {
            if (!parts.TryGetValue(id, out var p)) { errors.Add("ไม่พบสินค้าชิ้นส่วน"); continue; }
            if (p.OwnerId != ownerId) errors.Add($"{p.Code} เป็นของเจ้าของสินค้าอื่น ชิ้นส่วนต้องเป็นของ Storer เดียวกับชุด");
            if (kitType == KitTypes.Virtual && p.KitType == KitTypes.Virtual)
                errors.Add($"{p.Code} เป็นชุดเสมือน ใส่ชุดเสมือนซ้อนในชุดเสมือนไม่ได้ (ใช้ชุดประกอบจริงได้)");
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" · ", errors.Distinct()));

        // cycle: does any part (through active BOMs, any depth) contain this kit?
        var loop = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            WITH t AS (
                SELECT l.ComponentProductId AS Pid, CAST(1 AS INT) AS Depth, b.KitProductId AS Via
                FROM master.ProductBoms b JOIN master.ProductBomLines l ON l.BomId = b.Id
                WHERE b.Status = 'Active' AND b.KitProductId IN @ids
                UNION ALL
                SELECT l.ComponentProductId, t.Depth + 1, t.Via
                FROM t JOIN master.ProductBoms b ON b.KitProductId = t.Pid AND b.Status = 'Active'
                JOIN master.ProductBomLines l ON l.BomId = b.Id
                WHERE t.Depth < 10)
            SELECT TOP 1 p.Code FROM t JOIN master.Products p ON p.Id = t.Via WHERE t.Pid = @kitId
            OPTION (MAXRECURSION 20);", new { ids, kitId }, cancellationToken: ct));
        if (loop is not null)
            throw new InvalidOperationException($"{loop} มีชุดนี้เป็นชิ้นส่วนอยู่แล้ว ใส่ซ้อนกันเป็นวงไม่ได้");
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
