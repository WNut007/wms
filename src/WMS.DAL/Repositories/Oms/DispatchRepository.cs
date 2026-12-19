using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// The parts of "send to warehouse" that run after routing: dispatch settings,
// holds waiting for stock, automatic allocation and the two-step cancel.
// Per-order methods filter by OwnerId; the queue reads are tenant-wide (jobs).
public interface IDispatchRepository
{
    Task<DispatchSettings> GetSettingsAsync(Guid ownerId, CancellationToken ct = default);
    // allocateMode (order configuration, Partial | FullOnly; shops also Inherit): null = keep.
    Task SaveOwnerSettingsAsync(Guid ownerId, string incompleteStockMode, bool autoAllocate, Guid? userId, string? allocateMode = null, CancellationToken ct = default, string? docLanguage = null);
    Task<bool> SaveShopSettingsAsync(Guid ownerId, Guid shopId, string incompleteStockMode, bool allowSplit, Guid? userId, string? allocateMode = null, CancellationToken ct = default);

    Task<IReadOnlyList<WarehouseNameRow>> GetWarehouseNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    // OnHold orders whose open holds are all stock holds, untouched for at least `idle`.
    Task<IReadOnlyList<OwnerOrderRef>> GetStockHoldQueueAsync(TimeSpan idle, int top, CancellationToken ct = default);
    Task<(int StockHolds, int OtherHolds)> CountOpenHoldsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    // Rewrites the open stock hold(s) with the latest reason (null = keep) and bumps UpdatedAt.
    Task<int> TouchStockHoldsAsync(Guid ownerId, Guid orderId, string? reasonCode, string? detail, CancellationToken ct = default);
    Task<int> ResolveStockHoldsAsync(Guid ownerId, Guid orderId, string action, Guid? userId, CancellationToken ct = default);

    // Sales orders of OMS orders still waiting for (more) stock, Owner has AutoAllocate on.
    Task<IReadOnlyList<Guid>> GetAllocationQueueAsync(int top, CancellationToken ct = default);
    // Of these sales orders, the ones whose order configuration says "allocate full orders only".
    Task<IReadOnlySet<Guid>> GetFullOnlySalesOrdersAsync(IReadOnlyCollection<Guid> salesOrderIds, CancellationToken ct = default);

    // Two-step cancel.
    Task<int> MarkCancelRequestedAsync(Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<CancelPartRow>> GetCancelPartsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default);
    Task<CancelPartRow?> GetCancelPartAsync(Guid ownerId, Guid fulfillmentOrderId, CancellationToken ct = default);
    Task<bool> SetCancelResultAsync(Guid ownerId, Guid fulfillmentOrderId, string newStatus, string result, Guid? userId, CancellationToken ct = default);
    // CancelRequested orders with something the system can do now.
    Task<IReadOnlyList<OwnerOrderRef>> GetCancelQueueAsync(int top, CancellationToken ct = default);
}

public static class StockHoldReasons
{
    public static readonly string[] All = { "InsufficientStock", "AwaitingSplitDecision", "SplitNotAllowed" };
    public static bool Is(string reason) => Array.IndexOf(All, reason) >= 0;
}

public sealed class DispatchSettings
{
    public string IncompleteStockMode { get; set; } = "HoldForDecision";
    public bool AutoAllocate { get; set; } = true;
    public string AllocateMode { get; set; } = "Partial";
    // th | en | both: product-name language on printed WMS documents for this Storer.
    public string DocLanguage { get; set; } = "th";
    public IReadOnlyList<DispatchShopSettings> Shops { get; set; } = Array.Empty<DispatchShopSettings>();
}

public sealed class DispatchShopSettings
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string ChannelCode { get; set; } = "";
    public string IncompleteStockMode { get; set; } = "Inherit";
    public bool AllowSplitShipment { get; set; }
    public string AllocateMode { get; set; } = "Inherit";
}

public sealed record WarehouseNameRow(Guid Id, string Code, string Name);

