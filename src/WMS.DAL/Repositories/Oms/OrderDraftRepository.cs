using System.Data;
using System.Text.Json;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Order drafts (order entry grid) and the Owner's delivery points. Every call filters by OwnerId;
// line calls check the draft belongs to the Owner and is still Open inside the same statement.
//
// Position is a sort key, not the line number: gaps are allowed, so delete (a flag) and its undo
// (clear the flag) never renumber. The line number (#) shown is the rank among lines not deleted.
internal sealed class OrderDraftRepository : IOrderDraftRepository
{
    private readonly IDbConnection _db;
    public OrderDraftRepository(IDbConnection db) => _db = db;

    private const string OpenDraft =
        "EXISTS (SELECT 1 FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId AND d.Status = 'Open')";

    // [LineNo] = rank among lines that are not kit components; a component shows its kit's number and
    // SubNo (2.1, 2.2...). GroupSeq = the kit's Seq for its components, so "newest first" keeps a kit together.
    private const string Numbered = @"
        WITH b AS (
            SELECT l.* FROM oms.OrderDraftLines l
            WHERE l.DraftId = @draftId AND l.IsDeleted = 0
              AND EXISTS (SELECT 1 FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId)),
        m AS (SELECT Id, CAST(ROW_NUMBER() OVER (ORDER BY Position, Id) AS INT) AS Rk FROM b WHERE LineKind <> 'Component'),
        a AS (
            SELECT b.*, COALESCE(m.Rk, pm.Rk) AS [LineNo],
                   CASE WHEN b.LineKind = 'Component' THEN CAST(ROW_NUMBER() OVER (PARTITION BY b.ParentLineId ORDER BY b.Position, b.Id) AS INT) END AS SubNo,
                   COALESCE(p.Seq, b.Seq) AS GroupSeq
            FROM b
            LEFT JOIN m ON m.Id = b.Id
            LEFT JOIN m pm ON pm.Id = b.ParentLineId
            LEFT JOIN b p ON p.Id = b.ParentLineId)";

    private const string LineCols =
        "Id, [LineNo], Seq, ProductId, ProductCode, ItemName, UomId, UomCode, Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, " +
        "LineKind, ParentLineId, BomId, QtyPerKit, PriceShare, SubNo";

    // Lines / Quantity count a kit once (its components are not extra lines); weight comes from components (a kit has none).
    private const string TotalsSql = @"
        SELECT SUM(CASE WHEN LineKind <> 'Component' THEN 1 ELSE 0 END) AS Lines,
               ISNULL(SUM(CASE WHEN LineKind <> 'Component' THEN Quantity END), 0) AS Quantity,
               ISNULL(SUM(CASE WHEN LineKind <> 'Kit' THEN Quantity * WeightKg END), 0) AS WeightKg,
               SUM(CASE WHEN WeightKg IS NULL AND LineKind <> 'Kit' THEN 1 ELSE 0 END) AS NoWeight,
               ISNULL(SUM(CASE WHEN Quantity * ISNULL(UnitPrice, 0) - LineDiscount > 0
                               THEN ROUND(Quantity * ISNULL(UnitPrice, 0) - LineDiscount, 2) ELSE 0 END), 0) AS Amount
        FROM oms.OrderDraftLines
        WHERE DraftId = @draftId AND IsDeleted = 0
          AND EXISTS (SELECT 1 FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId);";

    // After any edit: components follow their kit (quantity = kit qty in base units x QtyPerKit, same delivery point).
    private const string FollowKits = @"
              UPDATE c SET Quantity = k.Quantity * f.Factor * c.QtyPerKit, DeliveryPointId = k.DeliveryPointId, UpdatedAt = SYSUTCDATETIME()
              FROM oms.OrderDraftLines c
              JOIN oms.OrderDraftLines k ON k.Id = c.ParentLineId
              CROSS APPLY master.tvf_UomFactor(k.ProductId, k.UomId) f
              WHERE c.DraftId = @draftId AND c.LineKind = 'Component' AND k.IsDeleted = 0
                AND (c.Quantity <> k.Quantity * f.Factor * c.QtyPerKit OR ISNULL(CAST(c.DeliveryPointId AS VARCHAR(36)), '') <> ISNULL(CAST(k.DeliveryPointId AS VARCHAR(36)), ''));";

