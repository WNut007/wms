using System.Data;
using System.Text.Json;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace WMS.DAL.Repositories.Oms;

// Carriers for off-platform orders and COD money (shipping.*). Owner-facing reads
// filter by OwnerId; carrier accounts / rules with OwnerId NULL serve every Owner.
internal sealed partial class ShippingRepository : IShippingRepository
{
    private readonly IDbConnection _db;
    public ShippingRepository(IDbConnection db) => _db = db;

    // ---------------- accounts + rules ----------------

    public async Task<IReadOnlyList<CarrierRow>> GetCarriersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<CarrierRow>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Carriers WHERE IsActive = 1 ORDER BY ISNULL(DisplayOrder, 999), Name",
            cancellationToken: ct))).AsList();

    private const string AccountSelect = @"
        SELECT a.Id, a.CarrierId, c.Code AS CarrierCode, c.Name AS CarrierName, a.OwnerId, o.Name AS OwnerName,
               a.AccountCode, a.AccountName, CAST(CASE WHEN a.CredentialsEncrypted IS NULL THEN 0 ELSE 1 END AS BIT) AS HasCredentials,
               a.CodEnabled, a.CodRemitTo, a.IsDefault, a.IsActive, a.Version
        FROM shipping.CarrierAccounts a
        JOIN master.Carriers c ON c.Id = a.CarrierId
        LEFT JOIN master.Owners o ON o.Id = a.OwnerId";

    // ownerId: that Owner's accounts plus the shared ones (OwnerId NULL).
    public async Task<IReadOnlyList<CarrierAccountRow>> GetAccountsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<CarrierAccountRow>(new CommandDefinition(
            AccountSelect + " WHERE a.OwnerId = @ownerId OR a.OwnerId IS NULL ORDER BY a.IsActive DESC, CASE WHEN a.OwnerId IS NULL THEN 1 ELSE 0 END, a.AccountName",
            new { ownerId }, cancellationToken: ct))).AsList();

    public Task<CarrierAccountRow?> GetAccountAsync(Guid ownerId, Guid accountId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<CarrierAccountRow?>(new CommandDefinition(
            AccountSelect + " WHERE a.Id = @accountId AND (a.OwnerId = @ownerId OR a.OwnerId IS NULL)",
            new { ownerId, accountId }, cancellationToken: ct));

    public async Task<Guid> SaveAccountAsync(CarrierAccountSave s, Guid? userId, CancellationToken ct = default)
    {
        var id = s.Id ?? Guid.NewGuid();
        await InTxAsync(async tx =>
        {
            if (s.IsDefault)   // one default per scope (Owner or shared)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE shipping.CarrierAccounts SET IsDefault = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE IsDefault = 1 AND Id <> @id AND ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId)",
                    new { id, ownerId = s.OwnerId, userId }, tx, cancellationToken: ct));
            var p = new
            {
                id, s.CarrierId, s.OwnerId, AccountCode = s.AccountCode.Trim(), AccountName = s.AccountName.Trim(), s.CodEnabled,
                s.CodRemitTo, s.IsDefault, s.IsActive, cred = s.CredentialsEncrypted, clear = s.ClearCredentials, userId,
            };
            if (s.Id is null)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO shipping.CarrierAccounts (Id, CarrierId, OwnerId, AccountCode, AccountName, CredentialsEncrypted,
                                                           CodEnabled, CodRemitTo, IsDefault, IsActive, CreatedBy)
                      VALUES (@id, @CarrierId, @OwnerId, @AccountCode, @AccountName, @cred, @CodEnabled, @CodRemitTo, @IsDefault, @IsActive, @userId)",
                    p, tx, cancellationToken: ct));
            else
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE shipping.CarrierAccounts
                      SET CarrierId = @CarrierId, AccountCode = @AccountCode, AccountName = @AccountName,
                          CredentialsEncrypted = CASE WHEN @clear = 1 THEN NULL ELSE COALESCE(@cred, CredentialsEncrypted) END,
                          CodEnabled = @CodEnabled, CodRemitTo = @CodRemitTo, IsDefault = @IsDefault, IsActive = @IsActive,
                          UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE Id = @id AND ((@OwnerId IS NULL AND OwnerId IS NULL) OR OwnerId = @OwnerId)",
                    p, tx, cancellationToken: ct));
            return 0;
        }, ct);
        return id;
    }

    public async Task<bool> AccountCodeTakenAsync(Guid carrierId, string accountCode, Guid? exceptId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM shipping.CarrierAccounts WHERE CarrierId = @carrierId AND AccountCode = @accountCode AND (@exceptId IS NULL OR Id <> @exceptId)",
            new { carrierId, accountCode = accountCode.Trim(), exceptId }, cancellationToken: ct)) > 0;

    public async Task<IReadOnlyList<CarrierRuleRow>> GetRulesAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<CarrierRuleRow>(new CommandDefinition(
            @"SELECT r.Id, r.OwnerId, r.Priority, r.Province, r.PostalCodeFrom, r.PostalCodeTo, r.WeightFromKg, r.WeightToKg,
                     r.IsCod, r.Strategy, r.CarrierAccountId, a.AccountName, r.IsActive
              FROM shipping.CarrierSelectionRules r
              LEFT JOIN shipping.CarrierAccounts a ON a.Id = r.CarrierAccountId
              WHERE r.OwnerId = @ownerId OR r.OwnerId IS NULL
              ORDER BY CASE WHEN r.OwnerId IS NULL THEN 1 ELSE 0 END, r.Priority, r.CreatedAt",
            new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<Guid> SaveRuleAsync(CarrierRuleSave s, Guid? userId, CancellationToken ct = default)
    {
        var id = s.Id ?? Guid.NewGuid();
        var p = new { id, s.OwnerId, s.Priority, s.Province, s.PostalCodeFrom, s.PostalCodeTo, s.WeightFromKg, s.WeightToKg, s.IsCod, s.CarrierAccountId, s.IsActive, userId };
        if (s.Id is null)
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO shipping.CarrierSelectionRules (Id, OwnerId, Priority, Province, PostalCodeFrom, PostalCodeTo,
                         WeightFromKg, WeightToKg, IsCod, Strategy, CarrierAccountId, IsActive, CreatedBy)
                  VALUES (@id, @OwnerId, @Priority, @Province, @PostalCodeFrom, @PostalCodeTo, @WeightFromKg, @WeightToKg, @IsCod,
                          'FixedCarrier', @CarrierAccountId, @IsActive, @userId)", p, cancellationToken: ct));
        else
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE shipping.CarrierSelectionRules
                  SET Priority = @Priority, Province = @Province, PostalCodeFrom = @PostalCodeFrom, PostalCodeTo = @PostalCodeTo,
                      WeightFromKg = @WeightFromKg, WeightToKg = @WeightToKg, IsCod = @IsCod, CarrierAccountId = @CarrierAccountId,
                      IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @id AND ((@OwnerId IS NULL AND OwnerId IS NULL) OR OwnerId = @OwnerId)", p, cancellationToken: ct));
        return id;
    }

    public async Task<bool> DeleteRuleAsync(Guid? ownerId, Guid ruleId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            "DELETE FROM shipping.CarrierSelectionRules WHERE Id = @ruleId AND ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId)",
            new { ownerId, ruleId }, cancellationToken: ct)) == 1;

    // ---------------- booking ----------------

    // Off-platform carrier orders that WMS accepted and that have no parcel / job yet.
    public Task<int> EnqueueCarrierLabelJobsAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO integration.OutboundJobs (ShopId, JobType, EntityType, EntityId, IdempotencyKey, Priority, MaxAttempts)
              SELECT co.ShopId, 'RequestCarrierLabel', 'FulfillmentOrder', fo.Id, 'carrier:' + CONVERT(VARCHAR(36), fo.Id), 50, 20
              FROM oms.FulfillmentOrders fo
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              WHERE fo.SalesOrderId IS NOT NULL
                AND fo.DeliveryMethod = 'Carrier'
                AND fo.Status IN ('SentToWms', 'Allocated', 'Picking', 'Packed', 'ReadyToShip')
                AND NOT EXISTS (SELECT 1 FROM shipping.Parcels p WHERE p.FulfillmentOrderId = fo.Id AND p.Status <> 'Cancelled')
                AND NOT EXISTS (SELECT 1 FROM integration.OutboundJobs j WHERE j.IdempotencyKey = 'carrier:' + CONVERT(VARCHAR(36), fo.Id));",
            cancellationToken: ct));

    public Task<CarrierLabelContext?> GetLabelContextAsync(Guid fulfillmentOrderId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<CarrierLabelContext?>(new CommandDefinition(
            @"SELECT fo.Id AS FulfillmentOrderId, fo.FulfillmentNumber, fo.Status AS FulfillmentStatus, fo.OwnerId,
                     co.Id AS ChannelOrderId, co.ExternalOrderNumber, fo.WarehouseId, w.Name AS WarehouseName, w.Address AS WarehouseAddress,
                     fo.CodAmount, co.RecipientName, co.RecipientPhone, co.AddressLine, co.SubDistrict, co.District, co.Province, co.PostalCode,
                     wt.WeightKg, wt.ItemCount,
                     p.Id AS ParcelId, p.TrackingNumber, p.CarrierAccountId
              FROM oms.FulfillmentOrders fo
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              JOIN master.Warehouses w ON w.Id = fo.WarehouseId
              OUTER APPLY (SELECT SUM(l.WeightKg) AS WeightKg, CAST(SUM(fl.Quantity) AS INT) AS ItemCount
                           FROM (SELECT ChannelOrderLineId, SUM(Quantity) AS Quantity FROM oms.FulfillmentOrderLines
                                 WHERE FulfillmentOrderId = fo.Id GROUP BY ChannelOrderLineId) fl
                           JOIN oms.ChannelOrderLines l ON l.Id = fl.ChannelOrderLineId) wt
              OUTER APPLY (SELECT TOP (1) * FROM shipping.Parcels x
                           WHERE x.FulfillmentOrderId = fo.Id AND x.Status <> 'Cancelled' ORDER BY x.CreatedAt) p
              WHERE fo.Id = @fulfillmentOrderId",
            new { fulfillmentOrderId }, cancellationToken: ct));

    public async Task<IReadOnlyList<CarrierAccountRow>> GetSelectableAccountsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<CarrierAccountRow>(new CommandDefinition(
            AccountSelect + " WHERE a.IsActive = 1 AND (a.OwnerId = @ownerId OR a.OwnerId IS NULL)",
            new { ownerId }, cancellationToken: ct))).AsList();

    public Task<CarrierAccountSecret?> GetAccountSecretAsync(Guid accountId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<CarrierAccountSecret?>(new CommandDefinition(
            @"SELECT a.Id, c.Code AS CarrierCode, c.Name AS CarrierName, a.CarrierId, a.CredentialsEncrypted, a.CodRemitTo
              FROM shipping.CarrierAccounts a JOIN master.Carriers c ON c.Id = a.CarrierId WHERE a.Id = @accountId",
            new { accountId }, cancellationToken: ct));

    // One parcel per fulfilment order (idempotent) and, for COD, its CodCollections row, in one transaction.
    public Task<Guid> CreateCarrierParcelAsync(CarrierParcelCreate c, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var existing = await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                @"SELECT TOP (1) Id FROM shipping.Parcels WITH (UPDLOCK, HOLDLOCK)
                  WHERE FulfillmentOrderId = @FulfillmentOrderId AND Status <> 'Cancelled' ORDER BY CreatedAt",
                c, tx, cancellationToken: ct));
            if (existing is { } id) return id;
            var newId = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO shipping.Parcels
                    (Id, ParcelNumber, FulfillmentOrderId, LabelSource, CarrierId, CarrierAccountId, CarrierNameText,
                     WeightKg, LabelStatus, LabelRequestedAt, Status, CodAmount)
                  SELECT @newId, LEFT(fo.FulfillmentNumber + '-' + CAST((SELECT COUNT(*) + 1 FROM shipping.Parcels x WHERE x.FulfillmentOrderId = fo.Id) AS VARCHAR(5)), 50),
                         fo.Id, 'Carrier', @CarrierId, @CarrierAccountId, LEFT(@CarrierName, 100),
                         @WeightKg, 'Requested', SYSUTCDATETIME(), 'Created', @CodAmount
                  FROM oms.FulfillmentOrders fo WHERE fo.Id = @FulfillmentOrderId;
                  IF @CodAmount > 0
                      INSERT INTO shipping.CodCollections (ParcelId, OwnerId, RemitTo, AmountDue, Status)
                      SELECT @newId, fo.OwnerId, @CodRemitTo, @CodAmount, 'Pending'
                      FROM oms.FulfillmentOrders fo WHERE fo.Id = @FulfillmentOrderId;",
                new { newId, c.FulfillmentOrderId, c.CarrierId, c.CarrierAccountId, c.CarrierName, c.WeightKg, c.CodAmount, c.CodRemitTo },
                tx, cancellationToken: ct));
            return newId;
        }, ct);

    // tracking null: carrier without an API, our own printable label; the tracking number is keyed later.
    public Task SetCarrierParcelBookedAsync(Guid parcelId, string? trackingNumber, decimal? shippingCost, Guid? labelFileId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels
              SET TrackingNumber = COALESCE(@trackingNumber, TrackingNumber), ShippingCost = COALESCE(@shippingCost, ShippingCost),
                  LabelFileId = COALESCE(@labelFileId, LabelFileId), LabelStatus = 'Ready',
                  Status = CASE WHEN Status = 'Created' THEN 'LabelReady' ELSE Status END,
                  UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @parcelId",
            new { parcelId, trackingNumber = trackingNumber?.Trim(), shippingCost, labelFileId }, cancellationToken: ct));

    public Task SetCarrierParcelFailedAsync(Guid fulfillmentOrderId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels SET LabelStatus = 'Failed', UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE FulfillmentOrderId = @fulfillmentOrderId AND LabelSource = 'Carrier' AND LabelStatus <> 'Ready' AND Status <> 'Cancelled'",
            new { fulfillmentOrderId }, cancellationToken: ct));

    // WMS shipped / delivered / cancelled → carrier parcels follow; COD follows its parcel.
    public Task<int> SyncCarrierParcelsAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE p SET Status = 'HandedOver', HandedOverAt = COALESCE(p.HandedOverAt, fo.ShippedAt, SYSUTCDATETIME()),
                         UpdatedAt = SYSUTCDATETIME(), Version = p.Version + 1
              FROM shipping.Parcels p JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              WHERE p.LabelSource = 'Carrier' AND p.Status IN ('Created', 'LabelReady') AND fo.Status IN ('Shipped', 'Delivered');

              UPDATE p SET Status = 'Cancelled', LabelStatus = CASE WHEN p.LabelStatus = 'Ready' THEN 'Cancelled' ELSE p.LabelStatus END,
                         UpdatedAt = SYSUTCDATETIME(), Version = p.Version + 1
              FROM shipping.Parcels p JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              WHERE p.LabelSource = 'Carrier' AND p.Status IN ('Created', 'LabelReady') AND fo.Status = 'Cancelled';

              UPDATE c SET Status = 'Collected', AmountCollected = COALESCE(c.AmountCollected, c.AmountDue),
                         CollectedAt = COALESCE(c.CollectedAt, p.DeliveredAt, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME(), Version = c.Version + 1
              FROM shipping.CodCollections c JOIN shipping.Parcels p ON p.Id = c.ParcelId
              WHERE c.Status = 'Pending' AND p.Status = 'Delivered';

              UPDATE c SET Status = 'NotCollected', UpdatedAt = SYSUTCDATETIME(), Version = c.Version + 1
              FROM shipping.CodCollections c JOIN shipping.Parcels p ON p.Id = c.ParcelId
              WHERE c.Status = 'Pending' AND p.Status IN ('ReturnedToSender', 'Lost', 'Cancelled');",
            cancellationToken: ct));

    public async Task<IReadOnlyList<CarrierParcelToTrack>> GetCarrierParcelsToTrackAsync(DateTime checkedBefore, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<CarrierParcelToTrack>(new CommandDefinition(
            @"SELECT TOP (@top) p.Id, p.TrackingNumber, p.CarrierAccountId
              FROM shipping.Parcels p
              WHERE p.LabelSource = 'Carrier' AND p.TrackingNumber IS NOT NULL AND p.CarrierAccountId IS NOT NULL
                AND p.Status IN ('LabelReady', 'HandedOver', 'InTransit', 'Returning')
                AND COALESCE(p.UpdatedAt, p.CreatedAt) < @checkedBefore
              ORDER BY COALESCE(p.UpdatedAt, p.CreatedAt)",
            new { checkedBefore, top }, cancellationToken: ct))).AsList();

    // Operator update for a carrier without an API: tracking number and / or a status.
    public async Task<bool> UpdateCarrierParcelAsync(Guid ownerId, Guid parcelId, string? trackingNumber, string? status, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE p
              SET TrackingNumber = COALESCE(@trackingNumber, p.TrackingNumber),
                  Status = CASE WHEN @status IS NULL THEN p.Status ELSE @status END,
                  HandedOverAt = CASE WHEN @status IN ('HandedOver', 'InTransit', 'Delivered') THEN COALESCE(p.HandedOverAt, SYSUTCDATETIME()) ELSE p.HandedOverAt END,
                  DeliveredAt = CASE WHEN @status = 'Delivered' THEN COALESCE(p.DeliveredAt, SYSUTCDATETIME()) ELSE p.DeliveredAt END,
                  UpdatedAt = SYSUTCDATETIME(), Version = p.Version + 1
              FROM shipping.Parcels p
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              WHERE p.Id = @parcelId AND fo.OwnerId = @ownerId AND p.LabelSource = 'Carrier'
                AND p.Status NOT IN ('Delivered', 'ReturnedToSender', 'Lost', 'Cancelled')",
            new { ownerId, parcelId, trackingNumber = string.IsNullOrWhiteSpace(trackingNumber) ? null : trackingNumber.Trim(), status },
            cancellationToken: ct)) == 1;

    // ---------------- COD ----------------

    private const string CodSelect = @"
        SELECT c.Id, c.ParcelId, p.ParcelNumber, p.TrackingNumber, p.CarrierNameText AS CarrierName, p.Status AS ParcelStatus,
               co.Id AS ChannelOrderId, co.ExternalOrderNumber AS OrderNumber, co.RecipientName, c.RemitTo,
               c.AmountDue, c.AmountCollected, c.Status, c.CollectedAt, p.HandedOverAt, r.RemittanceRef, c.CreatedAt
        FROM shipping.CodCollections c
        JOIN shipping.Parcels p ON p.Id = c.ParcelId
        JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
        JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
        LEFT JOIN shipping.CarrierRemittances r ON r.Id = c.CarrierRemittanceId";

    public async Task<IReadOnlyList<CodRow>> GetCodAsync(CodFilter f, CancellationToken ct = default)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return (await _db.QueryAsync<CodRow>(new CommandDefinition(
            CodSelect.Replace("SELECT c.Id", "SELECT TOP (@top) c.Id") + @"
              WHERE c.OwnerId = @OwnerId AND (@Status IS NULL OR c.Status = @Status)
                AND (@search IS NULL OR p.TrackingNumber = @search OR co.ExternalOrderNumber = @search
                     OR p.ParcelNumber = @search OR co.RecipientName LIKE @like)
              ORDER BY c.CreatedAt DESC",
            new { f.OwnerId, f.Status, search, like = search is null ? null : "%" + search + "%", top = Math.Clamp(f.Top, 1, 1000) },
            cancellationToken: ct))).AsList();
    }

    public Task<CodSummary> GetCodSummaryAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleAsync<CodSummary>(new CommandDefinition(
            @"SELECT ISNULL(SUM(CASE WHEN Status = 'Pending' THEN 1 END), 0) AS Pending,
                     ISNULL(SUM(CASE WHEN Status = 'Pending' THEN AmountDue END), 0) AS PendingAmount,
                     ISNULL(SUM(CASE WHEN Status = 'Collected' THEN 1 END), 0) AS Collected,
                     ISNULL(SUM(CASE WHEN Status = 'Collected' THEN COALESCE(AmountCollected, AmountDue) END), 0) AS CollectedAmount,
                     ISNULL(SUM(CASE WHEN Status = 'Remitted' THEN 1 END), 0) AS Remitted,
                     ISNULL(SUM(CASE WHEN Status = 'Remitted' THEN COALESCE(AmountCollected, AmountDue) END), 0) AS RemittedAmount,
                     ISNULL(SUM(CASE WHEN Status = 'NotCollected' THEN 1 END), 0) AS NotCollected,
                     ISNULL(SUM(CASE WHEN Status = 'Disputed' THEN 1 END), 0) AS Disputed
              FROM shipping.CodCollections WHERE OwnerId = @ownerId",
            new { ownerId }, cancellationToken: ct));

    public async Task<IReadOnlyList<RemittanceRow>> GetRemittancesAsync(Guid ownerId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<RemittanceRow>(new CommandDefinition(
            @"SELECT TOP (@top) r.Id, a.AccountName, r.RemittanceRef, r.RemittedAt, r.TotalAmount, r.Status, r.CreatedAt,
                     (SELECT COUNT(*) FROM shipping.CarrierRemittanceLines l WHERE l.CarrierRemittanceId = r.Id) AS Lines,
                     (SELECT COUNT(*) FROM shipping.CarrierRemittanceLines l WHERE l.CarrierRemittanceId = r.Id AND l.MatchStatus = 'Matched') AS Matched
              FROM shipping.CarrierRemittances r
              JOIN shipping.CarrierAccounts a ON a.Id = r.CarrierAccountId
              WHERE a.OwnerId = @ownerId OR a.OwnerId IS NULL
              ORDER BY r.CreatedAt DESC",
            new { ownerId, top }, cancellationToken: ct))).AsList();

    public async Task<bool> RemittanceExistsAsync(Guid accountId, string remittanceRef, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM shipping.CarrierRemittances WHERE CarrierAccountId = @accountId AND RemittanceRef = @remittanceRef",
            new { accountId, remittanceRef }, cancellationToken: ct)) > 0;

    // A carrier's COD statement: matched by tracking number against parcels of that account (all Owners: the
    // statement is the operator's). Exact amount → Remitted; a different amount → Disputed; unknown → NotFound.
    public Task<IReadOnlyList<RemittanceLineResult>> ImportRemittanceAsync(
        Guid accountId, string remittanceRef, DateTime remittedAt, IReadOnlyList<RemittanceLineInput> lines, Guid? userId, CancellationToken ct = default) =>
        InTxAsync<IReadOnlyList<RemittanceLineResult>>(async tx =>
        {
            var id = Guid.NewGuid();
            var json = JsonSerializer.Serialize(lines.Select(l => new { t = l.TrackingNumber.Trim(), a = l.Amount }));
            var results = (await _db.QueryAsync<RemittanceLineResult>(new CommandDefinition(
                @"INSERT INTO shipping.CarrierRemittances (Id, CarrierAccountId, RemittanceRef, RemittedAt, TotalAmount, Status, CreatedBy)
                  SELECT @id, @accountId, @remittanceRef, @remittedAt, ISNULL(SUM(a), 0), 'Imported', @userId
                  FROM OPENJSON(@json) WITH (a DECIMAL(18,2));

                  SELECT j.t, j.a, c.Id AS CodId, c.Status AS CodStatus, c.AmountDue, co.ExternalOrderNumber
                  INTO #m
                  FROM OPENJSON(@json) WITH (t VARCHAR(100), a DECIMAL(18,2)) j
                  OUTER APPLY (SELECT TOP (1) c.Id, c.Status, c.AmountDue, p.FulfillmentOrderId
                               FROM shipping.Parcels p JOIN shipping.CodCollections c ON c.ParcelId = p.Id
                               WHERE p.TrackingNumber = j.t AND p.CarrierAccountId = @accountId AND p.Status <> 'Cancelled'
                               ORDER BY p.CreatedAt DESC) c
                  LEFT JOIN oms.FulfillmentOrders fo ON fo.Id = c.FulfillmentOrderId
                  LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId;

                  INSERT INTO shipping.CarrierRemittanceLines (CarrierRemittanceId, TrackingNumber, Amount, CodCollectionId, MatchStatus)
                  SELECT @id, t, a, CodId,
                         CASE WHEN CodId IS NULL THEN 'NotFound' WHEN CodStatus = 'Remitted' THEN 'AlreadyRemitted'
                              WHEN a = AmountDue THEN 'Matched' ELSE 'AmountDiffers' END
                  FROM #m;

                  UPDATE c SET Status = CASE WHEN m.a = c.AmountDue THEN 'Remitted' ELSE 'Disputed' END,
                               AmountCollected = m.a, CollectedAt = COALESCE(c.CollectedAt, @remittedAt),
                               CarrierRemittanceId = @id, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = c.Version + 1
                  FROM shipping.CodCollections c JOIN #m m ON m.CodId = c.Id
                  WHERE c.Status <> 'Remitted';

                  UPDATE shipping.CarrierRemittances
                  SET Status = CASE WHEN EXISTS (SELECT 1 FROM shipping.CarrierRemittanceLines WHERE CarrierRemittanceId = @id AND MatchStatus <> 'Matched')
                                    THEN 'PartiallyMatched' ELSE 'Matched' END
                  WHERE Id = @id;

                  SELECT l.TrackingNumber, l.Amount, l.MatchStatus, m.AmountDue, m.ExternalOrderNumber AS OrderNumber
                  FROM shipping.CarrierRemittanceLines l
                  JOIN #m m ON m.t = l.TrackingNumber AND m.a = l.Amount
                  WHERE l.CarrierRemittanceId = @id
                  ORDER BY CASE l.MatchStatus WHEN 'Matched' THEN 1 ELSE 0 END, l.Id;
                  DROP TABLE #m;",
                new { id, accountId, remittanceRef = remittanceRef.Trim(), remittedAt, json, userId }, tx, cancellationToken: ct))).AsList();
            return results;
        }, ct);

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
            if (opened && !hasAmbient) _db.Close();
        }
    }
}
