using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Outbound.PackStation;

// Scan-to-pack data access: core plumbing + order lookups. Cartons/items in .Cartons.cs,
// serials in .Serials.cs, stations/boxes/settings in .Setup.cs.
internal sealed partial class PackStationRepository : IPackStationRepository
{
    private readonly IDbConnection _db;
    private IDbTransaction? _tx;

    public PackStationRepository(IDbConnection db) => _db = db;

    private void EnsureOpen()
    {
        if (_db.State != ConnectionState.Open) (_db as SqlConnection)?.Open();
    }

    private CommandDefinition Cmd(string sql, object? args, CancellationToken ct) =>
        new(sql, args, _tx, cancellationToken: ct);

    public Task BeginAsync(CancellationToken ct = default)
    {
        EnsureOpen();
        _tx ??= _db.BeginTransaction(IsolationLevel.ReadCommitted);
        return Task.CompletedTask;
    }

    public Task CommitAsync()
    {
        _tx?.Commit();
        _tx?.Dispose();
        _tx = null;
        return Task.CompletedTask;
    }

    public void Rollback()
    {
        try { _tx?.Rollback(); } catch { /* already rolled back by SQL Server (XACT_ABORT / THROW) */ }
        _tx?.Dispose();
        _tx = null;
    }

    public void Dispose()
    {
        Rollback();
        _db.Dispose();
    }

    // Every identifier an operator can scan to start an order: pack no., SO no., OMS fulfillment no.,
    // platform order number / id. UNION ALL so each branch seeks its own index.
    private const string ScanOrderIds = @"
        SELECT Id FROM outbound.SalesOrders WHERE SoNumber = @v
        UNION ALL SELECT SalesOrderId FROM outbound.PackTasks WHERE PackNumber = @v
        UNION ALL SELECT SalesOrderId FROM oms.FulfillmentOrders WHERE FulfillmentNumber = @v AND SalesOrderId IS NOT NULL
        UNION ALL SELECT fo.SalesOrderId FROM oms.ChannelOrders co JOIN oms.FulfillmentOrders fo ON fo.ChannelOrderId = co.Id
                  WHERE co.ExternalOrderNumber = @v AND fo.SalesOrderId IS NOT NULL
        UNION ALL SELECT fo.SalesOrderId FROM oms.ChannelOrders co JOIN oms.FulfillmentOrders fo ON fo.ChannelOrderId = co.Id
                  WHERE co.ExternalOrderId = @v AND fo.SalesOrderId IS NOT NULL";

    public async Task<PackTaskRef?> FindPackTaskByScanAsync(string value, Guid warehouseId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<PackTaskRef>(Cmd($@"
            SELECT TOP 1 pt.Id PackTaskId, pt.PackNumber, pt.Status, so.Id SalesOrderId, so.SoNumber, so.Status SoStatus, so.WarehouseId
            FROM outbound.SalesOrders so
            JOIN outbound.PackTasks pt ON pt.SalesOrderId = so.Id
            WHERE so.WarehouseId = @wh AND so.Id IN ({ScanOrderIds})
            ORDER BY CASE pt.Status WHEN 'Pending' THEN 0 WHEN 'Packed' THEN 1 ELSE 2 END, pt.GeneratedAt DESC",
            new { v = value, wh = warehouseId }, ct));
    }

    public async Task<SalesOrderRef?> FindSalesOrderByScanAsync(string value, Guid warehouseId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<SalesOrderRef>(Cmd($@"
            SELECT TOP 1 so.Id SalesOrderId, so.SoNumber, so.Status, so.WarehouseId
            FROM outbound.SalesOrders so
            WHERE so.WarehouseId = @wh AND so.Id IN ({ScanOrderIds})",
            new { v = value, wh = warehouseId }, ct));
    }

    public async Task<Guid?> FindLatestPendingTaskAsync(Guid salesOrderId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.ExecuteScalarAsync<Guid?>(Cmd(
            "SELECT TOP 1 Id FROM outbound.PackTasks WHERE SalesOrderId = @s AND Status = 'Pending' ORDER BY GeneratedAt DESC",
            new { s = salesOrderId }, ct));
    }

