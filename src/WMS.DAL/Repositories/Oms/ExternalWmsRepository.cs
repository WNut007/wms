using System.Data;
using System.Text.Json;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Customer's own warehouse system (external WMS): connections, the parts handed
// to it, what it reports back (taken, status, tracking, cancel answers, stock)
// and the webhook outbox. Every query is scoped by connection (the API key) or
// by OwnerId; the tenant is the database.
public interface IExternalWmsRepository
{
    // Settings
    Task<IReadOnlyList<ExternalWmsConnectionRow>> GetConnectionsAsync(CancellationToken ct = default);
    Task<ExternalWmsConnectionRow?> GetConnectionAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalWarehouseOption>> GetWarehouseOptionsAsync(CancellationToken ct = default);
    Task<Guid> CreateConnectionAsync(string name, byte[] keyHash, string keyLast4, string? webhookUrl, byte[]? secretEnc,
        IReadOnlyList<ExternalWarehouseInput> warehouses, Guid? userId, CancellationToken ct = default);
    // secretEnc null = keep the current secret.
    Task<bool> UpdateConnectionAsync(Guid id, int version, string name, string? webhookUrl, byte[]? secretEnc, bool isActive,
        IReadOnlyList<ExternalWarehouseInput> warehouses, Guid? userId, CancellationToken ct = default);
    Task<bool> SetApiKeyAsync(Guid id, byte[] keyHash, string keyLast4, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalWmsCallRow>> GetRecentCallsAsync(Guid connectionId, int top, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalOutboxRow>> GetRecentOutboxAsync(Guid connectionId, int top, CancellationToken ct = default);
    Task<bool> RequeueOutboxAsync(Guid connectionId, long outboxId, CancellationToken ct = default);

    // Routing / release
    Task<IReadOnlyDictionary<Guid, Guid>> GetExternalWarehousesAsync(IReadOnlyCollection<Guid> warehouseIds, CancellationToken ct = default);
    Task<bool> AnyActiveConnectionAsync(CancellationToken ct = default);
    // Inside the release transaction: the part goes to that system; a webhook is queued when it has one.
    Task AssignAsync(Guid ownerId, Guid fulfillmentOrderId, Guid connectionId, CancellationToken ct = default);
    // Cancel asked on parts the system has taken: tell it (webhook), once per part.
    Task<int> QueueCancelEventsAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default);

    // API
    Task<ExternalWmsAuthRow?> FindByKeyHashAsync(byte[] keyHash, CancellationToken ct = default);
    Task LogCallAsync(Guid connectionId, string operation, string? reference, int statusCode, string? message, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalOrderRow>> GetNewOrdersAsync(Guid connectionId, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalOrderRow>> GetCancelRequestsAsync(Guid connectionId, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalOrderRow>> GetOrdersByIdAsync(IReadOnlyCollection<Guid> fulfillmentOrderIds, CancellationToken ct = default);
    Task<ExternalPartRow?> GetPartAsync(Guid connectionId, string fulfillmentNumber, CancellationToken ct = default);
    Task<bool> AckAsync(Guid connectionId, Guid fulfillmentOrderId, string? reference, CancellationToken ct = default);
    // Forward-only status change (Allocated → ... → Delivered); false when not a step forward.
    Task<bool> SetStatusAsync(Guid connectionId, Guid fulfillmentOrderId, string status, string? carrier, string? tracking,
        DateTime? at, CancellationToken ct = default);
    Task<ExternalStockResult> SaveStockAsync(Guid connectionId, string externalWarehouseCode, IReadOnlyList<ExternalStockItem> items,
        bool fullSnapshot, CancellationToken ct = default);

    // Webhook push
    Task<IReadOnlyList<ExternalOutboxRow>> GetDueOutboxAsync(int top, CancellationToken ct = default);
    Task MarkOutboxSentAsync(long id, CancellationToken ct = default);
    Task MarkOutboxFailedAsync(long id, string error, DateTime? nextAttemptAt, CancellationToken ct = default);
}

public sealed class ExternalWmsRepository : IExternalWmsRepository
{
    // Order of a part's progress; the external system may only move a part forward.
    public static readonly string[] Progress = { "Pending", "SentToWms", "Allocated", "Picking", "Packed", "ReadyToShip", "Shipped", "Delivered" };

    private readonly IDbConnection _db;

    public ExternalWmsRepository(IDbConnection db) => _db = db;

    // ── Settings ─────────────────────────────────────────────────────────

    private const string ConnectionSelect = @"
        SELECT c.Id, c.Name, c.ApiKeyLast4, c.WebhookUrl,
               CAST(CASE WHEN c.WebhookSecretEnc IS NULL THEN 0 ELSE 1 END AS BIT) AS HasWebhookSecret,
               c.IsActive, c.LastCallAt, c.CreatedAt, c.Version,
               (SELECT COUNT(*) FROM oms.FulfillmentOrders fo WHERE fo.ExternalConnectionId = c.Id
                  AND fo.Status NOT IN ('Cancelled', 'Shipped', 'Delivered', 'Returned')) AS OpenParts,
               (SELECT COUNT(*) FROM oms.FulfillmentOrders fo WHERE fo.ExternalConnectionId = c.Id
                  AND fo.Status = 'Pending' AND fo.ExternalAckedAt IS NULL) AS NotTaken,
               (SELECT COUNT(*) FROM oms.ExternalWmsOutbox x WHERE x.ConnectionId = c.Id AND x.SentAt IS NULL
                  AND (x.GaveUpAt IS NOT NULL OR x.Attempts > 0)) AS PushFailing
        FROM oms.ExternalWmsConnections c";

    private const string LinkSelect = @"
        SELECT ew.ConnectionId, ew.WarehouseId, w.Code AS WarehouseCode, w.Name AS WarehouseName, ew.ExternalCode
        FROM oms.ExternalWmsWarehouses ew JOIN master.Warehouses w ON w.Id = ew.WarehouseId";

    public async Task<IReadOnlyList<ExternalWmsConnectionRow>> GetConnectionsAsync(CancellationToken ct = default)
    {
        var rows = (await _db.QueryAsync<ExternalWmsConnectionRow>(new CommandDefinition(
            ConnectionSelect + " ORDER BY c.IsActive DESC, c.Name", cancellationToken: ct))).ToList();
        var links = (await _db.QueryAsync<ExternalWarehouseLink>(new CommandDefinition(
            LinkSelect + " ORDER BY w.Code", cancellationToken: ct))).ToLookup(l => l.ConnectionId);
        foreach (var r in rows) r.Warehouses = links[r.Id].ToList();
        return rows;
    }

    public async Task<ExternalWmsConnectionRow?> GetConnectionAsync(Guid id, CancellationToken ct = default)
    {
        var row = await _db.QuerySingleOrDefaultAsync<ExternalWmsConnectionRow>(new CommandDefinition(
            ConnectionSelect + " WHERE c.Id = @id", new { id }, cancellationToken: ct));
        if (row is null) return null;
        row.Warehouses = (await _db.QueryAsync<ExternalWarehouseLink>(new CommandDefinition(
            LinkSelect + " WHERE ew.ConnectionId = @id ORDER BY w.Code", new { id }, cancellationToken: ct))).ToList();
        return row;
    }

    public async Task<IReadOnlyList<ExternalWarehouseOption>> GetWarehouseOptionsAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<ExternalWarehouseOption>(new CommandDefinition(
            @"SELECT w.Id, w.Code, w.Name, ew.ConnectionId AS LinkedTo
              FROM master.Warehouses w
              LEFT JOIN oms.ExternalWmsWarehouses ew ON ew.WarehouseId = w.Id
              WHERE w.IsActive = 1
              ORDER BY w.Code", cancellationToken: ct))).ToList();

    public async Task<Guid> CreateConnectionAsync(string name, byte[] keyHash, string keyLast4, string? webhookUrl, byte[]? secretEnc,
        IReadOnlyList<ExternalWarehouseInput> warehouses, Guid? userId, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await InTransactionAsync(async tx =>
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ExternalWmsConnections (Id, Name, ApiKeyHash, ApiKeyLast4, WebhookUrl, WebhookSecretEnc, CreatedBy)
                  VALUES (@id, @name, @keyHash, @keyLast4, @webhookUrl, @secretEnc, @userId);",
                new { id, name, keyHash, keyLast4, webhookUrl, secretEnc, userId }, tx, cancellationToken: ct));
            await ReplaceWarehousesAsync(id, warehouses, tx, ct);
        });
        return id;
    }

    public async Task<bool> UpdateConnectionAsync(Guid id, int version, string name, string? webhookUrl, byte[]? secretEnc, bool isActive,
        IReadOnlyList<ExternalWarehouseInput> warehouses, Guid? userId, CancellationToken ct = default)
    {
        var ok = false;
        await InTransactionAsync(async tx =>
        {
            ok = await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.ExternalWmsConnections
                  SET Name = @name, WebhookUrl = @webhookUrl,
                      WebhookSecretEnc = CASE WHEN @webhookUrl IS NULL THEN NULL ELSE COALESCE(@secretEnc, WebhookSecretEnc) END,
                      IsActive = @isActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @id AND Version = @version;",
                new { id, version, name, webhookUrl, secretEnc, isActive, userId }, tx, cancellationToken: ct)) == 1;
            if (ok) await ReplaceWarehousesAsync(id, warehouses, tx, ct);
        });
        return ok;
    }

    private async Task ReplaceWarehousesAsync(Guid id, IReadOnlyList<ExternalWarehouseInput> warehouses, IDbTransaction? tx, CancellationToken ct)
    {
        await _db.ExecuteAsync(new CommandDefinition(
            "DELETE FROM oms.ExternalWmsWarehouses WHERE ConnectionId = @id;", new { id }, tx, cancellationToken: ct));
        foreach (var w in warehouses)
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ExternalWmsWarehouses (ConnectionId, WarehouseId, ExternalCode)
                  VALUES (@id, @WarehouseId, @ExternalCode);",
                new { id, w.WarehouseId, w.ExternalCode }, tx, cancellationToken: ct));
    }

    public async Task<bool> SetApiKeyAsync(Guid id, byte[] keyHash, string keyLast4, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ExternalWmsConnections
              SET ApiKeyHash = @keyHash, ApiKeyLast4 = @keyLast4, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @id;",
            new { id, keyHash, keyLast4, userId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<ExternalWmsCallRow>> GetRecentCallsAsync(Guid connectionId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ExternalWmsCallRow>(new CommandDefinition(
            @"SELECT TOP (@top) Operation, Reference, StatusCode, Message, CalledAt
              FROM oms.ExternalWmsCalls WHERE ConnectionId = @connectionId ORDER BY CalledAt DESC, Id DESC",
            new { connectionId, top }, cancellationToken: ct))).ToList();

    public async Task<IReadOnlyList<ExternalOutboxRow>> GetRecentOutboxAsync(Guid connectionId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ExternalOutboxRow>(new CommandDefinition(
            @"SELECT TOP (@top) x.Id, x.ConnectionId, x.FulfillmentOrderId, fo.FulfillmentNumber, x.EventType, x.Attempts,
                     x.CreatedAt, x.NextAttemptAt, x.SentAt, x.GaveUpAt, x.LastError
              FROM oms.ExternalWmsOutbox x JOIN oms.FulfillmentOrders fo ON fo.Id = x.FulfillmentOrderId
              WHERE x.ConnectionId = @connectionId
              ORDER BY CASE WHEN x.SentAt IS NULL THEN 0 ELSE 1 END, x.Id DESC",
            new { connectionId, top }, cancellationToken: ct))).ToList();

    public async Task<bool> RequeueOutboxAsync(Guid connectionId, long outboxId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ExternalWmsOutbox SET GaveUpAt = NULL, Attempts = 0, NextAttemptAt = SYSUTCDATETIME(), LastError = NULL
              WHERE Id = @outboxId AND ConnectionId = @connectionId AND SentAt IS NULL;",
            new { connectionId, outboxId }, cancellationToken: ct)) == 1;

    // ── Routing / release ────────────────────────────────────────────────

    public async Task<IReadOnlyDictionary<Guid, Guid>> GetExternalWarehousesAsync(IReadOnlyCollection<Guid> warehouseIds, CancellationToken ct = default)
    {
        if (warehouseIds.Count == 0) return new Dictionary<Guid, Guid>();
        var rows = await _db.QueryAsync<(Guid WarehouseId, Guid ConnectionId)>(new CommandDefinition(
            @"SELECT ew.WarehouseId, ew.ConnectionId
              FROM oms.ExternalWmsWarehouses ew
              JOIN oms.ExternalWmsConnections c ON c.Id = ew.ConnectionId AND c.IsActive = 1
              WHERE ew.WarehouseId IN @warehouseIds",
            new { warehouseIds }, cancellationToken: ct));
        return rows.ToDictionary(r => r.WarehouseId, r => r.ConnectionId);
    }

    public async Task<bool> AnyActiveConnectionAsync(CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"SELECT COUNT(*) FROM oms.ExternalWmsConnections c
              WHERE c.IsActive = 1 AND EXISTS (SELECT 1 FROM oms.ExternalWmsWarehouses ew WHERE ew.ConnectionId = c.Id)",
            cancellationToken: ct)) > 0;

    public async Task AssignAsync(Guid ownerId, Guid fulfillmentOrderId, Guid connectionId, CancellationToken ct = default)
    {
        if (Transaction.Current is null)
            throw new InvalidOperationException("Handing a part to an external WMS needs an ambient transaction.");
        var n = await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.FulfillmentOrders SET ExternalConnectionId = @connectionId, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @fulfillmentOrderId AND OwnerId = @ownerId AND Status = 'Pending' AND SalesOrderId IS NULL;

              IF @@ROWCOUNT = 1
                  INSERT INTO oms.ExternalWmsOutbox (ConnectionId, FulfillmentOrderId, EventType)
                  SELECT c.Id, @fulfillmentOrderId, 'order.created' FROM oms.ExternalWmsConnections c
                  WHERE c.Id = @connectionId AND c.WebhookUrl IS NOT NULL;
              SELECT CAST(1 AS INT);",
            new { ownerId, fulfillmentOrderId, connectionId }, cancellationToken: ct));
        _ = n;
    }

    public Task<int> QueueCancelEventsAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.ExternalWmsOutbox (ConnectionId, FulfillmentOrderId, EventType)
              SELECT fo.ExternalConnectionId, fo.Id, 'order.cancel_requested'
              FROM oms.FulfillmentOrders fo
              JOIN oms.ExternalWmsConnections c ON c.Id = fo.ExternalConnectionId AND c.WebhookUrl IS NOT NULL
              WHERE fo.ChannelOrderId = @channelOrderId AND fo.OwnerId = @ownerId
                AND fo.Status = 'CancelRequested' AND fo.WmsCancelResult IS NULL AND fo.ExternalAckedAt IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM oms.ExternalWmsOutbox x
                                WHERE x.FulfillmentOrderId = fo.Id AND x.EventType = 'order.cancel_requested');",
            new { ownerId, channelOrderId }, cancellationToken: ct));

    // ── API ──────────────────────────────────────────────────────────────

    public Task<ExternalWmsAuthRow?> FindByKeyHashAsync(byte[] keyHash, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ExternalWmsAuthRow?>(new CommandDefinition(
            @"UPDATE oms.ExternalWmsConnections SET LastCallAt = SYSUTCDATETIME()
              OUTPUT inserted.Id, inserted.Name, inserted.IsActive
              WHERE ApiKeyHash = @keyHash;",
            new { keyHash }, cancellationToken: ct));

    public Task LogCallAsync(Guid connectionId, string operation, string? reference, int statusCode, string? message, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.ExternalWmsCalls (ConnectionId, Operation, Reference, StatusCode, Message)
              VALUES (@connectionId, @operation, @reference, @statusCode, @message);
              -- keep the log small: last 2000 calls per connection
              DELETE FROM oms.ExternalWmsCalls WHERE ConnectionId = @connectionId AND Id <= (
                  SELECT MIN(Id) FROM (SELECT TOP (2000) Id FROM oms.ExternalWmsCalls
                                       WHERE ConnectionId = @connectionId ORDER BY Id DESC) k)
                AND (SELECT COUNT(*) FROM oms.ExternalWmsCalls WHERE ConnectionId = @connectionId) > 2100;",
            new { connectionId, operation, reference = Cut(reference, 100), statusCode, message = Cut(message, 500) },
            cancellationToken: ct));

    private const string OrderSelect = @"
        SELECT fo.Id, fo.FulfillmentNumber, fo.Status, w.Code AS WarehouseCode, ew.ExternalCode AS ExternalWarehouseCode,
               ow.Code AS OwnerCode, ch.Code AS ChannelCode,
               COALESCE(o.ExternalOrderNumber, o.ExternalOrderId) AS OrderNumber,
               o.OrderedAt, o.ShipByDeadline, fo.DeliveryMethod, o.PlatformCarrierName, fo.CodAmount, o.Currency,
               o.RecipientName, o.RecipientPhone, o.AddressLine,
               COALESCE(sd.NameTh, o.SubDistrict) AS SubDistrict, COALESCE(d.NameTh, o.District) AS District,
               COALESCE(p.NameTh, o.Province) AS Province, o.PostalCode, o.Country, o.BuyerNote,
               fo.ExternalAckedAt, fo.ExternalReference, fo.CancelRequestedAt, fo.CreatedAt
        FROM oms.FulfillmentOrders fo
        JOIN oms.ChannelOrders o ON o.Id = fo.ChannelOrderId
        JOIN master.Channels ch ON ch.Id = o.ChannelId
        JOIN master.Owners ow ON ow.Id = fo.OwnerId
        JOIN master.Warehouses w ON w.Id = fo.WarehouseId
        LEFT JOIN oms.ExternalWmsWarehouses ew ON ew.WarehouseId = fo.WarehouseId AND ew.ConnectionId = fo.ExternalConnectionId
        LEFT JOIN master.GeoSubDistricts sd ON sd.Id = o.SubDistrictId
        LEFT JOIN master.GeoDistricts d ON d.Id = o.DistrictId
        LEFT JOIN master.GeoProvinces p ON p.Id = o.ProvinceId";

    public Task<IReadOnlyList<ExternalOrderRow>> GetNewOrdersAsync(Guid connectionId, int limit, CancellationToken ct = default) =>
        QueryOrdersAsync(OrderSelect + @"
            WHERE fo.ExternalConnectionId = @connectionId AND fo.Status = 'Pending' AND fo.ExternalAckedAt IS NULL
            ORDER BY fo.CreatedAt, fo.FulfillmentNumber
            OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", new { connectionId, limit }, ct);

    public Task<IReadOnlyList<ExternalOrderRow>> GetCancelRequestsAsync(Guid connectionId, int limit, CancellationToken ct = default) =>
        QueryOrdersAsync(OrderSelect + @"
            WHERE fo.ExternalConnectionId = @connectionId AND fo.Status = 'CancelRequested'
              AND fo.WmsCancelResult IS NULL AND fo.ExternalAckedAt IS NOT NULL
            ORDER BY fo.CancelRequestedAt, fo.FulfillmentNumber
            OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", new { connectionId, limit }, ct);

    public Task<IReadOnlyList<ExternalOrderRow>> GetOrdersByIdAsync(IReadOnlyCollection<Guid> fulfillmentOrderIds, CancellationToken ct = default) =>
        fulfillmentOrderIds.Count == 0
            ? Task.FromResult<IReadOnlyList<ExternalOrderRow>>(Array.Empty<ExternalOrderRow>())
            : QueryOrdersAsync(OrderSelect + " WHERE fo.Id IN @ids", new { ids = fulfillmentOrderIds }, ct);

    private async Task<IReadOnlyList<ExternalOrderRow>> QueryOrdersAsync(string sql, object args, CancellationToken ct)
    {
        var rows = (await _db.QueryAsync<ExternalOrderRow>(new CommandDefinition(sql, args, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return rows;
        var ids = rows.Select(r => r.Id).ToList();
        var lines = (await _db.QueryAsync<ExternalOrderLineRow>(new CommandDefinition(
            @"SELECT l.FulfillmentOrderId, l.LineNumber, p.Code AS Sku, p.Name AS ProductName, u.Code AS Uom, l.Quantity
              FROM oms.FulfillmentOrderLines l
              JOIN master.Products p ON p.Id = l.ProductId
              JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
              WHERE l.FulfillmentOrderId IN @ids
              ORDER BY l.LineNumber", new { ids }, cancellationToken: ct))).ToLookup(l => l.FulfillmentOrderId);
        foreach (var r in rows) r.Lines = lines[r.Id].ToList();
        return rows;
    }

    public Task<ExternalPartRow?> GetPartAsync(Guid connectionId, string fulfillmentNumber, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ExternalPartRow?>(new CommandDefinition(
            @"SELECT Id, OwnerId, ChannelOrderId, FulfillmentNumber, Status, ExternalAckedAt, ExternalReference, WmsCancelResult
              FROM oms.FulfillmentOrders
              WHERE ExternalConnectionId = @connectionId AND FulfillmentNumber = @fulfillmentNumber",
            new { connectionId, fulfillmentNumber }, cancellationToken: ct));

    public async Task<bool> AckAsync(Guid connectionId, Guid fulfillmentOrderId, string? reference, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.FulfillmentOrders
              SET ExternalAckedAt = SYSUTCDATETIME(), ExternalReference = COALESCE(@reference, ExternalReference),
                  Status = 'SentToWms', UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @fulfillmentOrderId AND ExternalConnectionId = @connectionId
                AND Status = 'Pending' AND ExternalAckedAt IS NULL;",
            new { connectionId, fulfillmentOrderId, reference = Cut(reference, 100) }, cancellationToken: ct)) == 1;

    public async Task<bool> SetStatusAsync(Guid connectionId, Guid fulfillmentOrderId, string status, string? carrier, string? tracking,
        DateTime? at, CancellationToken ct = default)
    {
        var rank = Array.IndexOf(Progress, status);
        if (rank < 2) throw new ArgumentException("Unknown status.", nameof(status));
        return await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE fo SET
                  Status = @status,
                  CarrierName = COALESCE(@carrier, fo.CarrierName),
                  TrackingNumber = COALESCE(@tracking, fo.TrackingNumber),
                  ShippedAt = CASE WHEN @rank >= 6 THEN COALESCE(fo.ShippedAt, @at, SYSUTCDATETIME()) ELSE fo.ShippedAt END,
                  DeliveredAt = CASE WHEN @rank = 7 THEN COALESCE(fo.DeliveredAt, @at, SYSUTCDATETIME()) ELSE fo.DeliveredAt END,
                  UpdatedAt = SYSUTCDATETIME(), Version = fo.Version + 1
              FROM oms.FulfillmentOrders fo
              CROSS APPLY (SELECT CASE fo.Status
                  WHEN 'Pending' THEN 0 WHEN 'SentToWms' THEN 1 WHEN 'Allocated' THEN 2 WHEN 'Picking' THEN 3
                  WHEN 'Packed' THEN 4 WHEN 'ReadyToShip' THEN 5 WHEN 'Shipped' THEN 6 WHEN 'Delivered' THEN 7
                  ELSE 99 END AS CurrentRank) r
              WHERE fo.Id = @fulfillmentOrderId AND fo.ExternalConnectionId = @connectionId
                AND fo.ExternalAckedAt IS NOT NULL
                AND (r.CurrentRank < @rank
                     -- same step again: only to add or correct carrier / tracking
                     OR (r.CurrentRank = @rank AND (ISNULL(@carrier, ISNULL(fo.CarrierName, '')) <> ISNULL(fo.CarrierName, '')
                                                 OR ISNULL(@tracking, ISNULL(fo.TrackingNumber, '')) <> ISNULL(fo.TrackingNumber, ''))));",
            new { connectionId, fulfillmentOrderId, status, rank, carrier = Cut(carrier, 100), tracking = Cut(tracking, 100), at },
            cancellationToken: ct)) == 1;
    }

    public async Task<ExternalStockResult> SaveStockAsync(Guid connectionId, string externalWarehouseCode, IReadOnlyList<ExternalStockItem> items,
        bool fullSnapshot, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(items.Select((x, i) => new
        {
            i, o = x.OwnerCode?.Trim(), s = x.Sku?.Trim(), u = string.IsNullOrWhiteSpace(x.Uom) ? null : x.Uom.Trim(), q = x.Available,
        }));
        var known = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM oms.ExternalWmsWarehouses WHERE ConnectionId = @connectionId AND ExternalCode = @code;",
            new { connectionId, code = externalWarehouseCode }, cancellationToken: ct));
        if (known == 0) throw new KeyNotFoundException("Unknown warehouse code for this connection.");

        ExternalStockResult result = new(0, 0, Array.Empty<ExternalStockReject>());
        await InTransactionAsync(async tx =>
        {
            using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
                @"DECLARE @wh UNIQUEIDENTIFIER = (SELECT ew.WarehouseId FROM oms.ExternalWmsWarehouses ew
                                                  WHERE ew.ConnectionId = @connectionId AND ew.ExternalCode = @code);
                  IF @wh IS NULL THROW 50020, 'Unknown warehouse code for this connection.', 1;

                  DECLARE @items TABLE (i INT PRIMARY KEY, OwnerId UNIQUEIDENTIFIER, ProductId UNIQUEIDENTIFIER, UomId UNIQUEIDENTIFIER,
                                        Qty DECIMAL(18,4), Reason NVARCHAR(100));
                  INSERT INTO @items (i, OwnerId, ProductId, UomId, Qty, Reason)
                  SELECT j.i, ow.Id, p.Id, COALESCE(u.Id, p.BaseUomId), j.q,
                         CASE WHEN ow.Id IS NULL THEN N'unknown owner'
                              WHEN p.Id IS NULL THEN N'unknown sku'
                              WHEN j.u IS NOT NULL AND u.Id IS NULL THEN N'unknown uom'
                              WHEN j.q IS NULL OR j.q < 0 THEN N'available must be 0 or more' END
                  FROM OPENJSON(@json) WITH (i INT, o NVARCHAR(50), s NVARCHAR(100), u NVARCHAR(50), q DECIMAL(18,4)) j
                  LEFT JOIN master.Owners ow ON ow.Code = j.o
                  LEFT JOIN master.Products p ON p.Code = j.s
                  LEFT JOIN master.UnitsOfMeasure u ON u.Code = j.u;

                  -- the same item twice in one call: the last one wins
                  DELETE a FROM @items a WHERE a.Reason IS NULL AND EXISTS (
                      SELECT 1 FROM @items b WHERE b.Reason IS NULL AND b.OwnerId = a.OwnerId AND b.ProductId = a.ProductId
                        AND b.UomId = a.UomId AND b.i > a.i);

                  DECLARE @now DATETIME2 = SYSUTCDATETIME();
                  MERGE oms.ExternalStock AS t
                  USING (SELECT OwnerId, ProductId, UomId, Qty FROM @items WHERE Reason IS NULL) AS s
                     ON t.WarehouseId = @wh AND t.OwnerId = s.OwnerId AND t.ProductId = s.ProductId AND t.UomId = s.UomId
                  WHEN MATCHED THEN UPDATE SET Available = s.Qty, ReportedAt = @now
                  WHEN NOT MATCHED THEN INSERT (WarehouseId, OwnerId, ProductId, UomId, Available, ReportedAt)
                                        VALUES (@wh, s.OwnerId, s.ProductId, s.UomId, s.Qty, @now);
                  DECLARE @saved INT = @@ROWCOUNT;

                  DECLARE @zeroed INT = 0;
                  IF @full = 1
                  BEGIN
                      UPDATE oms.ExternalStock SET Available = 0, ReportedAt = @now
                      WHERE WarehouseId = @wh AND ReportedAt < @now AND Available <> 0;
                      SET @zeroed = @@ROWCOUNT;
                  END

                  SELECT @saved AS Saved, @zeroed AS Zeroed;
                  SELECT i AS [Index], Reason FROM @items WHERE Reason IS NOT NULL ORDER BY i;",
                new { connectionId, code = externalWarehouseCode, json, full = fullSnapshot }, tx, cancellationToken: ct));
            var counts = await grid.ReadSingleAsync<(int Saved, int Zeroed)>();
            var rejected = (await grid.ReadAsync<(int Index, string Reason)>()).Select(r => new ExternalStockReject(r.Index, r.Reason)).ToList();
            result = new ExternalStockResult(counts.Saved, counts.Zeroed, rejected);
        });
        return result;
    }

    // ── Webhook push ─────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ExternalOutboxRow>> GetDueOutboxAsync(int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ExternalOutboxRow>(new CommandDefinition(
            @"SELECT TOP (@top) x.Id, x.ConnectionId, x.FulfillmentOrderId, fo.FulfillmentNumber, x.EventType, x.Attempts,
                     x.CreatedAt, x.NextAttemptAt, x.SentAt, x.GaveUpAt, x.LastError, c.WebhookUrl, c.WebhookSecretEnc
              FROM oms.ExternalWmsOutbox x
              JOIN oms.ExternalWmsConnections c ON c.Id = x.ConnectionId AND c.IsActive = 1 AND c.WebhookUrl IS NOT NULL
              JOIN oms.FulfillmentOrders fo ON fo.Id = x.FulfillmentOrderId
              WHERE x.SentAt IS NULL AND x.GaveUpAt IS NULL AND x.NextAttemptAt <= SYSUTCDATETIME()
              ORDER BY x.Id",
            new { top }, cancellationToken: ct))).ToList();

    public Task MarkOutboxSentAsync(long id, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            "UPDATE oms.ExternalWmsOutbox SET SentAt = SYSUTCDATETIME(), Attempts = Attempts + 1, LastError = NULL WHERE Id = @id;",
            new { id }, cancellationToken: ct));

    public Task MarkOutboxFailedAsync(long id, string error, DateTime? nextAttemptAt, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ExternalWmsOutbox
              SET Attempts = Attempts + 1, LastError = @error,
                  NextAttemptAt = COALESCE(@nextAttemptAt, NextAttemptAt),
                  GaveUpAt = CASE WHEN @nextAttemptAt IS NULL THEN SYSUTCDATETIME() ELSE NULL END
              WHERE Id = @id;",
            new { id, error = Cut(error, 500), nextAttemptAt }, cancellationToken: ct));

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task InTransactionAsync(Func<IDbTransaction?, Task> work)
    {
        var opened = _db.State != ConnectionState.Open;
        if (opened) _db.Open();
        try
        {
            using var tx = Transaction.Current is null ? _db.BeginTransaction() : null;
            await work(tx);
            tx?.Commit();
        }
        finally
        {
            if (opened) _db.Close();
        }
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
