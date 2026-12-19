using Dapper;

namespace WMS.DAL.Repositories.Outbound.PackStation;

internal sealed partial class PackStationRepository
{
    private const string CartonSelect = @"
        SELECT c.Id, c.CartonNumber, c.Seq, c.Status, c.Pieces, c.BoxTypeId, b.Code BoxCode, b.Name BoxName,
               c.WeightKg, c.PrintCount, c.PackTaskId, c.OwnerId, c.ClosedAt, COALESCE(u.FullName, u.Email) ClosedByName
        FROM outbound.Cartons c
        LEFT JOIN master.BoxTypes b ON b.Id = c.BoxTypeId
        LEFT JOIN security.Users u ON u.Id = c.ClosedBy";

    public async Task<CartonRow?> GetOpenCartonAsync(Guid packTaskId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<CartonRow>(Cmd(
            CartonSelect + " WHERE c.PackTaskId = @t AND c.Status = 'Open'", new { t = packTaskId }, ct));
    }

    public async Task<CartonRow?> GetCartonAsync(Guid cartonId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<CartonRow>(Cmd(CartonSelect + " WHERE c.Id = @id", new { id = cartonId }, ct));
    }

    public async Task<CartonRow?> FindCartonByNumberAsync(string number, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<CartonRow>(Cmd(CartonSelect + " WHERE c.CartonNumber = @n", new { n = number }, ct));
    }

