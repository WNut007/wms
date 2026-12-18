using Dapper;
using WMS.Common.Inventory;

namespace WMS.DAL.Repositories.Inventory;

// Phase 1b: moves of a chosen balance row (product + bin + lot + LPN + owner + UoM), moves of a
// whole LPN, and split-lot. Each is ONE SQL batch on ONE connection (no MSDTC), XACT_ABORT so any
// THROW rolls back stock, movements, lots and LPN changes together.
//
// Error numbers: 50001 source not found, 50002 not enough free qty, 50003 nothing changes,
// 50005 partial LPN cannot keep its ID in another bin, 50006 target LPN is in another bin,
// 50007 stock row has no lot, 50008 lot number taken, 50009 LPN not found / empty;
// 50010..50015 bin limits (LocationCapacityException).
internal sealed partial class StockRepository
{
    private static Task<T> GuardMove<T>(Func<Task<T>> run) => GuardCapacity(async () =>
    {
        try { return await run(); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is >= 50001 and <= 50009)
        {
            throw new StockMoveException(ex.Message, ex);
        }
    });

    // Expects @src* (locked source), @dLoc / @dPallet / @dLot (destination key) and @Quantity.
    // Moves @Quantity from the source row into the destination row (MERGE) and writes the pair
    // of movement rows. Leaves the destination row id in @dStockId.
    private const string MoveCore = @"
IF @dLoc = @srcLoc AND ISNULL(@dPallet, '00000000-0000-0000-0000-000000000000') = ISNULL(@srcPallet, '00000000-0000-0000-0000-000000000000')
   AND ISNULL(@dLot, '00000000-0000-0000-0000-000000000000') = ISNULL(@srcLot, '00000000-0000-0000-0000-000000000000')
    THROW 50003, 'Nothing would change: same bin, LPN and lot.', 1;

UPDATE inventory.Stock
SET QuantityOnHand = QuantityOnHand - @Quantity, LastMovementAt = SYSUTCDATETIME(),
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @PerformedBy, Version = Version + 1
WHERE Id = @FromStockId;

INSERT INTO inventory.StockMovements (StockId, MovementType, FromLocationId, ToLocationId, QuantityDelta, UomId, OwnerId, ReferenceType, ReferenceId, Notes, PerformedBy)
VALUES (@FromStockId, @MovementType, @srcLoc, @dLoc, -@Quantity, @srcUom, @srcOwner, @ReferenceType, @ReferenceId, @Notes, @PerformedBy);

DECLARE @dm TABLE (Id UNIQUEIDENTIFIER);
MERGE inventory.Stock WITH (HOLDLOCK) AS t
USING (SELECT @dLoc LocationId, @srcProd ProductId, @dLot LotId, @dPallet PalletId, @srcOwner OwnerId, @srcUom UomId) AS s
ON  t.LocationId = s.LocationId AND t.ProductId = s.ProductId
AND ((s.LotId IS NULL AND t.LotId IS NULL) OR t.LotId = s.LotId)
AND ((s.PalletId IS NULL AND t.PalletId IS NULL) OR t.PalletId = s.PalletId)
AND t.OwnerId = s.OwnerId AND t.UomId = s.UomId
WHEN MATCHED THEN UPDATE SET QuantityOnHand = t.QuantityOnHand + @Quantity, LastMovementAt = SYSUTCDATETIME(),
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @PerformedBy, Version = t.Version + 1
WHEN NOT MATCHED THEN INSERT (LocationId, ProductId, LotId, PalletId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, LastMovementAt, CreatedAt, CreatedBy)
    VALUES (s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId, @Quantity, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), @PerformedBy)
OUTPUT inserted.Id INTO @dm;
DECLARE @dStockId UNIQUEIDENTIFIER = (SELECT TOP (1) Id FROM @dm);

INSERT INTO inventory.StockMovements (StockId, MovementType, FromLocationId, ToLocationId, QuantityDelta, UomId, OwnerId, ReferenceType, ReferenceId, Notes, PerformedBy)
VALUES (@dStockId, @MovementType, @srcLoc, @dLoc, @Quantity, @srcUom, @srcOwner, @ReferenceType, @ReferenceId, @Notes, @PerformedBy);

