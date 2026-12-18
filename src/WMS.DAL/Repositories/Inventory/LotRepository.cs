using System.Data;
using Dapper;
using WMS.Common.Inventory;

namespace WMS.DAL.Repositories.Inventory;

// MERGE WITH (HOLDLOCK) on the UX_Lots_Product_Number index range
// serialises concurrent inserts of the same (ProductId, LotNumber).
// Insert path runs once; every other concurrent caller skips
// straight to the trailing SELECT, which returns the same Id.
//
// Two-statement batch rather than OUTPUT-into because MERGE's OUTPUT
// only fires for executed actions — without a (wasteful) self-update
// in WHEN MATCHED, the update path would emit nothing. Following the
// MERGE with a SELECT avoids the wasted write while keeping both
// branches in one round-trip.
internal sealed class LotRepository : ILotRepository
{
    private readonly IDbConnection _connection;

    public LotRepository(IDbConnection connection) => _connection = connection;

    public Task<Guid> GetOrCreateAsync(
        Guid productId,
        string lotNumber,
        DateOnly receivedDate,
        DateOnly? expiryDate,
        Guid? userId,
        CancellationToken ct = default) =>
        _connection.QuerySingleAsync<Guid>(new CommandDefinition(
            @"MERGE inventory.Lots WITH (HOLDLOCK) AS target
              USING (
                  SELECT @ProductId AS ProductId,
                         @LotNumber AS LotNumber
              ) AS src
              ON  target.ProductId = src.ProductId
              AND target.LotNumber = src.LotNumber
              WHEN NOT MATCHED THEN
                  INSERT (Id, ProductId, LotNumber, ReceivedDate, ExpiryDate,
                          Status, CreatedAt, CreatedBy)
                  VALUES (NEWID(), src.ProductId, src.LotNumber,
                          @ReceivedDate, @ExpiryDate,
                          'Active', SYSUTCDATETIME(), @UserId);

              SELECT Id FROM inventory.Lots
              WHERE ProductId = @ProductId AND LotNumber = @LotNumber;",
            new
            {
                ProductId = productId,
                LotNumber = lotNumber,
                ReceivedDate = receivedDate,
                ExpiryDate = expiryDate,
                UserId = userId,
            },
            cancellationToken: ct));

    public Task<Guid> GetOrCreateAsync(
        Guid productId,
        string lotNumber,
        DateOnly receivedDate,
        LotAttributeValues a,
        Guid? userId,
        CancellationToken ct = default) =>
        _connection.QuerySingleAsync<Guid>(new CommandDefinition(
            @"MERGE inventory.Lots WITH (HOLDLOCK) AS target
              USING (SELECT @ProductId AS ProductId, @LotNumber AS LotNumber) AS src
              ON target.ProductId = src.ProductId AND target.LotNumber = src.LotNumber
              WHEN NOT MATCHED THEN
                  INSERT (Id, ProductId, LotNumber, ReceivedDate, ExpiryDate, ManufactureDate, SupplierLotNumber,
                          Attr01, Attr02, Attr03, Attr04, Attr05, Attr06, Attr07, Attr08, Attr09, Attr10,
                          Status, CreatedAt, CreatedBy)
                  VALUES (NEWID(), src.ProductId, src.LotNumber, @ReceivedDate, @ExpiryDate, @ManufactureDate, @SupplierLotNumber,
                          @Attr01, @Attr02, @Attr03, @Attr04, @Attr05, @Attr06, @Attr07, @Attr08, @Attr09, @Attr10,
                          'Active', SYSUTCDATETIME(), @UserId);
              SELECT Id FROM inventory.Lots WHERE ProductId = @ProductId AND LotNumber = @LotNumber;",
            new
            {
                ProductId = productId, LotNumber = lotNumber, ReceivedDate = receivedDate,
                a.ExpiryDate, a.ManufactureDate, a.SupplierLotNumber,
                a.Attr01, a.Attr02, a.Attr03, a.Attr04, a.Attr05, a.Attr06, a.Attr07, a.Attr08, a.Attr09, a.Attr10,
                UserId = userId,
            },
            cancellationToken: ct));

    public async Task<bool> SetStatusAsync(Guid lotId, string status, string? reason, Guid? userId, CancellationToken ct = default)
    {
        if (!LotStatuses.All.Contains(status))
            throw new ArgumentException($"Unknown lot status '{status}'.", nameof(status));
        return await _connection.ExecuteAsync(new CommandDefinition(
            @"UPDATE inventory.Lots SET Status = @status, StatusReason = @reason,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
              WHERE Id = @lotId AND Status <> @status;",
            new { lotId, status, reason, userId }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> UpdateAttributesAsync(Guid lotId, LotAttributeValues a, Guid? userId, CancellationToken ct = default) =>
        await _connection.ExecuteAsync(new CommandDefinition(
            @"UPDATE inventory.Lots SET ExpiryDate = @ExpiryDate, ManufactureDate = @ManufactureDate,
                     SupplierLotNumber = @SupplierLotNumber,
                     Attr01 = @Attr01, Attr02 = @Attr02, Attr03 = @Attr03, Attr04 = @Attr04,
                     Attr05 = @Attr05, Attr06 = @Attr06, Attr07 = @Attr07, Attr08 = @Attr08, Attr09 = @Attr09, Attr10 = @Attr10,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @UserId
              WHERE Id = @LotId;",
            new
            {
                LotId = lotId, a.ExpiryDate, a.ManufactureDate, a.SupplierLotNumber,
                a.Attr01, a.Attr02, a.Attr03, a.Attr04, a.Attr05, a.Attr06, a.Attr07, a.Attr08, a.Attr09, a.Attr10,
                UserId = userId,
            }, cancellationToken: ct)) > 0;
}
