using Dapper;

namespace WMS.DAL.Repositories.Outbound.PackStation;

internal sealed partial class PackStationRepository
{
    public async Task<IReadOnlyList<PackStationRow>> GetStationsAsync(Guid warehouseId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<PackStationRow>(Cmd(@"
            SELECT s.Id, s.Code, s.Name, s.HasScale, s.HasWebcam, s.HasPrinter, s.ManifestPrinter, s.LabelPrinter,
                   ss.Id LiveSessionId, ss.UserId LiveUserId, COALESCE(u.FullName, u.Email) LiveUserName
            FROM master.PackStations s
            LEFT JOIN outbound.PackStationSessions ss ON ss.PackStationId = s.Id AND ss.EndedAt IS NULL
            LEFT JOIN security.Users u ON u.Id = ss.UserId
            WHERE s.WarehouseId = @w AND s.IsActive = 1
            ORDER BY s.Code", new { w = warehouseId }, ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<StationSetupRow>> GetStationSetupAsync(Guid warehouseId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<StationSetupRow>(Cmd(@"
            SELECT s.Id, s.Code, s.Name, s.HasScale, s.HasWebcam, s.HasPrinter, s.LabelPrinter, s.ManifestPrinter,
                   s.ScaleDevice, s.CameraDevice, s.IsActive, COALESCE(u.FullName, u.Email) LiveUserName
            FROM master.PackStations s
            LEFT JOIN outbound.PackStationSessions ss ON ss.PackStationId = s.Id AND ss.EndedAt IS NULL
            LEFT JOIN security.Users u ON u.Id = ss.UserId
            WHERE s.WarehouseId = @w
            ORDER BY s.IsActive DESC, s.Code", new { w = warehouseId }, ct));
        return rows.AsList();
    }

    // Insert or update one station in the warehouse (code is unique per warehouse: UX_PackStations_Warehouse_Code).
    public async Task<Guid> UpsertStationAsync(Guid warehouseId, StationSetupRow s, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @sid UNIQUEIDENTIFIER = (SELECT Id FROM master.PackStations WHERE Id = @Id AND WarehouseId = @w);
            IF @sid IS NULL
            BEGIN
                SET @sid = NEWID();
                INSERT INTO master.PackStations (Id, WarehouseId, Code, Name, Type, HasScale, HasWebcam, VideoEnabled, HasPrinter,
                       LabelPrinter, ManifestPrinter, ScaleDevice, CameraDevice, Status, IsActive, CreatedAt, CreatedBy)
                VALUES (@sid, @w, @Code, NULLIF(@Name, ''), 'Standard', @HasScale, @HasWebcam, @HasWebcam, @HasPrinter,
                       NULLIF(@LabelPrinter, ''), NULLIF(@ManifestPrinter, ''), NULLIF(@ScaleDevice, ''), NULLIF(@CameraDevice, ''),
                       'Available', @IsActive, SYSUTCDATETIME(), @u);
            END
            ELSE
                UPDATE master.PackStations SET Code = @Code, Name = NULLIF(@Name, ''), HasScale = @HasScale, HasWebcam = @HasWebcam,
                       VideoEnabled = @HasWebcam, HasPrinter = @HasPrinter, LabelPrinter = NULLIF(@LabelPrinter, ''),
                       ManifestPrinter = NULLIF(@ManifestPrinter, ''), ScaleDevice = NULLIF(@ScaleDevice, ''),
                       CameraDevice = NULLIF(@CameraDevice, ''), IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
                WHERE Id = @sid;
            SELECT @sid;",
            new
            {
                s.Id, w = warehouseId, s.Code, s.Name, s.HasScale, s.HasWebcam, s.HasPrinter, s.LabelPrinter, s.ManifestPrinter,
                s.ScaleDevice, s.CameraDevice, s.IsActive, u = userId,
            }, ct));
    }

