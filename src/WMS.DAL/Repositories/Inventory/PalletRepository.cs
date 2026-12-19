using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Inventory;

// Same MERGE WITH (HOLDLOCK) + trailing SELECT pattern as LotRepository
// — the unique index on PalletNumber serialises insert paths and the
// SELECT returns the row's Id whether we created it or it already
// existed.
internal sealed class PalletRepository : IPalletRepository
{
    private readonly IDbConnection _connection;

    public PalletRepository(IDbConnection connection) => _connection = connection;

    public Task<Guid> GetOrCreateAsync(
        string palletNumber,
        Guid? userId,
        CancellationToken ct = default,
        string lpnType = "Pallet",
        Guid? ownerId = null,
        Guid? locationId = null) =>
        _connection.QuerySingleAsync<Guid>(new CommandDefinition(
            @"MERGE inventory.Pallets WITH (HOLDLOCK) AS target
              USING (SELECT @PalletNumber AS PalletNumber) AS src
              ON target.PalletNumber = src.PalletNumber
              WHEN NOT MATCHED THEN
                  INSERT (Id, PalletNumber, Status, LpnType, OwnerId, LocationId, WarehouseId, CreatedAt, CreatedBy)
                  VALUES (NEWID(), src.PalletNumber, 'Active', @LpnType, @OwnerId, @LocationId,
                          (SELECT WarehouseId FROM master.Locations WHERE Id = @LocationId),
                          SYSUTCDATETIME(), @UserId);

              SELECT Id FROM inventory.Pallets
              WHERE PalletNumber = @PalletNumber;",
            new
            {
                PalletNumber = palletNumber,
                UserId = userId,
                LpnType = lpnType,
                OwnerId = ownerId,
                LocationId = locationId,
            },
            cancellationToken: ct));

    public async Task<LpnCreated> CreateAsync(LpnCreateRequest r, Guid? userId, CancellationToken ct = default)
    {
        var prefix = LpnTypes.Prefix(r.LpnType);
        // Sequence name comes from the closed LpnTypes set (Prefix throws on anything else).
        var sql = $@"
DECLARE @id UNIQUEIDENTIFIER = NEWID(), @no VARCHAR(50), @n BIGINT;
WHILE 1 = 1
BEGIN
    SET @n = NEXT VALUE FOR inventory.LpnSeq_{r.LpnType};
    SET @no = '{prefix}-' + RIGHT('000000' + CONVERT(VARCHAR(20), @n), CASE WHEN @n > 999999 THEN 20 ELSE 6 END);
    IF NOT EXISTS (SELECT 1 FROM inventory.Pallets WHERE PalletNumber = @no) BREAK;
END;
INSERT INTO inventory.Pallets (Id, PalletNumber, Status, LpnType, ParentPalletId, LocationId, WarehouseId, OwnerId,
    SourceType, SourceId, CreatedAt, CreatedBy)
VALUES (@id, @no, 'Active', @LpnType, @ParentPalletId, @LocationId,
    COALESCE(@WarehouseId, (SELECT WarehouseId FROM master.Locations WHERE Id = @LocationId)), @OwnerId,
    @SourceType, @SourceId, SYSUTCDATETIME(), @UserId);
SELECT @id AS Id, @no AS Number;";
        return await _connection.QuerySingleAsync<LpnCreated>(new CommandDefinition(sql, new
        {
            r.LpnType, r.ParentPalletId, r.LocationId, r.WarehouseId, r.OwnerId, r.SourceType, r.SourceId, UserId = userId,
        }, cancellationToken: ct));
    }

    public async Task<bool> SetStatusAsync(Guid palletId, string status, string? reason, Guid? userId, CancellationToken ct = default) =>
        await _connection.ExecuteAsync(new CommandDefinition(
            @"UPDATE inventory.Pallets SET Status = @status, StatusReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @palletId AND (Status <> @status OR ISNULL(StatusReason, N'') <> ISNULL(@reason, N''))",
            new { palletId, status, reason, userId }, cancellationToken: ct)) > 0;

    public Task SetParentAsync(Guid palletId, Guid? parentPalletId, Guid? userId, CancellationToken ct = default) =>
        _connection.ExecuteAsync(new CommandDefinition(
            @"SET XACT_ABORT ON;
              IF @parentPalletId IS NOT NULL AND EXISTS (
                  SELECT 1 FROM inventory.Pallets p WHERE p.Id = @parentPalletId AND (p.Id = @palletId OR p.ParentPalletId = @palletId))
                  THROW 50009, 'An LPN cannot be nested inside itself or its own child.', 1;
              UPDATE inventory.Pallets SET ParentPalletId = @parentPalletId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @palletId;",
            new { palletId, parentPalletId, userId }, cancellationToken: ct));

    public Task<LpnRow?> GetByNumberAsync(string number, CancellationToken ct = default) =>
        _connection.QuerySingleOrDefaultAsync<LpnRow?>(new CommandDefinition(
            @"SELECT Id, PalletNumber, LpnType, Status, StatusReason, ParentPalletId, LocationId, WarehouseId, OwnerId
              FROM inventory.Pallets WHERE PalletNumber = @number",
            new { number }, cancellationToken: ct));
}