-- LPN bookkeeping: target LPN now lives in the destination bin; a source LPN with nothing left is Empty.
IF @dPallet IS NOT NULL
    UPDATE inventory.Pallets SET LocationId = @dLoc, WarehouseId = (SELECT WarehouseId FROM master.Locations WHERE Id = @dLoc),
        OwnerId = COALESCE(OwnerId, @srcOwner), Status = CASE WHEN Status = 'Empty' THEN 'Active' ELSE Status END,
        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @PerformedBy
    WHERE Id = @dPallet AND (LocationId IS NULL OR LocationId <> @dLoc OR Status = 'Empty');
IF @srcPallet IS NOT NULL AND ISNULL(@dPallet, '00000000-0000-0000-0000-000000000000') <> @srcPallet
   AND NOT EXISTS (SELECT 1 FROM inventory.Stock WHERE PalletId = @srcPallet AND QuantityOnHand > 0)
   AND NOT EXISTS (SELECT 1 FROM inventory.Pallets WHERE ParentPalletId = @srcPallet AND Status NOT IN ('Empty','Retired','Shipped'))
    UPDATE inventory.Pallets SET Status = 'Empty', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @PerformedBy
    WHERE Id = @srcPallet AND Status = 'Active';";

    // Locks the source row and loads it into @src*; checks free (unreserved) quantity.
    private const string LoadSource = @"
DECLARE @srcLoc UNIQUEIDENTIFIER, @srcProd UNIQUEIDENTIFIER, @srcLot UNIQUEIDENTIFIER, @srcPallet UNIQUEIDENTIFIER,
        @srcOwner UNIQUEIDENTIFIER, @srcUom UNIQUEIDENTIFIER, @srcOnHand DECIMAL(18,4), @srcAlloc DECIMAL(18,4), @mvMsg NVARCHAR(400);
SELECT @srcLoc = LocationId, @srcProd = ProductId, @srcLot = LotId, @srcPallet = PalletId, @srcOwner = OwnerId,
       @srcUom = UomId, @srcOnHand = QuantityOnHand, @srcAlloc = QuantityAllocated
FROM inventory.Stock WITH (UPDLOCK, HOLDLOCK) WHERE Id = @FromStockId;
IF @srcProd IS NULL THROW 50001, 'Stock record not found.', 1;
IF @Quantity <= 0 THROW 50002, 'Quantity must be greater than zero.', 1;
IF @Quantity > @srcOnHand - @srcAlloc
BEGIN
    SET @mvMsg = CONCAT(N'Only ', FORMAT(@srcOnHand - @srcAlloc, 'G29'), N' free on this record (',
                        FORMAT(@srcAlloc, 'G29'), N' reserved for orders).');
    THROW 50002, @mvMsg, 1;
END;";

    private const string ReturnDest = @"