    public async Task<PackOrderHeader?> GetOrderHeaderAsync(Guid packTaskId, CancellationToken ct = default)
    {
        EnsureOpen();
        return await _db.QueryFirstOrDefaultAsync<PackOrderHeader>(Cmd(@"
            SELECT TOP 1 pt.Id PackTaskId, pt.PackNumber, pt.Status, so.Id SalesOrderId, so.SoNumber, so.WarehouseId,
                   o.Id OwnerId, o.Code OwnerCode, o.Name OwnerName, cu.Name CustomerName,
                   COALESCE(co.ExternalOrderNumber, co.ExternalOrderId) ExternalOrderNumber,
                   ch.Code ChannelCode, ch.Name ChannelName, sh.ShopName ShopName,
                   co.RecipientName, co.Province,
                   COALESCE(car.Name, fo.CarrierName, co.PlatformCarrierName) CarrierName,
                   COALESCE(co.ShipByDeadline, so.ShipByDeadline) ShipByDeadline,
                   ISNULL(fo.CodAmount, 0) CodAmount
            FROM outbound.PackTasks pt
            JOIN outbound.SalesOrders so ON so.Id = pt.SalesOrderId
            JOIN master.Customers cu ON cu.Id = so.CustomerId
            CROSS APPLY (SELECT TOP 1 l.OwnerId FROM outbound.PackTaskLines l WHERE l.PackTaskId = pt.Id ORDER BY l.LineNumber) lo
            JOIN master.Owners o ON o.Id = lo.OwnerId
            LEFT JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = so.Id
            LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
            LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
            LEFT JOIN oms.Shops sh ON sh.Id = co.ShopId
            LEFT JOIN outbound.Shipments shp ON shp.SalesOrderId = so.Id AND shp.Status <> 'Cancelled'
            LEFT JOIN master.Carriers car ON car.Id = shp.CarrierId
            WHERE pt.Id = @id", new { id = packTaskId }, ct));
    }

    public async Task<IReadOnlyList<PackLineRow>> GetLinesAsync(Guid packTaskId, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<PackLineRow>(Cmd(@"
            SELECT l.Id, l.LineNumber, l.ProductId, l.OwnerId, l.UomId, p.Code ProductCode, p.Name ProductName,
                   (SELECT TOP 1 b.Barcode FROM master.ProductBarcodes b
                     WHERE b.ProductId = l.ProductId AND b.IsActive = 1 ORDER BY b.IsPrimary DESC) Barcode,
                   u.Code UomCode, p.TrackingMethod, l.PickedQuantity,
                   ISNULL((SELECT SUM(cl.Quantity) FROM outbound.CartonLines cl WHERE cl.PackTaskLineId = l.Id), 0) PackedSoFar
            FROM outbound.PackTaskLines l
            JOIN master.Products p ON p.Id = l.ProductId
            JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
            WHERE l.PackTaskId = @id
            ORDER BY l.LineNumber", new { id = packTaskId }, ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<ScanLogRow>> GetScanLogAsync(Guid packTaskId, int take, CancellationToken ct = default)
    {
        EnsureOpen();
        var rows = await _db.QueryAsync<ScanLogRow>(Cmd(@"
            SELECT TOP (@take) e.Id, e.Action, e.RawValue, e.Result, e.Reason, e.Quantity, c.CartonNumber,
                   COALESCE(u.FullName, u.Email) UserName, e.At
            FROM outbound.PackScanEvents e
            LEFT JOIN outbound.Cartons c ON c.Id = e.CartonId
            LEFT JOIN security.Users u ON u.Id = e.UserId
            WHERE e.PackTaskId = @id
            ORDER BY e.Id DESC", new { id = packTaskId, take }, ct));
        return rows.AsList();
    }

    public async Task AppendScanEventAsync(ScanEventEntry e, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            INSERT INTO outbound.PackScanEvents (PackTaskId, CartonId, StationSessionId, OwnerId, Action, RawValue,
                   ProductId, Quantity, Result, Reason, UserId, DeviceId, CorrelationId)
            VALUES (@PackTaskId, @CartonId, @StationSessionId, @OwnerId, @Action, LEFT(@RawValue, 200),
                   @ProductId, @Quantity, @Result, LEFT(@Reason, 300), @UserId, @DeviceId, @CorrelationId)", e, ct));
    }

    public async Task CompleteOrderAsync(Guid packTaskId, string? shortReason, Guid? userId, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            UPDATE l SET PackedQuantity = CASE WHEN x.Q > 0 THEN x.Q END,
                   LineStatus = CASE WHEN x.Q > 0 THEN 'Packed' ELSE 'Skipped' END,
                   ShortPackReason = CASE WHEN x.Q < l.PickedQuantity THEN LEFT(@reason, 500) END,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            FROM outbound.PackTaskLines l
            CROSS APPLY (SELECT ISNULL(SUM(cl.Quantity), 0) Q FROM outbound.CartonLines cl
                         JOIN outbound.Cartons c ON c.Id = cl.CartonId AND c.Status = 'Closed'
                         WHERE cl.PackTaskLineId = l.Id) x
            WHERE l.PackTaskId = @t;
            UPDATE outbound.PackTasks SET Status = 'Packed', PackedAt = SYSUTCDATETIME(), PackedBy = @u,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
            WHERE Id = @t AND Status = 'Pending';
            IF @@ROWCOUNT = 0 THROW 51010, 'Pack task is no longer pending.', 1;
            UPDATE so SET Status = 'Packed', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = so.Version + 1
            FROM outbound.SalesOrders so JOIN outbound.PackTasks pt ON pt.SalesOrderId = so.Id
            WHERE pt.Id = @t AND so.Status IN ('Picked', 'PartiallyPicked');",
            new { t = packTaskId, reason = shortReason, u = userId }, ct));
    }

    public async Task AddOutboxAsync(string eventType, string aggregateType, Guid aggregateId, Guid? ownerId, string payloadJson, CancellationToken ct = default)
    {
        EnsureOpen();
        await _db.ExecuteAsync(Cmd(@"
            INSERT INTO outbound.IntegrationOutbox (EventType, AggregateType, AggregateId, OwnerId, PayloadJson)
            VALUES (@eventType, @aggregateType, @aggregateId, @ownerId, @payloadJson)",
            new { eventType, aggregateType, aggregateId, ownerId, payloadJson }, ct));
    }
}

public sealed class PackStationRepositoryFactory : IPackStationRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public PackStationRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IPackStationRepository For(Guid tenantId) => new PackStationRepository(_connections.CreateConnection(tenantId));
}