    // ── Drafts ──────────────────────────────────────────────────────────

    public async Task<Guid> CreateDraftAsync(Guid ownerId, string? headerJson, Guid? userId, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.OrderDrafts (Id, OwnerId, HeaderJson, CreatedBy) VALUES (@id, @ownerId, @headerJson, @userId)",
            new { id, ownerId, headerJson, userId }, cancellationToken: ct));
        return id;
    }

    public Task<OrderDraftRow?> GetDraftAsync(Guid ownerId, Guid draftId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<OrderDraftRow?>(new CommandDefinition(
            @"SELECT d.Id, d.OwnerId, d.Status, d.HeaderJson, d.ResultJson,
                     (SELECT COUNT(*) FROM oms.OrderDraftLines l WHERE l.DraftId = d.Id AND l.IsDeleted = 0) AS LineCount,
                     d.CreatedAt, d.UpdatedAt, d.CreatedBy
              FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId",
            new { ownerId, draftId }, cancellationToken: ct));

    public async Task<IReadOnlyList<OrderDraftSummary>> GetOpenDraftsAsync(Guid ownerId, Guid? userId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<OrderDraftSummary>(new CommandDefinition(
            @"SELECT TOP (@top) d.Id,
                     (SELECT COUNT(*) FROM oms.OrderDraftLines l WHERE l.DraftId = d.Id AND l.IsDeleted = 0) AS LineCount,
                     CASE WHEN ISJSON(d.HeaderJson) = 1 THEN JSON_VALUE(d.HeaderJson, '$.recipientName') END AS RecipientName,
                     d.CreatedAt, d.UpdatedAt
              FROM oms.OrderDrafts d
              WHERE d.OwnerId = @ownerId AND d.Status = 'Open' AND (@userId IS NULL OR d.CreatedBy = @userId)
                AND (d.HeaderJson IS NOT NULL OR EXISTS (SELECT 1 FROM oms.OrderDraftLines l WHERE l.DraftId = d.Id AND l.IsDeleted = 0))
              ORDER BY COALESCE(d.UpdatedAt, d.CreatedAt) DESC",
            new { ownerId, userId, top }, cancellationToken: ct))).ToList();

    public async Task<bool> SaveHeaderAsync(Guid ownerId, Guid draftId, string? headerJson, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.OrderDrafts SET HeaderJson = @headerJson, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @draftId AND OwnerId = @ownerId AND Status = 'Open'",
            new { ownerId, draftId, headerJson, userId }, cancellationToken: ct)) == 1;

    public async Task<bool> SetStatusAsync(Guid ownerId, Guid draftId, string from, string to, string? resultJson, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.OrderDrafts SET Status = @to, ResultJson = COALESCE(@resultJson, ResultJson),
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @draftId AND OwnerId = @ownerId AND Status = @from",
            new { ownerId, draftId, from, to, resultJson, userId }, cancellationToken: ct)) == 1;

    public async Task<bool> AppendResultAsync(Guid ownerId, Guid draftId, string resultJson, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.OrderDrafts SET ResultJson = @resultJson, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @draftId AND OwnerId = @ownerId",
            new { ownerId, draftId, resultJson, userId }, cancellationToken: ct)) == 1;

    // ── Lines: read ─────────────────────────────────────────────────────

    public async Task<OrderDraftLinePage> GetLinesPageAsync(
        Guid ownerId, Guid draftId, string? search, bool newestFirst, int skip, int take, CancellationToken ct = default)
    {
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var like = q is null ? null : "%" + q.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(
            Numbered + @", f AS (SELECT * FROM a WHERE @like IS NULL OR ProductCode LIKE @like OR ItemName LIKE @like)
            SELECT " + LineCols + @" FROM f
            ORDER BY CASE WHEN @newestFirst = 1 THEN -GroupSeq ELSE [LineNo] END, ISNULL(SubNo, 0)
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;" +
            Numbered + @" SELECT COUNT(*) FROM a WHERE @like IS NULL OR ProductCode LIKE @like OR ItemName LIKE @like;" + TotalsSql,
            new { ownerId, draftId, like, newestFirst, skip = Math.Max(0, skip), take = Math.Clamp(take, 1, 500) }, cancellationToken: ct));
        var rows = (await multi.ReadAsync<OrderDraftLineRow>()).ToList();
        var filtered = await multi.ReadSingleAsync<int>();
        var totals = await multi.ReadSingleAsync<OrderDraftTotals>();
        return new OrderDraftLinePage(rows, filtered, totals);
    }

    public async Task<IReadOnlyList<OrderDraftLineRow>> GetLinesAsync(
        Guid ownerId, Guid draftId, IReadOnlyCollection<long>? ids, CancellationToken ct = default, bool withKitParts = false) =>
        (await _db.QueryAsync<OrderDraftLineRow>(new CommandDefinition(
            Numbered + " SELECT " + LineCols + @" FROM a
            WHERE @ids IS NULL OR Id IN (SELECT value FROM OPENJSON(@ids) WITH (value BIGINT '$'))
               OR (@parts = 1 AND ParentLineId IN (SELECT value FROM OPENJSON(@ids) WITH (value BIGINT '$')))
            ORDER BY [LineNo], ISNULL(SubNo, 0)",
            new { ownerId, draftId, ids = ids is null ? null : JsonSerializer.Serialize(ids), parts = withKitParts }, cancellationToken: ct))).ToList();

    public Task<OrderDraftTotals> GetTotalsAsync(Guid ownerId, Guid draftId, CancellationToken ct = default) =>
        _db.QuerySingleAsync<OrderDraftTotals>(new CommandDefinition(TotalsSql, new { ownerId, draftId }, cancellationToken: ct));

    // ── Lines: write ────────────────────────────────────────────────────

    // Adds a line at the end, or before the line now numbered beforeLineId (insert). Null when the draft is not Open.
    public Task<long?> AddLineAsync(Guid ownerId, Guid draftId, NewOrderDraftLine l, long? beforeLineId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<long?>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT CAST(NULL AS BIGINT); RETURN; END;
              DECLARE @seq INT, @pos INT;
              UPDATE oms.OrderDrafts SET @seq = LastSeq = LastSeq + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @draftId;
              SELECT @pos = Position FROM oms.OrderDraftLines WHERE Id = @beforeLineId AND DraftId = @draftId;
              IF @pos IS NOT NULL
                  UPDATE oms.OrderDraftLines SET Position = Position + 1 WHERE DraftId = @draftId AND Position >= @pos;
              ELSE
                  SELECT @pos = ISNULL(MAX(Position), 0) + 1 FROM oms.OrderDraftLines WHERE DraftId = @draftId;
              INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                     Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria)
              VALUES (@draftId, @seq, @pos, @ProductId, @ProductCode, @ItemName, @UomId, @UomCode,
                     @Quantity, @UnitPrice, @LineDiscount, @WeightKg, @DeliveryPointId, @LotCriteria);
              SELECT CAST(SCOPE_IDENTITY() AS BIGINT);",
            new
            {
                ownerId, draftId, beforeLineId, userId, l.ProductId, l.ProductCode, l.ItemName, l.UomId, l.UomCode,
                l.Quantity, l.UnitPrice, l.LineDiscount, l.WeightKg, l.DeliveryPointId, l.LotCriteria,
            }, tx, cancellationToken: ct)), ct);

    // Writes the full values of many lines in one statement (single edit, bulk edit, undo of an edit).
    public Task<int> SetValuesAsync(Guid ownerId, Guid draftId, IReadOnlyList<OrderDraftLineValues> values, Guid? userId, CancellationToken ct = default) =>
        values.Count == 0 ? Task.FromResult(0) : InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT 0; RETURN; END;
              UPDATE l SET UomId = j.UomId, UomCode = j.UomCode, Quantity = j.Quantity, UnitPrice = j.UnitPrice,
                     LineDiscount = j.LineDiscount, WeightKg = j.WeightKg, DeliveryPointId = j.DeliveryPointId, LotCriteria = j.LotCriteria, UpdatedAt = SYSUTCDATETIME()
              FROM oms.OrderDraftLines l
              JOIN OPENJSON(@json) WITH (Id BIGINT, UomId UNIQUEIDENTIFIER, UomCode NVARCHAR(20), Quantity DECIMAL(18,4),
                     UnitPrice DECIMAL(18,2), LineDiscount DECIMAL(18,2), WeightKg DECIMAL(10,3), DeliveryPointId UNIQUEIDENTIFIER, LotCriteria NVARCHAR(1000)) j ON j.Id = l.Id
              WHERE l.DraftId = @draftId AND l.IsDeleted = 0;
              DECLARE @n INT = @@ROWCOUNT;" + FollowKits + @"
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;
              SELECT @n;",
            new { ownerId, draftId, userId, json = JsonSerializer.Serialize(values) }, tx, cancellationToken: ct)), ct);

    // Copies each line right below itself. Returns the new line ids.
    public Task<IReadOnlyList<long>> DuplicateAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, Guid? userId, CancellationToken ct = default) =>
        InTxAsync<IReadOnlyList<long>>(async tx => (await _db.QueryAsync<long>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT CAST(NULL AS BIGINT) WHERE 1 = 0; RETURN; END;
              DECLARE @src TABLE (Id BIGINT PRIMARY KEY, Position INT, Rn INT);
              INSERT INTO @src SELECT l.Id, l.Position, ROW_NUMBER() OVER (ORDER BY l.Position DESC, l.Id DESC)
              FROM oms.OrderDraftLines l JOIN OPENJSON(@ids) WITH (value BIGINT '$') j ON j.value = l.Id
              WHERE l.DraftId = @draftId AND l.IsDeleted = 0 AND l.LineKind <> 'Component';
              DECLARE @new TABLE (Id BIGINT);
              DECLARE @one TABLE (Id BIGINT);
              DECLARE @i INT = 1, @n INT = (SELECT COUNT(*) FROM @src), @id BIGINT, @pos INT, @seq INT, @cnt INT, @kid BIGINT;
              WHILE @i <= @n
              BEGIN
                  -- bottom-up, so a shift never moves a line still to be copied; a kit is copied below its last component
                  SELECT @id = Id FROM @src WHERE Rn = @i;
                  SELECT @pos = MAX(Position), @cnt = COUNT(*) - 1 FROM oms.OrderDraftLines
                  WHERE DraftId = @draftId AND IsDeleted = 0 AND (Id = @id OR ParentLineId = @id);
                  UPDATE oms.OrderDraftLines SET Position = Position + 1 + @cnt WHERE DraftId = @draftId AND Position > @pos;
                  UPDATE oms.OrderDrafts SET @seq = LastSeq = LastSeq + 1 + @cnt WHERE Id = @draftId;
                  DELETE FROM @one;
                  INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, LineKind, BomId)
                  OUTPUT inserted.Id INTO @one
                  SELECT DraftId, @seq - @cnt, @pos + 1, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, LineKind, BomId
                  FROM oms.OrderDraftLines WHERE Id = @id;
                  SELECT @kid = Id FROM @one;
                  INSERT INTO @new SELECT Id FROM @one;
                  INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, LineKind, ParentLineId, BomId, QtyPerKit, PriceShare)
                  SELECT DraftId, @seq - @cnt + x.Rn, @pos + 1 + x.Rn, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, LineKind, @kid, BomId, QtyPerKit, PriceShare
                  FROM (SELECT c.*, CAST(ROW_NUMBER() OVER (ORDER BY c.Position, c.Id) AS INT) AS Rn
                        FROM oms.OrderDraftLines c WHERE c.ParentLineId = @id AND c.IsDeleted = 0) x;
                  SET @i += 1;
              END;
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;
              SELECT Id FROM @new;",
            new { ownerId, draftId, userId, ids = JsonSerializer.Serialize(ids) }, tx, cancellationToken: ct))).ToList(), ct);

    // Delete (deleted = true) and its undo (false). A flag only: line numbers come back exactly on undo.
    public Task<int> SetDeletedAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, bool deleted, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT 0; RETURN; END;
              DECLARE @t TABLE (Id BIGINT PRIMARY KEY);
              INSERT INTO @t SELECT DISTINCT l.Id FROM oms.OrderDraftLines l JOIN OPENJSON(@ids) WITH (value BIGINT '$') j ON j.value = l.Id
              WHERE l.DraftId = @draftId;
              -- a kit takes its components along (delete and undo alike)
              INSERT INTO @t SELECT c.Id FROM oms.OrderDraftLines c JOIN @t k ON k.Id = c.ParentLineId
              WHERE c.DraftId = @draftId AND NOT EXISTS (SELECT 1 FROM @t x WHERE x.Id = c.Id);
              UPDATE l SET IsDeleted = @deleted, UpdatedAt = SYSUTCDATETIME()
              FROM oms.OrderDraftLines l JOIN @t j ON j.Id = l.Id
              WHERE l.DraftId = @draftId AND l.IsDeleted <> @deleted;
              DECLARE @n INT = @@ROWCOUNT;
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;
              SELECT @n;",
            new { ownerId, draftId, userId, deleted, ids = JsonSerializer.Serialize(ids) }, tx, cancellationToken: ct)), ct);

    // Moves a line to just before another line (beforeLineId), or to the end when beforeLineId is null.
    public Task<bool> MoveAsync(Guid ownerId, Guid draftId, long lineId, long? beforeLineId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" OR NOT EXISTS (SELECT 1 FROM oms.OrderDraftLines WHERE Id = @lineId AND DraftId = @draftId)
              BEGIN SELECT 0; RETURN; END;
              DECLARE @pos INT;
              SELECT @pos = Position FROM oms.OrderDraftLines WHERE Id = @beforeLineId AND DraftId = @draftId AND Id <> @lineId;
              IF @pos IS NULL
                  SELECT @pos = ISNULL(MAX(Position), 0) + 1 FROM oms.OrderDraftLines WHERE DraftId = @draftId;
              ELSE
                  UPDATE oms.OrderDraftLines SET Position = Position + 1 WHERE DraftId = @draftId AND Position >= @pos AND Id <> @lineId;
              UPDATE oms.OrderDraftLines SET Position = @pos, UpdatedAt = SYSUTCDATETIME() WHERE Id = @lineId;
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;
              SELECT 1;",
            new { ownerId, draftId, lineId, beforeLineId, userId }, tx, cancellationToken: ct)) == 1, ct);

    public Task<long?> AddKitAsync(Guid ownerId, Guid draftId, NewOrderDraftLine kit, Guid bomId, IReadOnlyList<NewKitComponentLine> components,
        long? beforeLineId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<long?>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT CAST(NULL AS BIGINT); RETURN; END;
              DECLARE @seq INT, @pos INT, @cnt INT = (SELECT COUNT(*) FROM OPENJSON(@parts)), @kid BIGINT;
              UPDATE oms.OrderDrafts SET @seq = LastSeq = LastSeq + 1 + @cnt, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @draftId;
              SELECT @pos = Position FROM oms.OrderDraftLines WHERE Id = @beforeLineId AND DraftId = @draftId;
              IF @pos IS NOT NULL
                  UPDATE oms.OrderDraftLines SET Position = Position + 1 + @cnt WHERE DraftId = @draftId AND Position >= @pos;
              ELSE
                  SELECT @pos = ISNULL(MAX(Position), 0) + 1 FROM oms.OrderDraftLines WHERE DraftId = @draftId;
              INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                     Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria, LineKind, BomId)
              VALUES (@draftId, @seq - @cnt, @pos, @ProductId, @ProductCode, @ItemName, @UomId, @UomCode,
                     @Quantity, @UnitPrice, @LineDiscount, NULL, @DeliveryPointId, NULL, 'Kit', @bomId);
              SET @kid = SCOPE_IDENTITY();
              INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                     Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LineKind, ParentLineId, BomId, QtyPerKit, PriceShare)
              SELECT @draftId, @seq - @cnt + j.n, @pos + j.n, j.pid, j.code, j.name, j.uom, j.uomCode,
                     j.qty, 0, 0, j.kg, @DeliveryPointId, 'Component', @kid, @bomId, j.per, j.share
              FROM OPENJSON(@parts) WITH (n INT, pid UNIQUEIDENTIFIER, code VARCHAR(50), name NVARCHAR(500), uom UNIQUEIDENTIFIER,
                     uomCode NVARCHAR(20), qty DECIMAL(18,4), kg DECIMAL(10,3), per DECIMAL(18,6), share DECIMAL(9,4)) j;
              SELECT @kid;",
            new
            {
                ownerId, draftId, beforeLineId, userId, bomId, kit.ProductId, kit.ProductCode, kit.ItemName, kit.UomId, kit.UomCode,
                kit.Quantity, kit.UnitPrice, kit.LineDiscount, kit.DeliveryPointId,
                parts = JsonSerializer.Serialize(components.Select((c, i) => new
                {
                    n = i + 1, pid = c.Line.ProductId, code = c.Line.ProductCode, name = c.Line.ItemName, uom = c.Line.UomId,
                    uomCode = c.Line.UomCode, qty = c.Line.Quantity, kg = c.Line.WeightKg, per = c.QtyPerKit, share = c.PriceShare,
                })),
            }, tx, cancellationToken: ct)), ct);

    public async Task<KitBom?> GetVirtualKitAsync(Guid ownerId, Guid productId, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(
            @"SELECT b.Id, b.PriceSplit FROM master.ProductBoms b
              JOIN master.Products p ON p.Id = b.KitProductId AND p.KitType = 'Virtual' AND p.OwnerId = @ownerId
              WHERE b.KitProductId = @productId AND b.Status = 'Active';
              SELECT bl.ComponentProductId, bl.QtyBase, bl.IsGift, bl.PricePct, c.CostPrice, c.SellPrice
              FROM master.ProductBoms b
              JOIN master.ProductBomLines bl ON bl.BomId = b.Id
              JOIN master.Products c ON c.Id = bl.ComponentProductId
              WHERE b.KitProductId = @productId AND b.Status = 'Active' AND b.OwnerId = @ownerId
              ORDER BY bl.LineNumber;",
            new { ownerId, productId }, cancellationToken: ct));
        var head = await multi.ReadSingleOrDefaultAsync<KitHead>();
        var lines = (await multi.ReadAsync<KitBomLine>()).ToList();
        return head is not null && lines.Count > 0 ? new KitBom(head.Id, head.PriceSplit, lines) : null;
    }

    public Task<ProductCodeName?> GetProductInfoAsync(Guid productId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ProductCodeName?>(new CommandDefinition(
            "SELECT Code, Name FROM master.Products WHERE Id = @productId", new { productId }, cancellationToken: ct));

    // ── Delivery points ─────────────────────────────────────────────────

    private const string PointCols = @"
        p.Id, p.OwnerId, p.Region, p.Name, p.Code, p.RecipientName, p.RecipientPhone, p.PostalCode, p.SubDistrictId,
        p.AddressLine, p.IsActive, p.Version, s.NameTh AS SubDistrictName, dd.NameTh AS DistrictName, pr.NameTh AS ProvinceName
        FROM oms.DeliveryPoints p
        LEFT JOIN master.GeoSubDistricts s ON s.Id = p.SubDistrictId
        LEFT JOIN master.GeoDistricts dd ON dd.Id = s.DistrictId
        LEFT JOIN master.GeoProvinces pr ON pr.Id = dd.ProvinceId";

    public async Task<IReadOnlyList<DeliveryPointRow>> GetDeliveryPointsAsync(Guid ownerId, bool activeOnly, CancellationToken ct = default) =>
        (await _db.QueryAsync<DeliveryPointRow>(new CommandDefinition(
            "SELECT " + PointCols + " WHERE p.OwnerId = @ownerId AND (@activeOnly = 0 OR p.IsActive = 1) ORDER BY p.Region, p.Name",
            new { ownerId, activeOnly }, cancellationToken: ct))).ToList();

    public Task<DeliveryPointRow?> GetDeliveryPointAsync(Guid ownerId, Guid id, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<DeliveryPointRow?>(new CommandDefinition(
            "SELECT " + PointCols + " WHERE p.OwnerId = @ownerId AND p.Id = @id", new { ownerId, id }, cancellationToken: ct));

    // Insert (Id null) or update with a version check. Null when the version moved or region+name is taken.
    public async Task<Guid?> SaveDeliveryPointAsync(Guid ownerId, DeliveryPointInput p, Guid? userId, CancellationToken ct = default)
    {
        try
        {
            if (p.Id is null)
            {
                var id = Guid.NewGuid();
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.DeliveryPoints (Id, OwnerId, Region, Name, Code, RecipientName, RecipientPhone, PostalCode,
                             SubDistrictId, AddressLine, IsActive, CreatedBy)
                      VALUES (@id, @ownerId, @Region, @Name, @Code, @RecipientName, @RecipientPhone, @PostalCode,
                             @SubDistrictId, @AddressLine, @IsActive, @userId)",
                    new { id, ownerId, userId, p.Region, p.Name, p.Code, p.RecipientName, p.RecipientPhone, p.PostalCode, p.SubDistrictId, p.AddressLine, p.IsActive },
                    cancellationToken: ct));
                return id;
            }
            var n = await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.DeliveryPoints SET Region = @Region, Name = @Name, Code = @Code, RecipientName = @RecipientName,
                         RecipientPhone = @RecipientPhone, PostalCode = @PostalCode, SubDistrictId = @SubDistrictId,
                         AddressLine = @AddressLine, IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                         Version = Version + 1
                  WHERE Id = @Id AND OwnerId = @ownerId AND Version = @Version",
                new { ownerId, userId, p.Id, p.Region, p.Name, p.Code, p.RecipientName, p.RecipientPhone, p.PostalCode, p.SubDistrictId, p.AddressLine, p.IsActive, p.Version },
                cancellationToken: ct));
            return n == 1 ? p.Id : null;
        }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number is 2601 or 2627)
        {
            return null;
        }
    }

    private sealed record KitHead(Guid Id, string PriceSplit);

    private async Task<T> InTxAsync<T>(Func<IDbTransaction?, Task<T>> work, CancellationToken ct)
    {
        var opened = false;
        if (_db.State != ConnectionState.Open) { _db.Open(); opened = true; }
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            var result = await work(tx);
            tx?.Commit();
            return result;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            if (opened) _db.Close();
        }
    }
}