SELECT @dStockId AS StockId, (SELECT StockNo FROM inventory.Stock WHERE Id = @dStockId) AS StockNo;";

    public async Task<StockMoveResult> MoveBalanceAsync(MoveBalanceRequest r, StockMovementContext ctx, CancellationToken ct = default)
    {
        var sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
" + LoadSource + @"
DECLARE @dLoc UNIQUEIDENTIFIER = COALESCE(@ToLocationId, @srcLoc), @dLot UNIQUEIDENTIFIER = @srcLot,
        @dPallet UNIQUEIDENTIFIER = CASE @PalletMode WHEN 'Keep' THEN @srcPallet WHEN 'Loose' THEN NULL ELSE @ToPalletId END;

IF @PalletMode = 'Keep' AND @srcPallet IS NOT NULL AND @dLoc <> @srcLoc
    THROW 50005, 'Part of an LPN cannot keep the same ID in another bin: move the whole LPN, put it into another LPN, or move it loose.', 1;
IF @PalletMode = 'Target'
BEGIN
    DECLARE @tLoc UNIQUEIDENTIFIER, @tNo VARCHAR(50), @tStatus VARCHAR(20);
    SELECT @tLoc = LocationId, @tNo = PalletNumber, @tStatus = Status FROM inventory.Pallets WITH (UPDLOCK) WHERE Id = @ToPalletId;
    IF @tNo IS NULL THROW 50009, 'Target LPN not found.', 1;
    IF @tStatus IN ('Retired','Shipped','Damaged') BEGIN SET @mvMsg = CONCAT(N'LPN ', @tNo, N' is ', @tStatus, N'.'); THROW 50006, @mvMsg, 1; END;
    IF @tLoc IS NOT NULL AND @tLoc <> @dLoc AND EXISTS (SELECT 1 FROM inventory.Stock WHERE PalletId = @ToPalletId AND QuantityOnHand > 0)
    BEGIN
        SET @mvMsg = CONCAT(N'LPN ', @tNo, N' is in bin ', (SELECT Code FROM master.Locations WHERE Id = @tLoc), N'.');
        THROW 50006, @mvMsg, 1;
    END;
END;
DECLARE @CapLoc UNIQUEIDENTIFIER = @dLoc;
" + CapacityGuardPre + MoveCore + CapacityGuardPost + @"
COMMIT TRAN;
" + ReturnDest;

        return await GuardMove(() => _connection.QuerySingleAsync<StockMoveResult>(new CommandDefinition(sql, new
        {
            r.FromStockId, r.Quantity, r.ToLocationId, PalletMode = r.PalletMode.ToString(), r.ToPalletId,
            MovementType = ctx.MovementType.ToString(), ctx.ReferenceType, ctx.ReferenceId, ctx.Notes, ctx.PerformedBy,
            EnforceCap = ctx.EnforceLocationCapacity,
        }, cancellationToken: ct)));
    }

    public async Task<LotSplitResult> SplitLotAsync(Guid fromStockId, decimal quantity, string? newLotNumber,
        string newLotStatus, string? statusReason, StockMovementContext ctx, CancellationToken ct = default)
    {
        var sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
" + LoadSource + @"
IF @srcLot IS NULL THROW 50007, 'This stock record has no lot to split.', 1;
DECLARE @parentNo VARCHAR(50), @newNo VARCHAR(50) = NULLIF(LTRIM(RTRIM(@NewLotNumber)), ''), @n INT;
SELECT @parentNo = LotNumber FROM inventory.Lots WITH (UPDLOCK) WHERE Id = @srcLot;
IF @newNo IS NULL
BEGIN
    SET @n = (SELECT COUNT(*) FROM inventory.Lots WHERE ParentLotId = @srcLot) + 1;
    SET @newNo = LEFT(@parentNo, 44) + '-S' + RIGHT('0' + CONVERT(VARCHAR(5), @n), 2);
    WHILE EXISTS (SELECT 1 FROM inventory.Lots WHERE ProductId = @srcProd AND LotNumber = @newNo)
    BEGIN SET @n += 1; SET @newNo = LEFT(@parentNo, 44) + '-S' + RIGHT('0' + CONVERT(VARCHAR(5), @n), 2); END;
END
ELSE IF EXISTS (SELECT 1 FROM inventory.Lots WHERE ProductId = @srcProd AND LotNumber = @newNo)
BEGIN
    SET @mvMsg = CONCAT(N'Lot number ', @newNo, N' already exists for this product.');
    THROW 50008, @mvMsg, 1;
END;

DECLARE @newLot UNIQUEIDENTIFIER = NEWID();
INSERT INTO inventory.Lots (Id, ProductId, LotNumber, ReceivedDate, ExpiryDate, ManufactureDate, SupplierLotNumber, Status, StatusReason,
    Attr01, Attr02, Attr03, Attr04, Attr05, Attr06, Attr07, Attr08, Attr09, Attr10, ParentLotId, CreatedAt, CreatedBy)
SELECT @newLot, ProductId, @newNo, ReceivedDate, ExpiryDate, ManufactureDate, SupplierLotNumber, @NewLotStatus, @StatusReason,
    Attr01, Attr02, Attr03, Attr04, Attr05, Attr06, Attr07, Attr08, Attr09, Attr10, Id, SYSUTCDATETIME(), @PerformedBy
FROM inventory.Lots WHERE Id = @srcLot;

DECLARE @dLoc UNIQUEIDENTIFIER = @srcLoc, @dPallet UNIQUEIDENTIFIER = @srcPallet, @dLot UNIQUEIDENTIFIER = @newLot;
" + MoveCore + @"
COMMIT TRAN;
SELECT @newLot AS NewLotId, @newNo AS NewLotNumber, @dStockId AS StockId, (SELECT StockNo FROM inventory.Stock WHERE Id = @dStockId) AS StockNo;";

        return await GuardMove(() => _connection.QuerySingleAsync<LotSplitResult>(new CommandDefinition(sql, new
        {
            FromStockId = fromStockId, Quantity = quantity, NewLotNumber = newLotNumber, NewLotStatus = newLotStatus,
            StatusReason = statusReason, MovementType = StockMovementType.LotSplit.ToString(),
            ctx.ReferenceType, ctx.ReferenceId, ctx.Notes, ctx.PerformedBy,
        }, cancellationToken: ct)));
    }

    // Whole LPN (and everything nested in it) to another bin. Stock rows move in place (same
    // StockId), so reservations on them stay valid; two movement rows per stock row (-q / +q).
    public async Task<int> MoveLpnAsync(Guid palletId, Guid toLocationId, StockMovementContext ctx, CancellationToken ct = default)
    {
        var sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @no VARCHAR(50), @mvMsg NVARCHAR(400);
SELECT @no = PalletNumber FROM inventory.Pallets WITH (UPDLOCK, HOLDLOCK) WHERE Id = @PalletId;
IF @no IS NULL THROW 50009, 'LPN not found.', 1;

DECLARE @ids TABLE (Id UNIQUEIDENTIFIER PRIMARY KEY);
WITH t AS (SELECT Id FROM inventory.Pallets WHERE Id = @PalletId
           UNION ALL SELECT p.Id FROM inventory.Pallets p JOIN t ON p.ParentPalletId = t.Id)
INSERT INTO @ids SELECT Id FROM t OPTION (MAXRECURSION 10);

DECLARE @rows TABLE (StockId UNIQUEIDENTIFIER, FromLoc UNIQUEIDENTIFIER, Qty DECIMAL(18,4), UomId UNIQUEIDENTIFIER, OwnerId UNIQUEIDENTIFIER);
INSERT INTO @rows SELECT s.Id, s.LocationId, s.QuantityOnHand, s.UomId, s.OwnerId
FROM inventory.Stock s WITH (UPDLOCK, HOLDLOCK) JOIN @ids i ON i.Id = s.PalletId WHERE s.QuantityOnHand > 0;
IF NOT EXISTS (SELECT 1 FROM @rows) BEGIN SET @mvMsg = CONCAT(N'LPN ', @no, N' is empty.'); THROW 50009, @mvMsg, 1; END;
IF NOT EXISTS (SELECT 1 FROM @rows WHERE FromLoc <> @ToLocationId)
    THROW 50003, 'LPN is already in that bin.', 1;

DECLARE @CapLoc UNIQUEIDENTIFIER = @ToLocationId;
" + CapacityGuardPre + @"
UPDATE s SET LocationId = @ToLocationId, LastMovementAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(),
    UpdatedBy = @PerformedBy, Version = s.Version + 1
FROM inventory.Stock s JOIN @rows r ON r.StockId = s.Id WHERE r.FromLoc <> @ToLocationId;

INSERT INTO inventory.StockMovements (StockId, MovementType, FromLocationId, ToLocationId, QuantityDelta, UomId, OwnerId, ReferenceType, ReferenceId, Notes, PerformedBy)
SELECT r.StockId, @MovementType, r.FromLoc, @ToLocationId, x.q, r.UomId, r.OwnerId, @ReferenceType, @ReferenceId, @Notes, @PerformedBy
FROM @rows r CROSS APPLY (VALUES (-r.Qty), (r.Qty)) x(q) WHERE r.FromLoc <> @ToLocationId;

UPDATE p SET LocationId = @ToLocationId, WarehouseId = (SELECT WarehouseId FROM master.Locations WHERE Id = @ToLocationId),
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @PerformedBy
FROM inventory.Pallets p JOIN @ids i ON i.Id = p.Id;
" + CapacityGuardPost + @"
COMMIT TRAN;
SELECT COUNT(*) FROM @rows WHERE FromLoc <> @ToLocationId;";

        return await GuardMove(() => _connection.QuerySingleAsync<int>(new CommandDefinition(sql, new
        {
            PalletId = palletId, ToLocationId = toLocationId,
            MovementType = ctx.MovementType.ToString(), ctx.ReferenceType, ctx.ReferenceId, ctx.Notes, ctx.PerformedBy,
            EnforceCap = ctx.EnforceLocationCapacity,
        }, cancellationToken: ct)));
    }
}
