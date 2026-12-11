using System.Data;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace WMS.DAL.Repositories.Oms;

// integration.* for the Shopee / Lazada / TikTok connectors: developer apps,
// shop tokens, the inbox, polling cursors, outbound jobs and the call log.
// Secrets arrive and leave encrypted; this class never sees plaintext.
internal sealed partial class IntegrationRepository : IIntegrationRepository
{

    private readonly IDbConnection _db;

    public IntegrationRepository(IDbConnection db) => _db = db;

    // ---------------- developer apps ----------------

    private const string AppSelect = @"
        SELECT a.Id, a.ChannelId, c.Code AS ChannelCode, c.Name AS ChannelName, a.Environment, a.AppKey,
               a.AppSecretEncrypted, a.WebhookSecretEncrypted, a.ApiBaseUrl, a.RateLimitPerMinutePerShop,
               a.IsActive, a.ExtraJson, a.UpdatedAt
        FROM integration.PlatformApps a
        JOIN master.Channels c ON c.Id = a.ChannelId";

    public async Task<IReadOnlyList<PlatformAppRow>> GetAppsAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<PlatformAppRow>(new CommandDefinition(
            AppSelect + " ORDER BY c.DisplayOrder, a.Environment", cancellationToken: ct))).AsList();

    public Task<PlatformAppRow?> GetActiveAppAsync(string channelCode, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<PlatformAppRow?>(new CommandDefinition(
            AppSelect + @" WHERE c.Code = @channelCode AND a.IsActive = 1
                          ORDER BY CASE a.Environment WHEN 'Production' THEN 0 ELSE 1 END",
            new { channelCode }, cancellationToken: ct));

    // One active app per channel: saving an environment makes it the active one.
    public Task SaveAppAsync(PlatformAppSave s, Guid? userId, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            var channelId = await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT Id FROM master.Channels WHERE Code = @code", new { code = s.ChannelCode }, tx, cancellationToken: ct))
                ?? throw new InvalidOperationException($"Unknown channel {s.ChannelCode}.");

            var exists = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"SELECT COUNT(*) FROM integration.PlatformApps WITH (UPDLOCK, HOLDLOCK)
                  WHERE ChannelId = @channelId AND Environment = @env",
                new { channelId, env = s.Environment }, tx, cancellationToken: ct)) > 0;
            if (!exists && s.AppSecretEncrypted is null)
                throw new InvalidOperationException("App secret is required the first time.");

            if (exists)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE integration.PlatformApps
                      SET AppKey = @AppKey,
                          AppSecretEncrypted = COALESCE(@AppSecretEncrypted, AppSecretEncrypted),
                          WebhookSecretEncrypted = CASE WHEN @ClearWebhookSecret = 1 THEN NULL
                                                        ELSE COALESCE(@WebhookSecretEncrypted, WebhookSecretEncrypted) END,
                          ApiBaseUrl = @ApiBaseUrl, RateLimitPerMinutePerShop = @RateLimitPerMinutePerShop,
                          ExtraJson = @ExtraJson, IsActive = 1,
                          UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE ChannelId = @channelId AND Environment = @Environment",
                    new { s.AppKey, s.AppSecretEncrypted, s.WebhookSecretEncrypted, s.ClearWebhookSecret, s.ApiBaseUrl,
                          s.RateLimitPerMinutePerShop, s.ExtraJson, s.Environment, channelId, userId }, tx, cancellationToken: ct));
            else
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO integration.PlatformApps
                        (ChannelId, Environment, AppKey, AppSecretEncrypted, WebhookSecretEncrypted, ApiBaseUrl,
                         RateLimitPerMinutePerShop, IsActive, ExtraJson, CreatedBy)
                      VALUES (@channelId, @Environment, @AppKey, @AppSecretEncrypted, @WebhookSecretEncrypted, @ApiBaseUrl,
                              @RateLimitPerMinutePerShop, 1, @ExtraJson, @userId)",
                    new { channelId, s.Environment, s.AppKey, s.AppSecretEncrypted, s.WebhookSecretEncrypted, s.ApiBaseUrl,
                          s.RateLimitPerMinutePerShop, s.ExtraJson, userId }, tx, cancellationToken: ct));

            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE integration.PlatformApps SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE ChannelId = @channelId AND Environment <> @env AND IsActive = 1",
                new { channelId, env = s.Environment, userId }, tx, cancellationToken: ct));
            return 0;
        }, ct);

    // ---------------- shops + credentials ----------------

    private const string ShopSelect = @"
        SELECT s.Id, s.OwnerId, o.Name AS OwnerName, s.ChannelId, c.Code AS ChannelCode, c.Name AS ChannelName,
               s.ShopCode, s.ShopName, s.ExternalShopId, s.Status, s.OrderSyncEnabled, s.LastOrderSyncAt, s.LastOrderReceivedAt,
               sc.Status AS CredentialStatus, sc.AccessTokenExpiresAt, sc.RefreshTokenExpiresAt, sc.LastRefreshError,
               cur.LastError AS LastSyncError,
               (SELECT COUNT(*) FROM integration.InboundMessages m WHERE m.ShopId = s.Id AND m.Status IN ('Pending', 'Failed')) AS PendingMessages,
               (SELECT COUNT(*) FROM integration.OutboundJobs j WHERE j.ShopId = s.Id AND j.Status = 'DeadLetter') AS FailedJobs,
               s.Version
        FROM oms.Shops s
        JOIN master.Owners o ON o.Id = s.OwnerId
        JOIN master.Channels c ON c.Id = s.ChannelId AND c.Code IN ('SHOPEE', 'LAZADA', 'TIKTOK')
        LEFT JOIN integration.ShopCredentials sc ON sc.ShopId = s.Id
        LEFT JOIN integration.SyncCursors cur ON cur.ShopId = s.Id AND cur.Resource = 'Orders'";

    public async Task<IReadOnlyList<PlatformShopRow>> GetPlatformShopsAsync(Guid? ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PlatformShopRow>(new CommandDefinition(
            ShopSelect + " WHERE (@ownerId IS NULL OR s.OwnerId = @ownerId) ORDER BY c.DisplayOrder, s.ShopName",
            new { ownerId }, cancellationToken: ct))).AsList();

    public Task<PlatformShopRow?> GetPlatformShopAsync(Guid shopId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PlatformShopRow?>(new CommandDefinition(
            ShopSelect + " WHERE s.Id = @shopId", new { shopId }, cancellationToken: ct));

    public Task<PlatformShopRow?> FindShopByExternalIdAsync(string channelCode, string externalShopId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PlatformShopRow?>(new CommandDefinition(
            ShopSelect + " WHERE c.Code = @channelCode AND s.ExternalShopId = @externalShopId",
            new { channelCode, externalShopId }, cancellationToken: ct));

    public Task<Guid> UpsertConnectedShopAsync(Guid ownerId, string channelCode, string externalShopId, string shopName,
        ShopTokens tokens, Guid? userId, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            var existing = await _db.QuerySingleOrDefaultAsync<(Guid Id, Guid OwnerId)?>(new CommandDefinition(
                @"SELECT s.Id, s.OwnerId FROM oms.Shops s WITH (UPDLOCK, HOLDLOCK)
                  JOIN master.Channels c ON c.Id = s.ChannelId
                  WHERE c.Code = @channelCode AND s.ExternalShopId = @externalShopId",
                new { channelCode, externalShopId }, tx, cancellationToken: ct));
            if (existing is { } e && e.OwnerId != ownerId)
                throw new InvalidOperationException("This platform shop is already connected to another owner.");

            Guid shopId;
            if (existing is { } found)
            {
                shopId = found.Id;
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE oms.Shops SET Status = 'Active', ShopName = LEFT(@shopName, 200),
                             UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE Id = @shopId",
                    new { shopId, shopName, userId }, tx, cancellationToken: ct));
            }
            else
            {
                shopId = Guid.NewGuid();
                var prefix = channelCode switch { "SHOPEE" => "SP", "LAZADA" => "LZ", _ => "TT" };
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.Shops (Id, OwnerId, ChannelId, ShopCode, ShopName, ExternalShopId, Status,
                                             OrderSyncEnabled, StockSyncEnabled, CreatedBy)
                      SELECT @shopId, @ownerId, c.Id, LEFT(@prefix + '-' + @externalShopId, 30), LEFT(@shopName, 200),
                             @externalShopId, 'Active', 1, 0, @userId
                      FROM master.Channels c WHERE c.Code = @channelCode",
                    new { shopId, ownerId, prefix, externalShopId, shopName, channelCode, userId }, tx, cancellationToken: ct));
            }

            await _db.ExecuteAsync(new CommandDefinition(
                @"MERGE integration.ShopCredentials WITH (HOLDLOCK) AS t
                  USING (SELECT @shopId AS ShopId) AS src ON t.ShopId = src.ShopId
                  WHEN MATCHED THEN UPDATE SET
                      AccessTokenEncrypted = @AccessTokenEncrypted, RefreshTokenEncrypted = @RefreshTokenEncrypted,
                      AccessTokenExpiresAt = @AccessTokenExpiresAt, RefreshTokenExpiresAt = @RefreshTokenExpiresAt,
                      ExtraJson = @ExtraJson, Status = 'Valid', RefreshFailCount = 0, LastRefreshError = NULL,
                      LastRefreshedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = t.Version + 1
                  WHEN NOT MATCHED THEN INSERT
                      (ShopId, AccessTokenEncrypted, RefreshTokenEncrypted, AccessTokenExpiresAt, RefreshTokenExpiresAt,
                       ExtraJson, Status, LastRefreshedAt, CreatedBy)
                    VALUES (@shopId, @AccessTokenEncrypted, @RefreshTokenEncrypted, @AccessTokenExpiresAt, @RefreshTokenExpiresAt,
                            @ExtraJson, 'Valid', SYSUTCDATETIME(), @userId);",
                new { shopId, tokens.AccessTokenEncrypted, tokens.RefreshTokenEncrypted, tokens.AccessTokenExpiresAt,
                      tokens.RefreshTokenExpiresAt, tokens.ExtraJson, userId }, tx, cancellationToken: ct));
            return shopId;
        }, ct);

    public async Task<bool> SetShopStatusAsync(Guid ownerId, Guid shopId, IReadOnlyCollection<string> fromStatuses, string toStatus,
        Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.Shops SET Status = @toStatus, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @shopId AND OwnerId = @ownerId AND Status IN @fromStatuses",
            new { shopId, ownerId, toStatus, fromStatuses, userId }, cancellationToken: ct)) == 1;

    public Task<ShopCredentialRow?> GetCredentialAsync(Guid shopId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ShopCredentialRow?>(new CommandDefinition(
            @"SELECT ShopId, AccessTokenEncrypted, RefreshTokenEncrypted, AccessTokenExpiresAt, RefreshTokenExpiresAt,
                     Status, RefreshFailCount, ExtraJson
              FROM integration.ShopCredentials WHERE ShopId = @shopId",
            new { shopId }, cancellationToken: ct));

    public Task ClearCredentialAsync(Guid shopId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.ShopCredentials
              SET AccessTokenEncrypted = NULL, RefreshTokenEncrypted = NULL, AccessTokenExpiresAt = NULL,
                  RefreshTokenExpiresAt = NULL, Status = 'Revoked', UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE ShopId = @shopId",
            new { shopId }, cancellationToken: ct));

    public Task SaveRefreshedTokensAsync(Guid shopId, ShopTokens t, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.ShopCredentials
              SET AccessTokenEncrypted = @AccessTokenEncrypted, RefreshTokenEncrypted = @RefreshTokenEncrypted,
                  AccessTokenExpiresAt = @AccessTokenExpiresAt,
                  RefreshTokenExpiresAt = COALESCE(@RefreshTokenExpiresAt, RefreshTokenExpiresAt),
                  ExtraJson = COALESCE(@ExtraJson, ExtraJson),
                  Status = 'Valid', RefreshFailCount = 0, LastRefreshError = NULL,
                  LastRefreshedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE ShopId = @shopId",
            new { shopId, t.AccessTokenEncrypted, t.RefreshTokenEncrypted, t.AccessTokenExpiresAt, t.RefreshTokenExpiresAt, t.ExtraJson },
            cancellationToken: ct));

    public Task MarkRefreshFailedAsync(Guid shopId, string error, bool revoked, int reauthAfter, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.ShopCredentials
              SET Status = CASE WHEN @revoked = 1 THEN 'Revoked' ELSE 'RefreshFailed' END,
                  RefreshFailCount = RefreshFailCount + 1, LastRefreshError = LEFT(@error, 500),
                  UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE ShopId = @shopId;
              UPDATE s SET Status = 'ReauthRequired', UpdatedAt = SYSUTCDATETIME(), Version = s.Version + 1
              FROM oms.Shops s
              JOIN integration.ShopCredentials sc ON sc.ShopId = s.Id
              WHERE s.Id = @shopId AND s.Status = 'Active' AND (@revoked = 1 OR sc.RefreshFailCount >= @reauthAfter);",
            new { shopId, error, revoked, reauthAfter }, cancellationToken: ct));

    public async Task<IReadOnlyList<Guid>> GetShopsNeedingRefreshAsync(DateTime expiringBefore, CancellationToken ct = default) =>
        (await _db.QueryAsync<Guid>(new CommandDefinition(
            @"SELECT s.Id FROM oms.Shops s
              JOIN integration.ShopCredentials sc ON sc.ShopId = s.Id
              WHERE s.Status IN ('Active', 'Paused') AND sc.Status IN ('Valid', 'RefreshFailed')
                AND sc.RefreshTokenEncrypted IS NOT NULL
                AND (sc.AccessTokenExpiresAt IS NULL OR sc.AccessTokenExpiresAt < @expiringBefore)",
            new { expiringBefore }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<PlatformShopRow>> GetShopsToPollAsync(DateTime lastRunBefore, CancellationToken ct = default) =>
        (await _db.QueryAsync<PlatformShopRow>(new CommandDefinition(
            ShopSelect + @" WHERE s.Status = 'Active' AND s.OrderSyncEnabled = 1 AND sc.Status = 'Valid'
                              AND (cur.LastRunAt IS NULL OR cur.LastRunAt < @lastRunBefore)",
            new { lastRunBefore }, cancellationToken: ct))).AsList();

    public Task TouchShopAsync(Guid shopId, bool orderSynced, bool orderReceived, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.Shops
              SET LastOrderSyncAt = CASE WHEN @orderSynced = 1 THEN SYSUTCDATETIME() ELSE LastOrderSyncAt END,
                  LastOrderReceivedAt = CASE WHEN @orderReceived = 1 THEN SYSUTCDATETIME() ELSE LastOrderReceivedAt END
              WHERE Id = @shopId",
            new { shopId, orderSynced, orderReceived }, cancellationToken: ct));

    // ---------------- inbox ----------------

    public async Task<long?> InsertInboundAsync(NewInboundMessage m, CancellationToken ct = default)
    {
        try
        {
            return await _db.ExecuteScalarAsync<long?>(new CommandDefinition(
                @"INSERT INTO integration.InboundMessages
                    (ChannelId, ShopId, Source, MessageType, ExternalRef, PlatformTimestamp, DedupKey, Payload, ContainsBuyerData)
                  OUTPUT inserted.Id
                  SELECT @ChannelId, @ShopId, @Source, @MessageType, @ExternalRef, @PlatformTimestamp, @DedupKey, @Payload, @ContainsBuyerData
                  WHERE NOT EXISTS (SELECT 1 FROM integration.InboundMessages WHERE DedupKey = @DedupKey);",
                m, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return null;   // lost the race to a duplicate: same outcome
        }
    }

    public async Task<IReadOnlyList<InboundMessageRow>> ClaimInboundAsync(int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<InboundMessageRow>(new CommandDefinition(
            @"WITH q AS (
                SELECT TOP (@top) * FROM integration.InboundMessages WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status IN ('Pending', 'Failed') AND (NextAttemptAt IS NULL OR NextAttemptAt <= SYSUTCDATETIME())
                ORDER BY Id)
              UPDATE q SET Status = 'Processing', AttemptCount = AttemptCount + 1, NextAttemptAt = SYSUTCDATETIME()
              OUTPUT inserted.Id, inserted.ChannelId, inserted.ShopId, inserted.Source, inserted.MessageType,
                     inserted.ExternalRef, inserted.PlatformTimestamp, inserted.Payload, inserted.AttemptCount;",
            new { top }, cancellationToken: ct))).OrderBy(r => r.Id).ToList();

    public Task CompleteInboundAsync(long id, string status, string? note, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.InboundMessages
              SET Status = @status, ProcessedAt = SYSUTCDATETIME(), LastError = LEFT(@note, 1000), NextAttemptAt = NULL
              WHERE Id = @id",
            new { id, status, note }, cancellationToken: ct));

    public Task FailInboundAsync(long id, string error, DateTime? nextAttemptAt, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.InboundMessages
              SET Status = CASE WHEN @nextAttemptAt IS NULL THEN 'DeadLetter' ELSE 'Failed' END,
                  NextAttemptAt = @nextAttemptAt, LastError = LEFT(@error, 1000)
              WHERE Id = @id",
            new { id, error, nextAttemptAt }, cancellationToken: ct));

    public Task<int> RequeueStuckAsync(DateTime claimedBefore, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.InboundMessages SET Status = 'Pending'
              WHERE Status = 'Processing' AND NextAttemptAt < @claimedBefore",
            new { claimedBefore }, cancellationToken: ct));

    // ---------------- cursors ----------------

    public Task<SyncCursorRow?> GetCursorAsync(Guid shopId, string resource, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<SyncCursorRow?>(new CommandDefinition(
            @"SELECT ShopId, Resource, CursorValue, LastWindowFrom, LastWindowTo, LastRunAt, LastRunStatus
              FROM integration.SyncCursors WHERE ShopId = @shopId AND Resource = @resource",
            new { shopId, resource }, cancellationToken: ct));

    public Task SaveCursorAsync(Guid shopId, string resource, string? cursorValue, DateTime? windowFrom, DateTime? windowTo,
        string status, string? error, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"MERGE integration.SyncCursors WITH (HOLDLOCK) AS t
              USING (SELECT @shopId AS ShopId, @resource AS Resource) AS s ON t.ShopId = s.ShopId AND t.Resource = s.Resource
              WHEN MATCHED THEN UPDATE SET
                  CursorValue = @cursorValue,
                  LastWindowFrom = COALESCE(@windowFrom, t.LastWindowFrom), LastWindowTo = COALESCE(@windowTo, t.LastWindowTo),
                  LastRunAt = SYSUTCDATETIME(), LastRunStatus = @status, LastError = LEFT(@error, 500)
              WHEN NOT MATCHED THEN INSERT (ShopId, Resource, CursorValue, LastWindowFrom, LastWindowTo, LastRunAt, LastRunStatus, LastError)
                VALUES (@shopId, @resource, @cursorValue, @windowFrom, @windowTo, SYSUTCDATETIME(), @status, LEFT(@error, 500));",
            new { shopId, resource, cursorValue, windowFrom, windowTo, status, error }, cancellationToken: ct));

    // ---------------- outbound jobs ----------------

    public async Task<bool> EnqueueJobAsync(NewOutboundJob j, CancellationToken ct = default)
    {
        try
        {
            return await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO integration.OutboundJobs (ShopId, JobType, EntityType, EntityId, IdempotencyKey, Payload, Priority)
                  SELECT @ShopId, @JobType, @EntityType, @EntityId, @IdempotencyKey, @Payload, @Priority
                  WHERE NOT EXISTS (SELECT 1 FROM integration.OutboundJobs WHERE IdempotencyKey = @IdempotencyKey);",
                j, cancellationToken: ct)) == 1;
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<OutboundJobRow>> ClaimJobsAsync(int top, string worker, CancellationToken ct = default, IReadOnlyCollection<string>? jobTypes = null) =>
        (await _db.QueryAsync<OutboundJobRow>(new CommandDefinition(
            @"WITH q AS (
                SELECT TOP (@top) * FROM integration.OutboundJobs WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status IN ('Pending', 'RetryScheduled', 'WaitingBlackout')
                  AND (NextAttemptAt IS NULL OR NextAttemptAt <= SYSUTCDATETIME())
                  AND (@anyType = 1 OR JobType IN @types)
                ORDER BY Priority, Id)
              UPDATE q SET Status = 'InProgress', AttemptCount = AttemptCount + 1, LockedBy = @worker, LockedAt = SYSUTCDATETIME()
              OUTPUT inserted.Id, inserted.ShopId, inserted.JobType, inserted.EntityType, inserted.EntityId,
                     inserted.IdempotencyKey, inserted.Payload, inserted.AttemptCount, inserted.MaxAttempts;",
            new { top, worker, anyType = jobTypes is null ? 1 : 0, types = jobTypes?.ToArray() ?? new[] { "" } },
            cancellationToken: ct))).OrderBy(j => j.Id).ToList();

    public Task CompleteJobAsync(long id, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.OutboundJobs
              SET Status = 'Succeeded', CompletedAt = SYSUTCDATETIME(), LockedBy = NULL, LockedAt = NULL,
                  FailureKind = NULL, LastError = NULL, NextAttemptAt = NULL
              WHERE Id = @id",
            new { id }, cancellationToken: ct));

    public Task FailJobAsync(long id, string kind, string error, DateTime? nextAttemptAt, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.OutboundJobs
              SET Status = CASE WHEN @kind = 'Permanent' OR @nextAttemptAt IS NULL OR AttemptCount >= MaxAttempts THEN 'DeadLetter'
                                WHEN @kind = 'Blackout' THEN 'WaitingBlackout'
                                ELSE 'RetryScheduled' END,
                  FailureKind = @kind, LastError = LEFT(@error, 1000), NextAttemptAt = @nextAttemptAt,
                  LockedBy = NULL, LockedAt = NULL
              WHERE Id = @id",
            new { id, kind, error, nextAttemptAt }, cancellationToken: ct));

    // Platform-logistics fulfilment orders that WMS accepted and that have no parcel / job yet.
    public Task<int> EnqueueLabelJobsAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO integration.OutboundJobs (ShopId, JobType, EntityType, EntityId, IdempotencyKey, Priority)
              SELECT co.ShopId, 'RequestLabel', 'FulfillmentOrder', fo.Id, 'label:' + CONVERT(VARCHAR(36), fo.Id), 50
              FROM oms.FulfillmentOrders fo
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              JOIN oms.Shops s ON s.Id = co.ShopId AND s.OwnerId = co.OwnerId AND s.Status = 'Active'
              JOIN master.Channels c ON c.Id = s.ChannelId AND c.Code IN ('SHOPEE', 'LAZADA', 'TIKTOK')
              WHERE fo.SalesOrderId IS NOT NULL
                AND fo.DeliveryMethod = 'PlatformLogistics'
                AND fo.Status IN ('SentToWms', 'Allocated', 'Picking', 'Packed', 'ReadyToShip')
                AND NOT EXISTS (SELECT 1 FROM shipping.Parcels p WHERE p.FulfillmentOrderId = fo.Id AND p.Status <> 'Cancelled')
                AND NOT EXISTS (SELECT 1 FROM integration.OutboundJobs j WHERE j.IdempotencyKey = 'label:' + CONVERT(VARCHAR(36), fo.Id));",
            cancellationToken: ct));

    // Parcels whose sales order WMS has shipped: tell the platform (Lazada ready-to-ship).
    public Task<int> EnqueueShipConfirmJobsAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO integration.OutboundJobs (ShopId, JobType, EntityType, EntityId, IdempotencyKey, Priority)
              SELECT co.ShopId, 'ConfirmShipment', 'Parcel', p.Id, 'ship:' + CONVERT(VARCHAR(36), p.Id), 40
              FROM shipping.Parcels p
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              JOIN oms.Shops s ON s.Id = co.ShopId AND s.OwnerId = co.OwnerId
              WHERE p.LabelSource = 'Platform' AND p.Status = 'LabelReady'
                AND fo.Status IN ('Shipped', 'Delivered')
                AND NOT EXISTS (SELECT 1 FROM integration.OutboundJobs j WHERE j.IdempotencyKey = 'ship:' + CONVERT(VARCHAR(36), p.Id));",
            cancellationToken: ct));

    public Task<int> RequeueStuckJobsAsync(DateTime lockedBefore, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.OutboundJobs SET Status = 'RetryScheduled', LockedBy = NULL, LockedAt = NULL, NextAttemptAt = SYSUTCDATETIME()
              WHERE Status = 'InProgress' AND LockedAt < @lockedBefore",
            new { lockedBefore }, cancellationToken: ct));

    public async Task LogCallsAsync(IReadOnlyCollection<ApiCallLogEntry> calls, CancellationToken ct = default)
    {
        if (calls.Count == 0) return;
        await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO integration.ApiCallLog (ChannelId, ShopId, Direction, Endpoint, HttpStatus, DurationMs, ErrorCode, RequestId, OutboundJobId)
              VALUES (@ChannelId, @ShopId, @Direction, LEFT(@Endpoint, 200), @HttpStatus, @DurationMs, LEFT(@ErrorCode, 60), LEFT(@RequestId, 100), @OutboundJobId)",
            calls, cancellationToken: ct));
    }

    private async Task<T> InTransactionAsync<T>(Func<IDbTransaction?, Task<T>> work, CancellationToken ct)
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
