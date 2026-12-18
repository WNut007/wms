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

    private const string Numbered = @"
        WITH a AS (
            SELECT l.*, CAST(ROW_NUMBER() OVER (ORDER BY l.Position, l.Id) AS INT) AS [LineNo]
            FROM oms.OrderDraftLines l
            WHERE l.DraftId = @draftId AND l.IsDeleted = 0
              AND EXISTS (SELECT 1 FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId))";

    private const string LineCols =
        "Id, [LineNo], Seq, ProductId, ProductCode, ItemName, UomId, UomCode, Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria";

    private const string TotalsSql = @"
        SELECT COUNT(*) AS Lines, ISNULL(SUM(Quantity), 0) AS Quantity, ISNULL(SUM(Quantity * WeightKg), 0) AS WeightKg,
               SUM(CASE WHEN WeightKg IS NULL THEN 1 ELSE 0 END) AS NoWeight,
               ISNULL(SUM(CASE WHEN Quantity * ISNULL(UnitPrice, 0) - LineDiscount > 0
                               THEN ROUND(Quantity * ISNULL(UnitPrice, 0) - LineDiscount, 2) ELSE 0 END), 0) AS Amount
        FROM oms.OrderDraftLines
        WHERE DraftId = @draftId AND IsDeleted = 0
          AND EXISTS (SELECT 1 FROM oms.OrderDrafts d WHERE d.Id = @draftId AND d.OwnerId = @ownerId);";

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
            ORDER BY CASE WHEN @newestFirst = 1 THEN -Seq ELSE [LineNo] END
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;" +
            Numbered + @" SELECT COUNT(*) FROM a WHERE @like IS NULL OR ProductCode LIKE @like OR ItemName LIKE @like;" + TotalsSql,
            new { ownerId, draftId, like, newestFirst, skip = Math.Max(0, skip), take = Math.Clamp(take, 1, 500) }, cancellationToken: ct));
        var rows = (await multi.ReadAsync<OrderDraftLineRow>()).ToList();
        var filtered = await multi.ReadSingleAsync<int>();
        var totals = await multi.ReadSingleAsync<OrderDraftTotals>();
        return new OrderDraftLinePage(rows, filtered, totals);
    }

    public async Task<IReadOnlyList<OrderDraftLineRow>> GetLinesAsync(
        Guid ownerId, Guid draftId, IReadOnlyCollection<long>? ids, CancellationToken ct = default) =>
        (await _db.QueryAsync<OrderDraftLineRow>(new CommandDefinition(
            Numbered + " SELECT " + LineCols + @" FROM a
            WHERE @ids IS NULL OR Id IN (SELECT value FROM OPENJSON(@ids) WITH (value BIGINT '$'))
            ORDER BY [LineNo]",
            new { ownerId, draftId, ids = ids is null ? null : JsonSerializer.Serialize(ids) }, cancellationToken: ct))).ToList();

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
        values.Count == 0 ? Task.FromResult(0) : InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" RETURN;
              UPDATE l SET UomId = j.UomId, UomCode = j.UomCode, Quantity = j.Quantity, UnitPrice = j.UnitPrice,
                     LineDiscount = j.LineDiscount, WeightKg = j.WeightKg, DeliveryPointId = j.DeliveryPointId, LotCriteria = j.LotCriteria, UpdatedAt = SYSUTCDATETIME()
              FROM oms.OrderDraftLines l
              JOIN OPENJSON(@json) WITH (Id BIGINT, UomId UNIQUEIDENTIFIER, UomCode NVARCHAR(20), Quantity DECIMAL(18,4),
                     UnitPrice DECIMAL(18,2), LineDiscount DECIMAL(18,2), WeightKg DECIMAL(10,3), DeliveryPointId UNIQUEIDENTIFIER, LotCriteria NVARCHAR(1000)) j ON j.Id = l.Id
              WHERE l.DraftId = @draftId AND l.IsDeleted = 0;
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;",
            new { ownerId, draftId, userId, json = JsonSerializer.Serialize(values) }, tx, cancellationToken: ct)), ct);

    // Copies each line right below itself. Returns the new line ids.
    public Task<IReadOnlyList<long>> DuplicateAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, Guid? userId, CancellationToken ct = default) =>
        InTxAsync<IReadOnlyList<long>>(async tx => (await _db.QueryAsync<long>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT CAST(NULL AS BIGINT) WHERE 1 = 0; RETURN; END;
              DECLARE @src TABLE (Id BIGINT PRIMARY KEY, Position INT, Rn INT);
              INSERT INTO @src SELECT l.Id, l.Position, ROW_NUMBER() OVER (ORDER BY l.Position DESC, l.Id DESC)
              FROM oms.OrderDraftLines l JOIN OPENJSON(@ids) WITH (value BIGINT '$') j ON j.value = l.Id
              WHERE l.DraftId = @draftId AND l.IsDeleted = 0;
              DECLARE @new TABLE (Id BIGINT);
              DECLARE @i INT = 1, @n INT = (SELECT COUNT(*) FROM @src), @id BIGINT, @pos INT, @seq INT;
              WHILE @i <= @n
              BEGIN
                  -- bottom-up, so a shift never moves a line still to be copied
                  SELECT @id = Id, @pos = Position FROM @src WHERE Rn = @i;
                  UPDATE oms.OrderDraftLines SET Position = Position + 1 WHERE DraftId = @draftId AND Position > @pos;
                  UPDATE oms.OrderDrafts SET @seq = LastSeq = LastSeq + 1 WHERE Id = @draftId;
                  INSERT INTO oms.OrderDraftLines (DraftId, Seq, Position, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria)
                  OUTPUT inserted.Id INTO @new
                  SELECT DraftId, @seq, @pos + 1, ProductId, ProductCode, ItemName, UomId, UomCode,
                         Quantity, UnitPrice, LineDiscount, WeightKg, DeliveryPointId, LotCriteria
                  FROM oms.OrderDraftLines WHERE Id = @id;
                  SET @i += 1;
              END;
              UPDATE oms.OrderDrafts SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftId;
              SELECT Id FROM @new;",
            new { ownerId, draftId, userId, ids = JsonSerializer.Serialize(ids) }, tx, cancellationToken: ct))).ToList(), ct);

    // Delete (deleted = true) and its undo (false). A flag only: line numbers come back exactly on undo.
    public Task<int> SetDeletedAsync(Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, bool deleted, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT " + OpenDraft + @" BEGIN SELECT 0; RETURN; END;
              UPDATE l SET IsDeleted = @deleted, UpdatedAt = SYSUTCDATETIME()
              FROM oms.OrderDraftLines l JOIN OPENJSON(@ids) WITH (value BIGINT '$') j ON j.value = l.Id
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