public sealed class CancelPartRow
{
    public Guid Id { get; set; }
    public Guid ChannelOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string? WmsCancelResult { get; set; }
    public Guid? SalesOrderId { get; set; }
    public string? SoNumber { get; set; }
    public string? SoStatus { get; set; }
    public Guid? ExternalConnectionId { get; set; }
    public DateTime? ExternalAckedAt { get; set; }
    // Taken by a customer's own warehouse system: only that system can answer the cancel.
    public bool WaitsForExternal => ExternalConnectionId is not null && ExternalAckedAt is not null;
}

internal sealed class DispatchRepository : IDispatchRepository
{
    private const string StockReasons = "('InsufficientStock', 'AwaitingSplitDecision', 'SplitNotAllowed')";
    private readonly IDbConnection _db;

    public DispatchRepository(IDbConnection db) => _db = db;

    public async Task<DispatchSettings> GetSettingsAsync(Guid ownerId, CancellationToken ct = default)
    {
        var s = await _db.QuerySingleOrDefaultAsync<DispatchSettings>(new CommandDefinition(
            "SELECT IncompleteStockMode, AutoAllocate, AllocateMode, DocLanguage FROM oms.OwnerSettings WHERE OwnerId = @ownerId",
            new { ownerId }, cancellationToken: ct)) ?? new DispatchSettings();
        s.Shops = (await _db.QueryAsync<DispatchShopSettings>(new CommandDefinition(
            @"SELECT s.Id, s.ShopName AS Name, c.Code AS ChannelCode, s.IncompleteStockMode, s.AllowSplitShipment, s.AllocateMode
              FROM oms.Shops s JOIN master.Channels c ON c.Id = s.ChannelId
              WHERE s.OwnerId = @ownerId AND s.Status <> 'Disconnected'
              ORDER BY c.Code, s.ShopName",
            new { ownerId }, cancellationToken: ct))).ToList();
        return s;
    }

