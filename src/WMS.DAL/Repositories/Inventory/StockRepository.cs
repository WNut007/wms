using System.Data;
using Dapper;
using WMS.Common.Inventory;
using WMS.Domain.Entities.Inventory;

namespace WMS.DAL.Repositories.Inventory;

// Dapper-backed reader for inventory.Stock. Bound to a single tenant
// DB connection; the factory creates one per tenantId via
// ITenantConnectionFactory.
internal sealed partial class StockRepository : IStockRepository
{
    // Column list shared across all SELECTs so the dapper materializer
    // hits properties by name without surprises.
    private const string SelectColumns = @"
        SELECT Id, LocationId, ProductId, LotId, PalletId, OwnerId, UomId,
               QuantityOnHand, QuantityAllocated, LastMovementAt,
               CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Version
        FROM inventory.Stock";

    private readonly IDbConnection _connection;

    public StockRepository(IDbConnection connection) => _connection = connection;

    // ---- Phase 1: bin limits -------------------------------------------------------------
    // Pre: serialise puts into the same bin (applock held until the outer transaction ends)
    // so two receipts cannot both pass the check. Post: after the stock change, re-sum the
    // bin and THROW 50010..50014 when a limit is broken (XACT_ABORT rolls everything back).
    // Stock is in the base unit; weight / volume per base unit come from the product's Pack Key
    // (lowest level that has a size or weight, divided by its quantity);
    // units without dimensions count as 0. Covered by IX_Stock_Location (LocationId INCLUDE ...).
    // Migration 040: stock is always kept in the product's base unit. A write that names
    // another unit (receive in BOX, adjust in CTN ...) is converted with the Pack Key factor
    // before the MERGE, so the key, the delta and the movement row are all base.
    private const string BaseUnitNormalize = @"
DECLARE @uf DECIMAL(18,4), @ub UNIQUEIDENTIFIER;
SELECT @uf = x.Factor, @ub = x.BaseUomId FROM master.tvf_UomFactor(@ProductId, @UomId) x;
IF @uf IS NULL OR @uf <= 0
    THROW 50020, 'Unit is not on the product Pack Key.', 1;
-- parameters keep the precision SqlClient inferred from the value, so work in a local
DECLARE @d DECIMAL(18,4) = CAST(@Delta AS DECIMAL(18,4)) * @uf;
SET @UomId = @ub;";

    private const string CapacityGuardPre = @"
IF @EnforceCap = 1
BEGIN
    DECLARE @capRes NVARCHAR(100) = N'wms:loc:' + CONVERT(NVARCHAR(36), @CapLoc), @capLock INT;
    EXEC @capLock = sys.sp_getapplock @Resource = @capRes, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
    IF @capLock < 0 THROW 50013, 'Location is busy with another put-away, please try again.', 1;
END;";

    private const string CapacityGuardPost = @"
IF @EnforceCap = 1
BEGIN
    DECLARE @capMsg NVARCHAR(400), @capCode VARCHAR(20), @capStatus VARCHAR(20), @capActive BIT,
            @capPolicy VARCHAR(20), @capMaxQty DECIMAL(18,4), @capMaxKg DECIMAL(18,2), @capMaxCm3 DECIMAL(18,2),
            @capMulti BIT, @capMaxLpn INT, @capLpns INT, @capQty DECIMAL(18,4), @capKg DECIMAL(38,4), @capCm3 DECIMAL(38,4), @capSkus INT;
    SELECT @capCode = Code, @capStatus = Status, @capActive = IsActive, @capPolicy = CapacityPolicy,
           @capMaxQty = MaxQuantity, @capMaxKg = CapacityWeightKg, @capMaxCm3 = CapacityVolumeCubicCm,
           @capMulti = AllowMultipleItems, @capMaxLpn = MaxLpnCount
    FROM master.Locations WHERE Id = @CapLoc;

    IF @capStatus <> 'Active' OR @capActive = 0
    BEGIN
        SET @capMsg = CONCAT(N'Location ', @capCode, N' is ', CASE WHEN @capActive = 0 THEN 'inactive' ELSE @capStatus END,
                             N' - stock cannot be put into it.');
        THROW 50014, @capMsg, 1;
    END;

    SELECT @capQty = SUM(s.QuantityOnHand),
           @capSkus = COUNT(DISTINCT s.ProductId),
           @capKg = SUM(s.QuantityOnHand * ISNULL(u.WeightKg, 0)),
           @capCm3 = SUM(s.QuantityOnHand * ISNULL(u.VolumeCubicCm, 0))
    FROM inventory.Stock s
    JOIN master.Products pr ON pr.Id = s.ProductId
    OUTER APPLY (SELECT TOP (1) l.WeightKg / l.QtyPerBase AS WeightKg,
                        (l.LengthCm * l.WidthCm * l.HeightCm) / l.QtyPerBase AS VolumeCubicCm
                 FROM master.PackKeyLevels l
                 WHERE l.PackKeyId = pr.PackKeyId AND l.IsActive = 1
                   AND (l.WeightKg IS NOT NULL OR l.LengthCm IS NOT NULL)
                 ORDER BY l.LevelNo) u
    WHERE s.LocationId = @CapLoc AND s.QuantityOnHand > 0;