    // Keyset page by Seq (newest first). Search = carton number / scan label, or a SKU inside the carton.
    public async Task<IReadOnlyList<CartonRow>> GetCartonsAsync(Guid packTaskId, int? beforeSeq, int take, string? search, CancellationToken ct = default)
    {
        EnsureOpen();
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = await _db.QueryAsync<CartonRow>(Cmd($@"
            {CartonSelect.Replace("SELECT c.Id", "SELECT TOP (@take) c.Id")}
            WHERE c.PackTaskId = @t AND c.Status <> 'Voided'
              AND (@before IS NULL OR c.Seq < @before)
              AND (@q IS NULL OR c.CartonNumber LIKE '%' + @q + '%' OR CAST(c.Seq AS VARCHAR(10)) = @q
                   OR EXISTS (SELECT 1 FROM outbound.CartonLines cl JOIN master.Products p ON p.Id = cl.ProductId
                              WHERE cl.CartonId = c.Id AND p.Code LIKE @q + '%'))
            ORDER BY c.Seq DESC", new { t = packTaskId, before = beforeSeq, take, q }, ct));
        return rows.AsList();
    }

    public async Task<(int Count, int OpenCount, decimal Pieces)> GetCartonTotalsAsync(Guid packTaskId, CancellationToken ct = default)
    {
        EnsureOpen();
        var r = await _db.QuerySingleAsync<(int, int, decimal)>(Cmd(@"
            SELECT COUNT(*), ISNULL(SUM(CASE WHEN Status = 'Open' THEN 1 ELSE 0 END), 0), ISNULL(SUM(Pieces), 0)
            FROM outbound.Cartons WHERE PackTaskId = @t AND Status <> 'Voided'", new { t = packTaskId }, ct));
        return r;
    }

    public async Task<IReadOnlyList<CartonItemRow>> GetCartonItemsAsync(Guid cartonId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<CartonItemRow>(Cmd(@"
            SELECT cl.Id, cl.PackTaskLineId, cl.ProductId, p.Code ProductCode, p.Name ProductName, p.NameEn ProductNameEn,
                   ISNULL(os.DocLanguage, 'th') DocLanguage, u.Code UomCode,
                   cl.Quantity, cl.LastScanAt,
                   (SELECT STRING_AGG(s.SerialNo, ',') WITHIN GROUP (ORDER BY ls.At)
                      FROM outbound.CartonLineSerials ls JOIN inventory.SerialNumbers s ON s.Id = ls.SerialId
                     WHERE ls.CartonLineId = cl.Id) Serials
            FROM outbound.CartonLines cl
            JOIN master.Products p ON p.Id = cl.ProductId
            JOIN master.UnitsOfMeasure u ON u.Id = cl.UomId
            LEFT JOIN oms.OwnerSettings os ON os.OwnerId = p.OwnerId
            WHERE cl.CartonId = @c
            ORDER BY cl.LastScanAt DESC", new { c = cartonId }, ct));
        return rows.AsList();
    }

    public async Task<CartonRow> OpenCartonAsync(Guid packTaskId, Guid? ownerId, Guid? boxTypeId, Guid? stationId,
        Guid? sessionId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        var id = await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @p VARCHAR(20) = 'CTN-' + CONVERT(CHAR(8), SYSUTCDATETIME(), 112) + '-';
            DECLARE @n INT = ISNULL((SELECT MAX(TRY_CAST(SUBSTRING(CartonNumber, LEN(@p) + 1, 10) AS INT))
                                     FROM outbound.Cartons WITH (UPDLOCK, HOLDLOCK) WHERE CartonNumber LIKE @p + '%'), 0) + 1;
            DECLARE @seq INT = ISNULL((SELECT MAX(Seq) FROM outbound.Cartons WITH (UPDLOCK, HOLDLOCK) WHERE PackTaskId = @t), 0) + 1;
            DECLARE @id UNIQUEIDENTIFIER = NEWID();
            INSERT INTO outbound.Cartons (Id, CartonNumber, PackTaskId, BoxTypeId, Seq, Status, OwnerId, OpenedAt, OpenedBy,
                   PackStationId, StationSessionId, CreatedBy)
            VALUES (@id, @p + RIGHT('0000' + CAST(@n AS VARCHAR(10)), CASE WHEN @n > 9999 THEN LEN(@n) ELSE 4 END), @t, @box, @seq, 'Open',
                   @owner, SYSUTCDATETIME(), @u, @station, @session, @u);
            SELECT @id;",
            new { t = packTaskId, box = boxTypeId, owner = ownerId, station = stationId, session = sessionId, u = userId }, ct));
        return (await GetCartonAsync(id, ct))!;
    }

    // Scan = +delta on the (carton, task line) row; remove = -delta (row deleted at 0). The SQL refuses
    // packing more than was picked for the line, even under concurrent scans (UPDLOCK on the line).
    public async Task<Guid> AddToCartonAsync(Guid cartonId, PackLineRow line, decimal delta, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @picked DECIMAL(18,4) = (SELECT PickedQuantity FROM outbound.PackTaskLines WITH (UPDLOCK, HOLDLOCK) WHERE Id = @l);
            DECLARE @id UNIQUEIDENTIFIER, @q DECIMAL(18,4);
            SELECT @id = Id, @q = Quantity FROM outbound.CartonLines WITH (UPDLOCK, HOLDLOCK) WHERE CartonId = @c AND PackTaskLineId = @l;
            IF @id IS NULL
            BEGIN
                IF @d <= 0 THROW 51001, 'Item is not in this carton.', 1;
                SET @id = NEWID();
                INSERT INTO outbound.CartonLines (Id, CartonId, PackTaskLineId, ProductId, OwnerId, UomId, Quantity, CreatedBy)
                VALUES (@id, @c, @l, @p, @o, @uom, @d, @u);
            END
            ELSE IF @q + @d <= 0
                DELETE FROM outbound.CartonLines WHERE Id = @id;
            ELSE
                UPDATE outbound.CartonLines SET Quantity = Quantity + @d, LastScanAt = SYSUTCDATETIME(),
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @id;
            IF (SELECT ISNULL(SUM(Quantity), 0) FROM outbound.CartonLines WHERE PackTaskLineId = @l) > @picked
                THROW 51002, 'More than picked for this line.', 1;
            UPDATE outbound.Cartons SET Pieces = ISNULL((SELECT SUM(Quantity) FROM outbound.CartonLines WHERE CartonId = @c), 0),
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @c;
            SELECT @id;",
            new { c = cartonId, l = line.Id, p = line.ProductId, o = line.OwnerId, uom = line.UomId, d = delta, u = userId }, ct));
    }

    public async Task SetCartonBoxAsync(Guid cartonId, Guid? boxTypeId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(
            "UPDATE outbound.Cartons SET BoxTypeId = @b, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE Id = @c",
            new { c = cartonId, b = boxTypeId, u = userId }, ct));
    }

    public async Task CloseCartonAsync(Guid cartonId, decimal? weightKg, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        var n = await _db.ExecuteAsync(Cmd(@"
            UPDATE outbound.Cartons SET Status = 'Closed', WeightKg = @w, ClosedAt = SYSUTCDATETIME(), ClosedBy = @u,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE Id = @c AND Status = 'Open'", new { c = cartonId, w = weightKg, u = userId }, ct));
        if (n == 0) throw new InvalidOperationException("กล่องนี้ไม่ได้เปิดอยู่");
    }

    public async Task ReopenCartonAsync(Guid cartonId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        var n = await _db.ExecuteAsync(Cmd(@"
            UPDATE outbound.Cartons SET Status = 'Open', ClosedAt = NULL, ClosedBy = NULL,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE Id = @c AND Status = 'Closed'", new { c = cartonId, u = userId }, ct));
        if (n == 0) throw new InvalidOperationException("เปิดกล่องนี้ใหม่ไม่ได้");
    }

    public async Task VoidCartonAsync(Guid cartonId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            UPDATE outbound.Cartons SET Status = 'Voided', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE Id = @c AND NOT EXISTS (SELECT 1 FROM outbound.CartonLines WHERE CartonId = @c)",
            new { c = cartonId, u = userId }, ct));
    }

    public async Task IncrementPrintCountAsync(Guid cartonId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd("UPDATE outbound.Cartons SET PrintCount = PrintCount + 1 WHERE Id = @c", new { c = cartonId }, ct));
    }

    // Box material is billed per closed carton unless the owner's box is set to "no charge".
    // Pack labour stays with the shipment collector (one 'Pack' per carton at ship time).
    public async Task AddPackMaterialActivityAsync(Guid cartonId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit,
                   WeightKg, SourceType, SourceId, SourceNumber, IdempotencyKey, Note, CreatedBy)
            SELECT c.OwnerId, so.WarehouseId, 'PackMaterial', CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE), SYSUTCDATETIME(),
                   1, 'Box', c.WeightKg, 'Carton', c.Id, c.CartonNumber, CONCAT('Carton:', c.Id, ':PackMaterial'), b.Code, @u
            FROM outbound.Cartons c
            JOIN outbound.PackTasks pt ON pt.Id = c.PackTaskId
            JOIN outbound.SalesOrders so ON so.Id = pt.SalesOrderId
            JOIN master.BoxTypes b ON b.Id = c.BoxTypeId
            LEFT JOIN master.OwnerBoxTypes ob ON ob.OwnerId = c.OwnerId AND ob.BoxTypeId = c.BoxTypeId
            WHERE c.Id = @c AND c.OwnerId IS NOT NULL AND ISNULL(ob.ChargeMode, 'RateCard') = 'RateCard'
              AND NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = CONCAT('Carton:', c.Id, ':PackMaterial'))",
            new { c = cartonId, u = userId }, ct));
    }

    public async Task RemovePackMaterialActivityAsync(Guid cartonId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            DELETE FROM billing.BillableActivities
            WHERE IdempotencyKey = CONCAT('Carton:', @c, ':PackMaterial') AND BillingRunId IS NULL",
            new { c = cartonId }, ct));
    }
}