    // One live session per station: the same operator keeps theirs, another operator takes the station over.
    public async Task<Guid> StartSessionAsync(Guid stationId, Guid userId, string? deviceInfo, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @id UNIQUEIDENTIFIER = (SELECT Id FROM outbound.PackStationSessions WITH (UPDLOCK, HOLDLOCK)
                                            WHERE PackStationId = @s AND EndedAt IS NULL AND UserId = @u);
            IF @id IS NULL
            BEGIN
                UPDATE outbound.PackStationSessions SET EndedAt = SYSUTCDATETIME() WHERE PackStationId = @s AND EndedAt IS NULL;
                SET @id = NEWID();
                INSERT INTO outbound.PackStationSessions (Id, PackStationId, UserId, DeviceInfo) VALUES (@id, @s, @u, LEFT(@d, 200));
            END
            SELECT @id;", new { s = stationId, u = userId, d = deviceInfo }, ct));
    }

    public async Task EndSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(
            "UPDATE outbound.PackStationSessions SET EndedAt = SYSUTCDATETIME() WHERE Id = @id AND EndedAt IS NULL",
            new { id = sessionId }, ct));
    }

    private const string BoxSelect = @"
        SELECT b.Id, b.Code, b.Name, b.Barcode, b.InternalLengthCm, b.InternalWidthCm, b.InternalHeightCm,
               b.EmptyWeightKg, b.MaxLoadKg, b.UnitCost, b.IsShared, b.OwnerId, b.IsActive,
               CAST(ob.Hotkey AS INT) Hotkey, ISNULL(ob.SortOrder, 999) SortOrder, ob.ChargeMode,
               CAST(CASE WHEN ob.IsActive = 1 THEN 1 ELSE 0 END AS BIT) Allowed
        FROM master.BoxTypes b
        LEFT JOIN master.OwnerBoxTypes ob ON ob.BoxTypeId = b.Id AND ob.OwnerId = @o";

    // allowedOnly: the owner's allow list; an owner without a list can use every active shared box.
    public async Task<IReadOnlyList<BoxOptionRow>> GetBoxesForOwnerAsync(Guid ownerId, bool allowedOnly, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<BoxOptionRow>(Cmd(BoxSelect + @"
            WHERE (b.IsShared = 1 OR b.OwnerId = @o)
              AND (@all = 1 OR (b.IsActive = 1 AND (ob.IsActive = 1
                   OR (b.IsShared = 1 AND NOT EXISTS (SELECT 1 FROM master.OwnerBoxTypes x WHERE x.OwnerId = @o AND x.IsActive = 1)))))
            ORDER BY ISNULL(ob.SortOrder, 999), b.Code", new { o = ownerId, all = allowedOnly ? 0 : 1 }, ct));
        return rows.AsList();
    }

    public async Task<BoxOptionRow?> FindBoxByBarcodeAsync(Guid ownerId, string value, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<BoxOptionRow>(Cmd(BoxSelect + @"
            WHERE (b.Barcode = @v OR b.Code = @v) AND b.IsActive = 1 AND (b.IsShared = 1 OR b.OwnerId = @o)",
            new { o = ownerId, v = value }, ct));
    }

    public async Task<Guid> UpsertBoxTypeAsync(BoxOptionRow box, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid>(Cmd(@"
            DECLARE @bid UNIQUEIDENTIFIER = @Id;
            IF @bid IS NULL OR @bid = '00000000-0000-0000-0000-000000000000'
            BEGIN
                SET @bid = NEWID();
                INSERT INTO master.BoxTypes (Id, Code, Name, Barcode, InternalLengthCm, InternalWidthCm, InternalHeightCm,
                       InternalVolumeCubicCm, EmptyWeightKg, MaxLoadKg, UnitCost, IsShared, OwnerId, IsActive, CreatedBy)
                VALUES (@bid, @Code, @Name, NULLIF(@Barcode, ''), @InternalLengthCm, @InternalWidthCm, @InternalHeightCm,
                       @InternalLengthCm * @InternalWidthCm * @InternalHeightCm, @EmptyWeightKg, @MaxLoadKg, @UnitCost,
                       @IsShared, CASE WHEN @IsShared = 1 THEN NULL ELSE @OwnerId END, @IsActive, @u);
            END
            ELSE
                UPDATE master.BoxTypes SET Code = @Code, Name = @Name, Barcode = NULLIF(@Barcode, ''),
                       InternalLengthCm = @InternalLengthCm, InternalWidthCm = @InternalWidthCm, InternalHeightCm = @InternalHeightCm,
                       InternalVolumeCubicCm = @InternalLengthCm * @InternalWidthCm * @InternalHeightCm,
                       EmptyWeightKg = @EmptyWeightKg, MaxLoadKg = @MaxLoadKg, UnitCost = @UnitCost,
                       IsShared = @IsShared, OwnerId = CASE WHEN @IsShared = 1 THEN NULL ELSE @OwnerId END,
                       IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
                WHERE Id = @bid;
            SELECT @bid;",
            new
            {
                box.Id, box.Code, box.Name, box.Barcode, box.InternalLengthCm, box.InternalWidthCm, box.InternalHeightCm,
                box.EmptyWeightKg, box.MaxLoadKg, box.UnitCost, box.IsShared, box.OwnerId, box.IsActive, u = userId,
            }, ct));
    }

    // Replace the owner's allow list (order, hotkey, charge mode) in one go.
    public async Task SaveOwnerBoxesAsync(Guid ownerId, IReadOnlyList<BoxOptionRow> allowed, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd("DELETE FROM master.OwnerBoxTypes WHERE OwnerId = @o", new { o = ownerId }, ct));
        foreach (var b in allowed)
            await _db.ExecuteAsync(Cmd(@"
                INSERT INTO master.OwnerBoxTypes (OwnerId, BoxTypeId, SortOrder, Hotkey, ChargeMode, IsActive, UpdatedAt, UpdatedBy)
                VALUES (@o, @b, @s, @h, @m, 1, SYSUTCDATETIME(), @u)",
                new { o = ownerId, b = b.Id, s = b.SortOrder, h = b.Hotkey, m = b.ChargeMode ?? "RateCard", u = userId }, ct));
    }

    public async Task<PackSettingsRow> GetSettingsAsync(Guid? ownerId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<PackSettingsRow>(Cmd(@"
            SELECT TOP 1 OwnerId, ProofMode, ProofRequired, RecordAudio, RetentionDays, AutoPrintManifest, AutoPrintCaseMark,
                   RequireWeight, CAST(CASE WHEN OwnerId IS NULL THEN 0 ELSE 1 END AS BIT) IsOverride
            FROM outbound.PackSettings
            WHERE ScopeKey IN (@o, '00000000-0000-0000-0000-000000000000')
            ORDER BY CASE WHEN OwnerId IS NULL THEN 1 ELSE 0 END",
            new { o = ownerId ?? Guid.Empty }, ct)) ?? new PackSettingsRow();
    }

    public async Task SaveSettingsAsync(PackSettingsRow s, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            UPDATE outbound.PackSettings SET ProofMode = @ProofMode, ProofRequired = @ProofRequired, RecordAudio = @RecordAudio,
                   RetentionDays = @RetentionDays, AutoPrintManifest = @AutoPrintManifest, AutoPrintCaseMark = @AutoPrintCaseMark,
                   RequireWeight = @RequireWeight, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE ScopeKey = ISNULL(@OwnerId, '00000000-0000-0000-0000-000000000000');
            IF @@ROWCOUNT = 0
                INSERT INTO outbound.PackSettings (OwnerId, ProofMode, ProofRequired, RecordAudio, RetentionDays,
                       AutoPrintManifest, AutoPrintCaseMark, RequireWeight, UpdatedAt, UpdatedBy)
                VALUES (@OwnerId, @ProofMode, @ProofRequired, @RecordAudio, @RetentionDays,
                       @AutoPrintManifest, @AutoPrintCaseMark, @RequireWeight, SYSUTCDATETIME(), @u);",
            new
            {
                s.OwnerId, s.ProofMode, s.ProofRequired, s.RecordAudio, s.RetentionDays, s.AutoPrintManifest,
                s.AutoPrintCaseMark, s.RequireWeight, u = userId,
            }, ct));
    }

    public async Task DeleteOwnerSettingsAsync(Guid ownerId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd("DELETE FROM outbound.PackSettings WHERE OwnerId = @o", new { o = ownerId }, ct));
    }

    public async Task<IReadOnlyList<OwnerRow>> GetOwnersAsync(CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<OwnerRow>(Cmd(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Code", null, ct));
        return rows.AsList();
    }
}