    IF @capMaxQty IS NOT NULL AND @capQty > @capMaxQty
    BEGIN
        SET @capMsg = CONCAT(N'Location ', @capCode, N' holds at most ', FORMAT(@capMaxQty, 'G29'),
                             N' units; this would make ', FORMAT(@capQty, 'G29'), N'.');
        THROW 50010, @capMsg, 1;
    END;
    IF @capMulti = 0 AND @capSkus > 1
    BEGIN
        SET @capMsg = CONCAT(N'Location ', @capCode, N' allows only one product (SKU).');
        THROW 50011, @capMsg, 1;
    END;
    IF @capMaxLpn IS NOT NULL
    BEGIN
        SELECT @capLpns = COUNT(DISTINCT COALESCE(p.ParentPalletId, p.Id))
        FROM inventory.Stock s JOIN inventory.Pallets p ON p.Id = s.PalletId
        WHERE s.LocationId = @CapLoc AND s.QuantityOnHand > 0;
        IF @capLpns > @capMaxLpn
        BEGIN
            SET @capMsg = CONCAT(N'Location ', @capCode, N' holds at most ', @capMaxLpn, N' ID(s) (pallet / carton); this would make ', @capLpns, N'.');
            THROW 50015, @capMsg, 1;
        END;
    END;
    IF @capPolicy IN ('ByWeight', 'ByEither', 'ByBoth') AND @capMaxKg IS NOT NULL AND @capKg > @capMaxKg
    BEGIN
        SET @capMsg = CONCAT(N'Location ', @capCode, N' weight limit is ', FORMAT(@capMaxKg, 'G29'),
                             N' kg; this would make ', FORMAT(CAST(@capKg AS DECIMAL(18,2)), 'G29'), N' kg.');
        THROW 50012, @capMsg, 1;
    END;
    IF @capPolicy IN ('ByVolume', 'ByEither', 'ByBoth') AND @capMaxCm3 IS NOT NULL AND @capCm3 > @capMaxCm3
    BEGIN
        SET @capMsg = CONCAT(N'Location ', @capCode, N' volume limit is ', FORMAT(@capMaxCm3, 'G29'),
                             N' cm3; this would make ', FORMAT(CAST(@capCm3 AS DECIMAL(18,2)), 'G29'), N' cm3.');
        THROW 50012, @capMsg, 1;
    END;
END;";

    private static async Task<T> GuardCapacity<T>(Func<Task<T>> run)
    {
        try { return await run(); }
        catch (Microsoft.Data.SqlClient.SqlException ex)
            when (ex.Number is >= LocationCapacityException.FirstErrorNumber and <= LocationCapacityException.LastErrorNumber)
        {
            throw new LocationCapacityException(ex.Message, ex);
        }
    }

    public Task<Stock?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _connection.QuerySingleOrDefaultAsync<Stock?>(new CommandDefinition(
            SelectColumns + " WHERE Id = @id",
            new { id },
            cancellationToken: ct));

