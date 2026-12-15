using Dapper;

namespace WMS.DAL.Repositories.Outbound.PackStation;

internal sealed partial class PackStationRepository
{
    // Owner-scoped item lookup, most specific first: a barcode of one of this owner's products
    // (owner SKU / customer codes are barcodes too since Pack Key), then any product barcode,
    // then the product code. The caller checks the product is on this order.
    public async Task<ResolvedProduct?> ResolveProductAsync(Guid ownerId, string value, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<ResolvedProduct>(Cmd(@"
            SELECT TOP 1 x.ProductId, p.Code ProductCode, p.TrackingMethod, x.MatchedBy
            FROM (SELECT b.ProductId, CASE WHEN b.BarcodeType = 'Customer' THEN 'OwnerSku' ELSE 'OwnerBarcode' END MatchedBy, 1 Pri
                   FROM master.ProductBarcodes b JOIN master.Products op ON op.Id = b.ProductId AND op.OwnerId = @o
                   WHERE b.Barcode = @v AND b.IsActive = 1
                  UNION ALL SELECT b.ProductId, 'Barcode', 3 FROM master.ProductBarcodes b WHERE b.Barcode = @v AND b.IsActive = 1
                  UNION ALL SELECT p2.Id, 'Code', 4 FROM master.Products p2 WHERE p2.Code = @v) x
            JOIN master.Products p ON p.Id = x.ProductId
            ORDER BY x.Pri", new { o = ownerId, v = value }, ct));
    }

    private const string SerialSelect = @"
        SELECT s.Id, s.OwnerId, s.ProductId, p.Code ProductCode, s.SerialNo, s.Status, s.CycleNo, s.CurrentCartonId,
               c.CartonNumber CurrentCartonNumber
        FROM inventory.SerialNumbers s
        JOIN master.Products p ON p.Id = s.ProductId
        LEFT JOIN outbound.Cartons c ON c.Id = s.CurrentCartonId";

    public async Task<SerialRow?> FindSerialAsync(Guid ownerId, string serialNo, Guid? productId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<SerialRow>(Cmd(SerialSelect + @"
            WHERE s.OwnerId = @o AND s.SerialNo = @v AND (@p IS NULL OR s.ProductId = @p)",
            new { o = ownerId, v = serialNo, p = productId }, ct));
    }

    public async Task<SerialRow?> GetSerialByIdAsync(Guid serialId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<SerialRow>(Cmd(SerialSelect + " WHERE s.Id = @id", new { id = serialId }, ct));
    }

    public async Task<IReadOnlyList<SerialRow>> FindSerialsAnyOwnerAsync(string serialNo, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<SerialRow>(Cmd(SerialSelect + " WHERE s.SerialNo = @v", new { v = serialNo }, ct));
        return rows.AsList();
    }

    public async Task<Guid> CreateSerialAsync(Guid ownerId, Guid productId, string serialNo, string status, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @id UNIQUEIDENTIFIER = NEWID();
            INSERT INTO inventory.SerialNumbers (Id, OwnerId, ProductId, SerialNo, Status, CreatedBy)
            VALUES (@id, @o, @p, @v, @st, @u);
            SELECT @id;", new { o = ownerId, p = productId, v = serialNo, st = status, u = userId }, ct));
    }

    public async Task SetSerialStateAsync(Guid serialId, string status, int cycleNo, Guid? cartonId, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            UPDATE inventory.SerialNumbers SET Status = @st, CycleNo = @cy, CurrentCartonId = @c,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
            WHERE Id = @id", new { id = serialId, st = status, cy = cycleNo, c = cartonId, u = userId }, ct));
    }

    public async Task AddSerialMovementAsync(Guid serialId, int cycleNo, string action, string? from, string to, string? refType,
        Guid? refId, string? refNumber, Guid? userId, string? deviceId, string? reason, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            INSERT INTO inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, RefNumber,
                   UserId, DeviceId, Reason)
            VALUES (@serialId, @cycleNo, @action, @from, @to, @refType, @refId, @refNumber, @userId, @deviceId, LEFT(@reason, 500))",
            new { serialId, cycleNo, action, from, to, refType, refId, refNumber, userId, deviceId, reason }, ct));
    }

    public async Task AddCartonLineSerialAsync(Guid cartonLineId, Guid serialId, int cycleNo, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(
            "INSERT INTO outbound.CartonLineSerials (CartonLineId, SerialId, CycleNo) VALUES (@l, @s, @c)",
            new { l = cartonLineId, s = serialId, c = cycleNo }, ct));
    }

    public async Task<IReadOnlyList<SerialRow>> GetCartonLineSerialsAsync(Guid cartonLineId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<SerialRow>(Cmd(SerialSelect + @"
            JOIN outbound.CartonLineSerials ls ON ls.SerialId = s.Id
            WHERE ls.CartonLineId = @l ORDER BY ls.At DESC", new { l = cartonLineId }, ct));
        return rows.AsList();
    }

    public async Task RemoveCartonLineSerialAsync(Guid cartonLineId, Guid serialId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(
            "DELETE FROM outbound.CartonLineSerials WHERE CartonLineId = @l AND SerialId = @s",
            new { l = cartonLineId, s = serialId }, ct));
    }

    public async Task<IReadOnlyList<SerialMovementRow>> GetSerialHistoryAsync(Guid serialId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<SerialMovementRow>(Cmd(@"
            SELECT m.Id, m.CycleNo, m.Action, m.FromStatus, m.ToStatus, m.RefType, m.RefNumber, m.Reason,
                   COALESCE(u.FullName, u.Email) UserName, m.At
            FROM inventory.SerialMovements m LEFT JOIN security.Users u ON u.Id = m.UserId
            WHERE m.SerialId = @s ORDER BY m.Id", new { s = serialId }, ct));
        return rows.AsList();
    }
}