    public Task SaveOwnerSettingsAsync(Guid ownerId, string incompleteStockMode, bool autoAllocate, Guid? userId, string? allocateMode = null, CancellationToken ct = default, string? docLanguage = null) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"MERGE oms.OwnerSettings WITH (HOLDLOCK) AS t
              USING (SELECT @ownerId AS OwnerId) AS src ON t.OwnerId = src.OwnerId
              WHEN MATCHED THEN UPDATE SET IncompleteStockMode = @incompleteStockMode, AutoAllocate = @autoAllocate,
                  AllocateMode = COALESCE(@allocateMode, t.AllocateMode), DocLanguage = COALESCE(@docLanguage, t.DocLanguage), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = t.Version + 1
              WHEN NOT MATCHED THEN INSERT (OwnerId, IncompleteStockMode, AutoAllocate, AllocateMode, DocLanguage, CreatedBy)
                  VALUES (@ownerId, @incompleteStockMode, @autoAllocate, COALESCE(@allocateMode, 'Partial'), COALESCE(@docLanguage, 'th'), @userId);",
            new { ownerId, incompleteStockMode, autoAllocate, userId, allocateMode, docLanguage }, cancellationToken: ct));

    public async Task<bool> SaveShopSettingsAsync(Guid ownerId, Guid shopId, string incompleteStockMode, bool allowSplit, Guid? userId, string? allocateMode = null, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.Shops SET IncompleteStockMode = @incompleteStockMode, AllowSplitShipment = @allowSplit,
                  AllocateMode = COALESCE(@allocateMode, AllocateMode),
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @shopId AND OwnerId = @ownerId",
            new { ownerId, shopId, incompleteStockMode, allowSplit, userId, allocateMode }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<WarehouseNameRow>> GetWarehouseNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return Array.Empty<WarehouseNameRow>();
        return (await _db.QueryAsync<WarehouseNameRow>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Warehouses WHERE Id IN @ids", new { ids }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<OwnerOrderRef>> GetStockHoldQueueAsync(TimeSpan idle, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerOrderRef>(new CommandDefinition(
            $@"SELECT TOP (@top) o.OwnerId, o.Id AS OrderId
              FROM oms.ChannelOrders o
              CROSS APPLY (SELECT MAX(COALESCE(h.UpdatedAt, h.CreatedAt)) AS Touched,
                                  SUM(CASE WHEN h.ReasonCode IN {StockReasons} THEN 0 ELSE 1 END) AS Other
                           FROM oms.ChannelOrderHolds h
                           WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open') x
              WHERE o.Status = 'OnHold' AND x.Other = 0 AND x.Touched < DATEADD(SECOND, -@idleSec, SYSUTCDATETIME())
                AND EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h
                            WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open' AND h.ReasonCode IN {StockReasons})
              ORDER BY o.ShipByDeadline, o.OrderedAt",
            new { top, idleSec = (int)idle.TotalSeconds }, cancellationToken: ct))).ToList();

    public async Task<(int StockHolds, int OtherHolds)> CountOpenHoldsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        await _db.QuerySingleAsync<(int, int)>(new CommandDefinition(
            $@"SELECT ISNULL(SUM(CASE WHEN h.ReasonCode IN {StockReasons} THEN 1 ELSE 0 END), 0),
                      ISNULL(SUM(CASE WHEN h.ReasonCode IN {StockReasons} THEN 0 ELSE 1 END), 0)
              FROM oms.ChannelOrderHolds h
              JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open'",
            new { ownerId, orderId }, cancellationToken: ct));

    public Task<int> TouchStockHoldsAsync(Guid ownerId, Guid orderId, string? reasonCode, string? detail, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            $@"UPDATE h SET ReasonCode = COALESCE(@reasonCode, h.ReasonCode),
                         Detail = CASE WHEN @reasonCode IS NULL THEN h.Detail ELSE @detail END, UpdatedAt = SYSUTCDATETIME(), Version = h.Version + 1
              FROM oms.ChannelOrderHolds h
              JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open' AND h.ReasonCode IN {StockReasons}",
            new { ownerId, orderId, reasonCode, detail }, cancellationToken: ct));

    public Task<int> ResolveStockHoldsAsync(Guid ownerId, Guid orderId, string action, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            $@"UPDATE h SET Status = 'Resolved', ResolutionAction = @action, ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @userId,
                         UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = h.Version + 1
              FROM oms.ChannelOrderHolds h
              JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open' AND h.ReasonCode IN {StockReasons}",
            new { ownerId, orderId, action, userId }, cancellationToken: ct));

    public async Task<IReadOnlyList<Guid>> GetAllocationQueueAsync(int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<Guid>(new CommandDefinition(
            @"SELECT TOP (@top) so.Id
              FROM oms.FulfillmentOrders fo
              JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
              LEFT JOIN oms.OwnerSettings os ON os.OwnerId = fo.OwnerId
              WHERE fo.Status IN ('SentToWms', 'Allocated') AND so.Status IN ('Open', 'Allocating')
                AND ISNULL(os.AutoAllocate, 1) = 1
              ORDER BY CASE so.Status WHEN 'Open' THEN 0 ELSE 1 END, so.ShipByDeadline, so.CreatedAt",
            new { top }, cancellationToken: ct))).ToList();

    public async Task<IReadOnlySet<Guid>> GetFullOnlySalesOrdersAsync(IReadOnlyCollection<Guid> salesOrderIds, CancellationToken ct = default)
    {
        if (salesOrderIds.Count == 0) return new HashSet<Guid>();
        return (await _db.QueryAsync<Guid>(new CommandDefinition(
            @"SELECT fo.SalesOrderId
              FROM oms.FulfillmentOrders fo
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
              LEFT JOIN oms.Shops sh ON sh.Id = co.ShopId
              LEFT JOIN oms.OwnerSettings os ON os.OwnerId = fo.OwnerId
              WHERE fo.SalesOrderId IN @salesOrderIds
                AND (CASE WHEN sh.AllocateMode IN ('Partial','FullOnly') THEN sh.AllocateMode ELSE ISNULL(os.AllocateMode, 'Partial') END) = 'FullOnly'",
            new { salesOrderIds }, cancellationToken: ct))).ToHashSet();
    }

    public Task<int> MarkCancelRequestedAsync(Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.FulfillmentOrders
              SET Status = 'CancelRequested', CancelRequestedAt = ISNULL(CancelRequestedAt, SYSUTCDATETIME()),
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE ChannelOrderId = @orderId AND OwnerId = @ownerId
                AND Status NOT IN ('CancelRequested', 'Cancelled', 'Shipped', 'Delivered', 'Returned')",
            new { ownerId, orderId, userId }, cancellationToken: ct));

    private const string PartSelect = @"
        SELECT fo.Id, fo.ChannelOrderId, fo.FulfillmentNumber, fo.Status, fo.WmsCancelResult,
               fo.SalesOrderId, so.SoNumber, so.Status AS SoStatus, fo.ExternalConnectionId, fo.ExternalAckedAt
        FROM oms.FulfillmentOrders fo
        LEFT JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId";

    public async Task<IReadOnlyList<CancelPartRow>> GetCancelPartsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<CancelPartRow>(new CommandDefinition(
            PartSelect + " WHERE fo.ChannelOrderId = @orderId AND fo.OwnerId = @ownerId ORDER BY fo.Sequence",
            new { ownerId, orderId }, cancellationToken: ct))).ToList();

    public Task<CancelPartRow?> GetCancelPartAsync(Guid ownerId, Guid fulfillmentOrderId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<CancelPartRow?>(new CommandDefinition(
            PartSelect + " WHERE fo.Id = @fulfillmentOrderId AND fo.OwnerId = @ownerId",
            new { ownerId, fulfillmentOrderId }, cancellationToken: ct));

    public async Task<bool> SetCancelResultAsync(Guid ownerId, Guid fulfillmentOrderId, string newStatus, string result, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE fo SET Status = @newStatus, WmsCancelResult = @result, WmsCancelConfirmedAt = SYSUTCDATETIME(),
                     ShippedAt = CASE WHEN @newStatus = 'Shipped'
                                      THEN COALESCE(fo.ShippedAt, (SELECT TOP (1) s.ShippedAt FROM outbound.Shipments s
                                                                   WHERE s.SalesOrderId = fo.SalesOrderId AND s.Status = 'Shipped'), SYSUTCDATETIME())
                                      ELSE fo.ShippedAt END,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = fo.Version + 1
              FROM oms.FulfillmentOrders fo
              WHERE fo.Id = @fulfillmentOrderId AND fo.OwnerId = @ownerId AND fo.Status = 'CancelRequested'",
            new { ownerId, fulfillmentOrderId, newStatus, result, userId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<OwnerOrderRef>> GetCancelQueueAsync(int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerOrderRef>(new CommandDefinition(
            @"SELECT TOP (@top) o.OwnerId, o.Id AS OrderId
              FROM oms.ChannelOrders o
              WHERE o.Status = 'CancelRequested'
                AND EXISTS (SELECT 1 FROM oms.FulfillmentOrders fo WHERE fo.ChannelOrderId = o.Id)
                AND (
                    -- a part not told yet
                    EXISTS (SELECT 1 FROM oms.FulfillmentOrders fo WHERE fo.ChannelOrderId = o.Id
                            AND fo.Status NOT IN ('CancelRequested', 'Cancelled', 'Shipped', 'Delivered', 'Returned'))
                    -- a part the system can stop (or that shipped meanwhile)
                 OR EXISTS (SELECT 1 FROM oms.FulfillmentOrders fo
                            LEFT JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
                            WHERE fo.ChannelOrderId = o.Id AND fo.Status = 'CancelRequested'
                              AND ((so.Id IS NULL AND (fo.ExternalConnectionId IS NULL OR fo.ExternalAckedAt IS NULL))
                                   OR so.Status NOT IN ('Picked', 'PartiallyPicked', 'Packed')))
                    -- every part answered: finish the order
                 OR NOT EXISTS (SELECT 1 FROM oms.FulfillmentOrders fo WHERE fo.ChannelOrderId = o.Id AND fo.Status = 'CancelRequested'))
              ORDER BY o.CancelRequestedAt",
            new { top }, cancellationToken: ct))).ToList();
}