    public async Task<IReadOnlyList<Stock>> GetByLocationAsync(
        Guid locationId, CancellationToken ct = default) =>
        (await _connection.QueryAsync<Stock>(new CommandDefinition(
            SelectColumns + " WHERE LocationId = @locationId",
            new { locationId },
            cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<Stock>> GetByProductAsync(
        Guid productId, CancellationToken ct = default) =>
        (await _connection.QueryAsync<Stock>(new CommandDefinition(
            SelectColumns + " WHERE ProductId = @productId",
            new { productId },
            cancellationToken: ct))).AsList();

    // NULL-safe match on LotId + PalletId — passing NULL for either
    // matches a row that is itself NULL there, instead of the SQL
    // default "NULL = NULL → unknown → not matched".
    public Task<Stock?> GetByKeyAsync(StockKey key, CancellationToken ct = default) =>
        _connection.QuerySingleOrDefaultAsync<Stock?>(new CommandDefinition(
            SelectColumns + @"
            WHERE LocationId = @LocationId
              AND ProductId  = @ProductId
              AND ((@LotId    IS NULL AND LotId    IS NULL) OR LotId    = @LotId)
              AND ((@PalletId IS NULL AND PalletId IS NULL) OR PalletId = @PalletId)
              AND OwnerId    = @OwnerId
              AND UomId      = @UomId",
            new
            {
                key.LocationId,
                key.ProductId,
                key.LotId,
                key.PalletId,
                key.OwnerId,
                key.UomId,
            },
            cancellationToken: ct));

    // MERGE WITH (HOLDLOCK) is the single-statement atomic upsert SQL
    // Server endorses for this pattern: HOLDLOCK serializes concurrent
    // executions on the same key range, eliminating the classic
    // SELECT-then-INSERT race. NULL-safe key matching mirrors
    // GetByKeyAsync above.
    //
    // Wrapped in BEGIN TRAN so the MERGE and the matching
    // StockMovements INSERT (per ADR-014) commit together — if the
    // movement insert fails (e.g. CHECK constraint typo), the Stock
    // change rolls back too. SET XACT_ABORT ON ensures any
    // mid-batch failure aborts the whole transaction.
    //
    // OUTPUT INTO @merged captures the upserted row's Id (and the
    // columns the caller expects back) so the StockMovements INSERT
    // can reference it by StockId without a second SELECT.
    public Task<Stock> UpsertOnHandAsync(
        StockKey key,
        decimal quantityDelta,
        StockMovementContext movementCtx,
        CancellationToken ct = default) => GuardCapacity(() =>
        _connection.QuerySingleAsync<Stock>(new CommandDefinition(
            @"SET XACT_ABORT ON;
" + BaseUnitNormalize + @"
              BEGIN TRAN;
" + CapacityGuardPre + @"

              DECLARE @merged TABLE (
                  Id                UNIQUEIDENTIFIER,
                  LocationId        UNIQUEIDENTIFIER,
                  ProductId         UNIQUEIDENTIFIER,
                  LotId             UNIQUEIDENTIFIER NULL,
                  PalletId          UNIQUEIDENTIFIER NULL,
                  OwnerId           UNIQUEIDENTIFIER,
                  UomId             UNIQUEIDENTIFIER,
                  QuantityOnHand    DECIMAL(18,4),
                  QuantityAllocated DECIMAL(18,4),
                  LastMovementAt    DATETIME2 NULL,
                  CreatedAt         DATETIME2,
                  UpdatedAt         DATETIME2 NULL,
                  CreatedBy         UNIQUEIDENTIFIER NULL,
                  UpdatedBy         UNIQUEIDENTIFIER NULL,
                  Version           INT
              );

              MERGE inventory.Stock WITH (HOLDLOCK) AS target
              USING (
                  SELECT @LocationId AS LocationId,
                         @ProductId  AS ProductId,
                         @LotId      AS LotId,
                         @PalletId   AS PalletId,
                         @OwnerId    AS OwnerId,
                         @UomId      AS UomId
              ) AS src
              ON  target.LocationId = src.LocationId
              AND target.ProductId  = src.ProductId
              AND ((src.LotId    IS NULL AND target.LotId    IS NULL) OR target.LotId    = src.LotId)
              AND ((src.PalletId IS NULL AND target.PalletId IS NULL) OR target.PalletId = src.PalletId)
              AND target.OwnerId    = src.OwnerId
              AND target.UomId      = src.UomId
              WHEN MATCHED THEN
                  UPDATE SET
                      QuantityOnHand = target.QuantityOnHand + @d,
                      LastMovementAt = SYSUTCDATETIME(),
                      UpdatedAt      = SYSUTCDATETIME(),
                      UpdatedBy      = @PerformedBy,
                      Version        = target.Version + 1
              WHEN NOT MATCHED THEN
                  INSERT (LocationId, ProductId, LotId, PalletId, OwnerId, UomId,
                          QuantityOnHand, QuantityAllocated, LastMovementAt,
                          CreatedAt, CreatedBy)
                  VALUES (src.LocationId, src.ProductId, src.LotId, src.PalletId,
                          src.OwnerId, src.UomId,
                          @d, 0, SYSUTCDATETIME(),
                          SYSUTCDATETIME(), @PerformedBy)
              OUTPUT inserted.Id, inserted.LocationId, inserted.ProductId,
                     inserted.LotId, inserted.PalletId,
                     inserted.OwnerId, inserted.UomId,
                     inserted.QuantityOnHand, inserted.QuantityAllocated,
                     inserted.LastMovementAt,
                     inserted.CreatedAt, inserted.UpdatedAt,
                     inserted.CreatedBy, inserted.UpdatedBy,
                     inserted.Version
              INTO @merged;

              -- Movement row pairs with the Stock UPSERT, same TX. For
              -- UpsertOnHandAsync (Receive / future Adjust+), From is
              -- NULL and To is the merged row's location.
              INSERT INTO inventory.StockMovements
                  (StockId, MovementType, FromLocationId, ToLocationId,
                   QuantityDelta, UomId, OwnerId,
                   ReferenceType, ReferenceId, Notes, PerformedBy)
              SELECT m.Id, @MovementType, NULL, m.LocationId,
                     @d, m.UomId, m.OwnerId,
                     @ReferenceType, @ReferenceId, @Notes, @PerformedBy
              FROM @merged m;
" + CapacityGuardPost + @"
              COMMIT TRAN;

              SELECT * FROM @merged;",
            new
            {
                key.LocationId,
                key.ProductId,
                key.LotId,
                key.PalletId,
                key.OwnerId,
                key.UomId,
                Delta         = quantityDelta,
                MovementType  = movementCtx.MovementType.ToString(),
                ReferenceType = movementCtx.ReferenceType,
                ReferenceId   = movementCtx.ReferenceId,
                Notes         = movementCtx.Notes,
                PerformedBy   = movementCtx.PerformedBy,
                CapLoc        = key.LocationId,
                EnforceCap    = movementCtx.EnforceLocationCapacity && quantityDelta > 0,
            },
            cancellationToken: ct)));

    // Putaway / move primitive. The whole batch runs inside one
    // BEGIN...COMMIT TRAN with XACT_ABORT ON so a THROW (or any other
    // failure) rolls everything back automatically.
    //
    // The leading SELECT takes UPDLOCK + HOLDLOCK on the source row so
    // concurrent transfers from the same row serialise — the second
    // caller's SELECT waits for the first's COMMIT before reading
    // OnHand. The WHERE-checked UPDATE then provides a safety net even
    // for callers that bypass this method.
    public async Task<(Stock Source, Stock Destination)> TransferStockAsync(
        Guid fromStockId,
        Guid toLocationId,
        decimal quantity,
        StockMovementContext movementCtx,
        CancellationToken ct = default)
    {
        // Opened here -> closed again at the end, so a caller mixing this repo with another repo inside one
        // TransactionScope never has two enlisted connections open at once (that would promote to MSDTC).
        var openedHere = _connection.State != ConnectionState.Open;
        if (openedHere)
            (_connection as Microsoft.Data.SqlClient.SqlConnection)?.Open();

        // Two StockMovements rows pair with the source UPDATE +
        // destination MERGE — same transaction (per ADR-014). Both
        // share movementCtx's ReferenceType/ReferenceId so the pair
        // reconciles in reports.
        //
        // The source movement INSERT happens after the UPDATE (so
        // failed validation aborts before any movement row is
        // written). The destination movement INSERT consumes the
        // merged row's Id via OUTPUT INTO @destMerged.
        //
        // SET XACT_ABORT ON guarantees any THROW (50001/50002/50003)
        // or constraint violation rolls back BOTH Stock changes AND
        // BOTH movement rows.
        const string sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
" + CapacityGuardPre + @"
DECLARE @prodId    UNIQUEIDENTIFIER,
        @lotId     UNIQUEIDENTIFIER,
        @palletId  UNIQUEIDENTIFIER,
        @ownerId   UNIQUEIDENTIFIER,
        @uomId     UNIQUEIDENTIFIER,
        @currentQty DECIMAL(18, 4),
        @currentLoc UNIQUEIDENTIFIER;

SELECT @prodId   = ProductId,
       @lotId    = LotId,
       @palletId = PalletId,
       @ownerId  = OwnerId,
       @uomId    = UomId,
       @currentQty = QuantityOnHand,
       @currentLoc = LocationId
FROM inventory.Stock WITH (UPDLOCK, HOLDLOCK)
WHERE Id = @FromStockId;

IF @prodId IS NULL
    THROW 50001, 'Source stock row not found.', 1;

IF @currentLoc = @ToLocationId
    THROW 50003, 'Destination location must differ from source.', 1;

IF @currentQty < @Quantity
    THROW 50002, 'Insufficient quantity at source.', 1;

UPDATE inventory.Stock
SET QuantityOnHand = QuantityOnHand - @Quantity,
    LastMovementAt = SYSUTCDATETIME(),
    UpdatedAt      = SYSUTCDATETIME(),
    UpdatedBy      = @PerformedBy,
    Version        = Version + 1
WHERE Id = @FromStockId;

-- Source-side movement: signed -Quantity against @FromStockId.
INSERT INTO inventory.StockMovements
    (StockId, MovementType, FromLocationId, ToLocationId,
     QuantityDelta, UomId, OwnerId,
     ReferenceType, ReferenceId, Notes, PerformedBy)
VALUES
    (@FromStockId, @MovementType, @currentLoc, @ToLocationId,
     -@Quantity, @uomId, @ownerId,
     @ReferenceType, @ReferenceId, @Notes, @PerformedBy);

DECLARE @destMerged TABLE (
    Id      UNIQUEIDENTIFIER,
    UomId   UNIQUEIDENTIFIER,
    OwnerId UNIQUEIDENTIFIER
);

MERGE inventory.Stock WITH (HOLDLOCK) AS target
USING (SELECT @ToLocationId AS LocationId,
              @prodId       AS ProductId,
              @lotId        AS LotId,
              @palletId     AS PalletId,
              @ownerId      AS OwnerId,
              @uomId        AS UomId) AS src
ON  target.LocationId = src.LocationId
AND target.ProductId  = src.ProductId
AND ((src.LotId    IS NULL AND target.LotId    IS NULL) OR target.LotId    = src.LotId)
AND ((src.PalletId IS NULL AND target.PalletId IS NULL) OR target.PalletId = src.PalletId)
AND target.OwnerId    = src.OwnerId
AND target.UomId      = src.UomId
WHEN MATCHED THEN
    UPDATE SET
        QuantityOnHand = target.QuantityOnHand + @Quantity,
        LastMovementAt = SYSUTCDATETIME(),
        UpdatedAt      = SYSUTCDATETIME(),
        UpdatedBy      = @PerformedBy,
        Version        = target.Version + 1
WHEN NOT MATCHED THEN
    INSERT (LocationId, ProductId, LotId, PalletId, OwnerId, UomId,
            QuantityOnHand, QuantityAllocated, LastMovementAt,
            CreatedAt, CreatedBy)
    VALUES (src.LocationId, src.ProductId, src.LotId, src.PalletId,
            src.OwnerId, src.UomId,
            @Quantity, 0, SYSUTCDATETIME(),
            SYSUTCDATETIME(), @PerformedBy)
OUTPUT inserted.Id, inserted.UomId, inserted.OwnerId
INTO @destMerged;

-- Destination-side movement: signed +Quantity against the merged
-- (or just-created) destination StockId.
INSERT INTO inventory.StockMovements
    (StockId, MovementType, FromLocationId, ToLocationId,
     QuantityDelta, UomId, OwnerId,
     ReferenceType, ReferenceId, Notes, PerformedBy)
SELECT m.Id, @MovementType, @currentLoc, @ToLocationId,
       @Quantity, m.UomId, m.OwnerId,
       @ReferenceType, @ReferenceId, @Notes, @PerformedBy
FROM @destMerged m;
" + CapacityGuardPost + @"
COMMIT TRAN;

-- Source after the transfer.
SELECT Id, LocationId, ProductId, LotId, PalletId, OwnerId, UomId,
       QuantityOnHand, QuantityAllocated, LastMovementAt,
       CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Version
FROM inventory.Stock
WHERE Id = @FromStockId;

-- Destination after the transfer (matched on the captured 6-tuple).
SELECT Id, LocationId, ProductId, LotId, PalletId, OwnerId, UomId,
       QuantityOnHand, QuantityAllocated, LastMovementAt,
       CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Version
FROM inventory.Stock
WHERE LocationId = @ToLocationId
  AND ProductId  = @prodId
  AND ((LotId    IS NULL AND @lotId    IS NULL) OR LotId    = @lotId)
  AND ((PalletId IS NULL AND @palletId IS NULL) OR PalletId = @palletId)
  AND OwnerId    = @ownerId
  AND UomId      = @uomId;
";

        try
        {
        return await GuardCapacity(async () =>
        {
        using var multi = await _connection.QueryMultipleAsync(new CommandDefinition(
            sql,
            new
            {
                CapLoc        = toLocationId,
                EnforceCap    = movementCtx.EnforceLocationCapacity,
                FromStockId   = fromStockId,
                ToLocationId  = toLocationId,
                Quantity      = quantity,
                MovementType  = movementCtx.MovementType.ToString(),
                ReferenceType = movementCtx.ReferenceType,
                ReferenceId   = movementCtx.ReferenceId,
                Notes         = movementCtx.Notes,
                PerformedBy   = movementCtx.PerformedBy,
            },
            cancellationToken: ct));

        var source = await multi.ReadSingleAsync<Stock>();
        var destination = await multi.ReadSingleAsync<Stock>();
        return (source, destination);
        });
        }
        finally
        {
            if (openedHere) _connection.Close();
        }
    }

    public async Task<IReadOnlyList<Stock>> GetPositiveOnHandByWarehouseAsync(
        Guid warehouseId, Guid? locationFilter, CancellationToken ct = default)
    {
        // Stock has LocationId, not WarehouseId. Resolve warehouse via
        // Locations join. Filtering by IX_Stock_Location is fine because
        // the warehouse-narrow predicate is on Locations (which has
        // WarehouseId indexed via FK).
        const string sql = @"
SELECT s.Id, s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId,
       s.QuantityOnHand, s.QuantityAllocated, s.LastMovementAt,
       s.CreatedAt, s.UpdatedAt, s.CreatedBy, s.UpdatedBy, s.Version
FROM inventory.Stock s
JOIN master.Locations loc ON loc.Id = s.LocationId
WHERE loc.WarehouseId = @warehouseId
  AND (@locationFilter IS NULL OR s.LocationId = @locationFilter)
  AND s.QuantityOnHand > 0
ORDER BY loc.Code, s.ProductId;";

        var rows = await _connection.QueryAsync<Stock>(new CommandDefinition(
            sql, new { warehouseId, locationFilter }, cancellationToken: ct));
        return rows.AsList();
    }

    public Task<IReadOnlyList<Stock>> GetAllocationCandidatesAsync(
        Guid warehouseId,
        Guid productId,
        Guid ownerId,
        Guid uomId,
        DateOnly? minExpiryDate = null,
        CancellationToken ct = default) =>
        GetAllocationCandidatesAsync(warehouseId, productId, ownerId, uomId, minExpiryDate, new Dictionary<string, string>(), ct);

    public async Task<IReadOnlyList<Stock>> GetAllocationCandidatesAsync(
        Guid warehouseId,
        Guid productId,
        Guid ownerId,
        Guid uomId,
        DateOnly? minExpiryDate,
        IReadOnlyDictionary<string, string> lotCriteria,
        CancellationToken ct = default)
    {
        // Available = OnHand - Allocated > 0, and the stock must be allocatable (Phase 1
        // "stock status"): bin Active + IsActive, zone not Quarantine / Transit, lot Active
        // and not expiring before @minExpiry (today + the policy's min remaining shelf life).
        // Seek on IX_Stock_AllocPool (ProductId, OwnerId, UomId) WHERE OnHand > 0; locations,
        // zones and lots are PK lookups. Sort CreatedAt ASC = FIFO default; FEFO re-sorts.
        // Lot criteria (order line Lot1 = x AND Lot2 = y ...): whitelisted column names, values as parameters.
        var (lotSql, lotParams) = LotCriteria.ToSql(lotCriteria);
        var sql = @"
SELECT s.Id, s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId,
       s.QuantityOnHand, s.QuantityAllocated, s.LastMovementAt,
       s.CreatedAt, s.UpdatedAt, s.CreatedBy, s.UpdatedBy, s.Version
FROM inventory.Stock s
JOIN master.Locations loc ON loc.Id = s.LocationId
JOIN master.Zones z ON z.Id = loc.ZoneId
LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
LEFT JOIN inventory.Pallets lpn ON lpn.Id = s.PalletId
LEFT JOIN inventory.Pallets lpnp ON lpnp.Id = lpn.ParentPalletId
WHERE loc.WarehouseId = @warehouseId
  AND s.ProductId     = @productId
  AND s.OwnerId       = @ownerId
  AND s.UomId         = @uomId
  AND s.QuantityOnHand > 0
  AND (s.QuantityOnHand - s.QuantityAllocated) > 0
  AND loc.IsActive = 1 AND loc.Status = 'Active'
  AND z.Type NOT IN ('Quarantine', 'Transit')
  AND (s.PalletId IS NULL OR (lpn.Status NOT IN ('Hold', 'Damaged') AND (lpnp.Id IS NULL OR lpnp.Status NOT IN ('Hold', 'Damaged'))))
  AND (s.LotId IS NULL OR (lot.Status = 'Active'
       AND (lot.ExpiryDate IS NULL OR @minExpiry IS NULL OR lot.ExpiryDate >= @minExpiry)))" +
            (lotSql.Length == 0 ? "" : "\n  AND s.LotId IS NOT NULL" + lotSql) + @"
ORDER BY s.CreatedAt;";

        var p = new DynamicParameters(new { warehouseId, productId, ownerId, uomId, minExpiry = minExpiryDate });
        foreach (var (k, v) in lotParams) p.Add(k, v);
        var rows = await _connection.QueryAsync<Stock>(new CommandDefinition(sql, p, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyDictionary<Guid, LotDates>> GetLotDatesAsync(
        IReadOnlyCollection<Guid> lotIds, CancellationToken ct = default)
    {
        if (lotIds.Count == 0) return new Dictionary<Guid, LotDates>();
        var rows = await _connection.QueryAsync<LotDatesRow>(new CommandDefinition(
            "SELECT Id, ExpiryDate, ReceivedDate, ManufactureDate FROM inventory.Lots WHERE Id IN @ids;",
            new { ids = lotIds.Distinct().ToArray() }, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => new LotDates(
            r.ExpiryDate is { } e ? DateOnly.FromDateTime(e) : null,
            r.ReceivedDate is { } rc ? DateOnly.FromDateTime(rc) : null,
            r.ManufactureDate is { } m ? DateOnly.FromDateTime(m) : null));
    }

    private sealed class LotDatesRow
    {
        public Guid Id { get; set; }
        public DateTime? ExpiryDate { get; set; }
        public DateTime? ReceivedDate { get; set; }
        public DateTime? ManufactureDate { get; set; }
    }

    // Phase 1 allocation locking. sp_getapplock with LockOwner = Transaction: the caller
    // must be inside a TransactionScope; locks are released when it commits / rolls back.
    // Callers pass resources in a stable sorted order so two allocators never deadlock.
    public async Task AcquireAppLocksAsync(
        IReadOnlyList<string> resources, int timeoutMs = 15000, CancellationToken ct = default)
    {
        foreach (var res in resources)
        {
            try
            {
                await _connection.ExecuteAsync(new CommandDefinition(@"
DECLARE @r INT;
EXEC @r = sys.sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeoutMs;
IF @r < 0 THROW 50020, 'Another allocation for the same order or items is still running. Please try again.', 1;",
                    new { res, timeoutMs }, cancellationToken: ct));
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == AllocationBusyException.ErrorNumber)
            {
                throw new AllocationBusyException(ex.Message, ex);
            }
        }
    }

    public Task AdjustQuantityAllocatedAsync(
        Guid stockId,
        decimal delta,
        Guid? userId,
        CancellationToken ct = default) =>
        _connection.ExecuteAsync(new CommandDefinition(
            @"UPDATE inventory.Stock
              SET QuantityAllocated = QuantityAllocated + @Delta,
                  UpdatedAt         = SYSUTCDATETIME(),
                  UpdatedBy         = @UserId,
                  Version           = Version + 1
              WHERE Id = @StockId;",
            new { StockId = stockId, Delta = delta, UserId = userId },
            cancellationToken: ct));

    public async Task<IReadOnlyList<LocateItemRow>> GetItemViewAsync(
        Guid productId, CancellationToken ct = default)
    {
        // Per-product multi-location projection. LEFT JOIN Lots +
        // Pallets so non-lot/pallet products still render. LotAgeDays
        // via DATEDIFF — server-computed for stable rendering across
        // operator devices (no client clock skew). Sort by Lot.ExpiryDate
        // ASC (FEFO awareness), then LocationCode for stable order.
        const string sql = @"
SELECT
    s.Id              AS StockId,
    s.QuantityOnHand,
    s.QuantityAllocated,
    s.LocationId,
    loc.Code          AS LocationCode,
    z.Code            AS ZoneCode,
    z.Type            AS ZoneType,
    o.Code            AS OwnerCode,
    s.LotId,
    lot.LotNumber     AS LotNumber,
    CASE WHEN lot.ReceivedDate IS NULL THEN NULL
         ELSE DATEDIFF(day, lot.ReceivedDate, GETUTCDATE())
    END               AS LotAgeDays,
    CAST(lot.ExpiryDate AS DATETIME2) AS ExpiryDate,
    s.PalletId,
    pal.PalletNumber  AS PalletNumber,
    u.Code            AS UomCode,
    s.CreatedAt
FROM inventory.Stock s
JOIN master.Locations loc ON loc.Id = s.LocationId
JOIN master.Zones     z   ON z.Id   = loc.ZoneId
JOIN master.Owners    o   ON o.Id   = s.OwnerId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots    lot ON lot.Id = s.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = s.PalletId
WHERE s.ProductId = @productId
  AND s.QuantityOnHand > 0
ORDER BY
    CASE WHEN lot.ExpiryDate IS NULL THEN 1 ELSE 0 END,
    lot.ExpiryDate ASC,
    loc.Code ASC;";

        var rows = await _connection.QueryAsync<LocateItemRow>(new CommandDefinition(
            sql, new { productId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<LocateLocationRow>> GetLocationViewAsync(
        Guid locationId, CancellationToken ct = default)
    {
        // Per-location multi-item projection. Same JOIN backbone but
        // emphasises product metadata (Code + Name) instead of
        // location. Sort by ProductCode for stable order.
        const string sql = @"
SELECT
    s.Id              AS StockId,
    s.QuantityOnHand,
    s.QuantityAllocated,
    s.ProductId,
    p.Code            AS ProductCode,
    p.Name            AS ProductName,
    o.Code            AS OwnerCode,
    s.LotId,
    lot.LotNumber     AS LotNumber,
    CASE WHEN lot.ReceivedDate IS NULL THEN NULL
         ELSE DATEDIFF(day, lot.ReceivedDate, GETUTCDATE())
    END               AS LotAgeDays,
    CAST(lot.ExpiryDate AS DATETIME2) AS ExpiryDate,
    s.PalletId,
    pal.PalletNumber  AS PalletNumber,
    u.Code            AS UomCode,
    s.CreatedAt
FROM inventory.Stock s
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.Owners   o ON o.Id = s.OwnerId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots    lot ON lot.Id = s.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = s.PalletId
WHERE s.LocationId   = @locationId
  AND s.QuantityOnHand > 0
ORDER BY p.Code ASC;";

        var rows = await _connection.QueryAsync<LocateLocationRow>(new CommandDefinition(
            sql, new { locationId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<PutawayQueueRow>> GetPutawayQueueAsync(
        Guid warehouseId, CancellationToken ct = default)
    {
        // Stock at locations whose Zone.Type IN ('Receiving','Staging')
        // with positive OnHand. JOINs cover natural-key code rendering
        // for the per-card view. LEFT JOINs on Lots + Pallets so non-
        // lot/pallet products still render. CreatedAt ASC = FIFO oldest
        // first (operator clears the backlog).
        const string sql = @"
SELECT
    s.Id              AS StockId,
    s.QuantityOnHand,
    s.LocationId,
    loc.Code          AS LocationCode,
    z.Type            AS ZoneType,
    s.ProductId,
    p.Code            AS ProductCode,
    p.Name            AS ProductName,
    p.TrackingMethod,
    s.OwnerId,
    o.Code            AS OwnerCode,
    s.LotId,
    lot.LotNumber     AS LotNumber,
    s.PalletId,
    pal.PalletNumber  AS PalletNumber,
    s.UomId,
    u.Code            AS UomCode,
    s.LastMovementAt,
    s.CreatedAt
FROM inventory.Stock s
JOIN master.Locations loc ON loc.Id = s.LocationId
JOIN master.Zones     z   ON z.Id   = loc.ZoneId
JOIN master.Products  p   ON p.Id   = s.ProductId
JOIN master.Owners    o   ON o.Id   = s.OwnerId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots    lot ON lot.Id = s.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = s.PalletId
WHERE loc.WarehouseId = @warehouseId
  AND z.Type IN ('Receiving', 'Staging')
  AND s.QuantityOnHand > 0
ORDER BY s.CreatedAt;";

        var rows = await _connection.QueryAsync<PutawayQueueRow>(new CommandDefinition(
            sql, new { warehouseId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<SuggestedLocationResult?> GetSuggestedPutawayLocationAsync(
        Guid warehouseId, Guid productId, CancellationToken ct = default)
    {
        // Storage-zone candidates only (Active/IsActive). LEFT JOIN to
        // an aggregate counting same-product Stock rows already at the
        // location (the cluster-picks heuristic). Order: same-product
        // count DESC > BinRank ASC > IsPickface ASC. TOP 1 = winner.
        // Capacity-aware tie-break is a TD (no per-location current
        // load vs max comparison without product-volume data).
        const string sql = @"
WITH same_product AS (
    SELECT LocationId, COUNT(*) AS Cnt
    FROM inventory.Stock
    WHERE ProductId = @productId AND QuantityOnHand > 0
    GROUP BY LocationId
)
SELECT TOP (1)
    loc.Id        AS LocationId,
    loc.Code      AS LocationCode,
    z.Code        AS ZoneCode,
    z.Name        AS ZoneName,
    loc.BinRank,
    loc.IsPickface,
    ISNULL(sp.Cnt, 0) AS SameProductRowCount
FROM master.Locations loc
JOIN master.Zones z ON z.Id = loc.ZoneId
LEFT JOIN same_product sp ON sp.LocationId = loc.Id
WHERE loc.WarehouseId = @warehouseId
  AND z.Type     = 'Storage'
  AND loc.IsActive = 1
  AND loc.Status   = 'Active'
ORDER BY ISNULL(sp.Cnt, 0) DESC, loc.BinRank ASC,
         CASE WHEN loc.IsPickface = 1 THEN 1 ELSE 0 END ASC,
         loc.Code ASC;";

        var hit = await _connection.QuerySingleOrDefaultAsync<dynamic>(new CommandDefinition(
            sql, new { warehouseId, productId }, cancellationToken: ct));
        if (hit is null) return null;

        var reasons = new List<string>();
        int sameCount = (int)hit.SameProductRowCount;
        int? binRank = (int?)hit.BinRank;
        bool isPickface = (bool)hit.IsPickface;

        if (sameCount > 0)
            reasons.Add($"Same product nearby ({sameCount} stock row{(sameCount == 1 ? "" : "s")})");
        if (binRank is { } rank && rank < 50)
            reasons.Add($"Low bin rank ({rank})");
        if (isPickface)
            reasons.Add("Pick face (last-resort target)");
        if (reasons.Count == 0)
            reasons.Add("Available storage location");

        return new SuggestedLocationResult(
            LocationId: (Guid)hit.LocationId,
            LocationCode: (string)hit.LocationCode,
            ZoneCode: (string)hit.ZoneCode,
            ZoneName: (string)hit.ZoneName,
            BinRank: binRank,
            IsPickface: isPickface,
            SameProductRowCount: sameCount,
            Reasons: reasons);
    }
}
