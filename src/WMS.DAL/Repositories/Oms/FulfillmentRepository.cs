using WMS.Common.Inventory;
using System.Data;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// oms.FulfillmentOrders / FulfillmentOrderLines: the part of a channel order
// shipped from one warehouse, linked 1:1 to an outbound.SalesOrder. Every
// method that touches orders filters by OwnerId.
internal sealed class FulfillmentRepository : IFulfillmentRepository
{
    private readonly IDbConnection _db;

    public FulfillmentRepository(IDbConnection db) => _db = db;

    public Task<RoutingOrderRow?> GetRoutingOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<RoutingOrderRow?>(new CommandDefinition(
            @"SELECT o.Id, o.OwnerId, o.ShopId, c.Code AS ChannelCode, o.Status, o.Version,
                     o.ExternalOrderId, o.ExternalOrderNumber, o.OrderedAt, o.ShipByDeadline,
                     o.DeliveryMethod, o.CodAmount, s.AllowSplitShipment,
                     CASE WHEN s.IncompleteStockMode <> 'Inherit' THEN s.IncompleteStockMode
                          ELSE ISNULL(os.IncompleteStockMode, 'HoldForDecision') END AS IncompleteStockMode,
                     ISNULL(os.AutoAllocate, 1) AS AutoAllocate,
                     (SELECT COUNT(*) FROM oms.ChannelOrderHolds h
                      WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open') AS OpenHolds
              FROM oms.ChannelOrders o
              JOIN oms.Shops s ON s.Id = o.ShopId
              JOIN master.Channels c ON c.Id = o.ChannelId
              LEFT JOIN oms.OwnerSettings os ON os.OwnerId = o.OwnerId
              WHERE o.Id = @orderId AND o.OwnerId = @ownerId",
            new { ownerId, orderId }, cancellationToken: ct));

    public async Task<IReadOnlyList<RoutingLineRow>> GetRoutingLinesAsync(Guid ownerId, Guid orderId, CancellationToken ct = default)
    {
        // The line's own mapping wins (set when the line was resolved); otherwise
        // the item's current mapping. Quantities are in warehouse units:
        // Single = sold qty x QuantityPerUnit, Bundle = sold qty x component qty.
        var rows = await _db.QueryAsync<RoutingLineRow>(new CommandDefinition(
            @"SELECT l.Id AS ChannelOrderLineId, l.LineNumber, l.ItemName, l.SellerSku,
                     m.Id AS MappingId,
                     COALESCE(c.ProductId, m.ProductId) AS ProductId,
                     COALESCE(c.UomId, m.UomId) AS UomId,
                     p.Code AS ProductCode,
                     (l.Quantity - l.CancelledQty) *
                        CASE WHEN m.MappingType = 'Bundle' THEN c.Quantity ELSE ISNULL(m.QuantityPerUnit, 0) END AS Quantity,
                     CASE WHEN m.MappingType = 'Bundle' THEN m.Id END AS FromBundleSkuMappingId,
                     CASE WHEN m.MappingType = 'Bundle' THEN NULL ELSE l.LotCriteria END AS LotCriteria
              FROM oms.ChannelOrderLines l
              JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId
              OUTER APPLY (
                  SELECT TOP (1) sm.Id, sm.MappingType, sm.ProductId, sm.UomId, sm.QuantityPerUnit
                  FROM oms.SkuMappings sm
                  WHERE sm.OwnerId = o.OwnerId
                    AND ((l.SkuMappingId IS NOT NULL AND sm.Id = l.SkuMappingId)
                      OR (l.SkuMappingId IS NULL AND sm.ChannelItemId = l.ChannelItemId
                          AND sm.EffectiveTo IS NULL AND sm.Status = 'Active'))
              ) m
              LEFT JOIN oms.SkuMappingComponents c ON c.SkuMappingId = m.Id AND m.MappingType = 'Bundle'
              LEFT JOIN master.Products p ON p.Id = COALESCE(c.ProductId, m.ProductId)
              WHERE l.ChannelOrderId = @orderId AND o.OwnerId = @ownerId
                AND l.Status = 'Active' AND l.Quantity > l.CancelledQty AND l.LineKind <> 'Kit'
              ORDER BY l.LineNumber, p.Code",
            new { ownerId, orderId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Guid>> GetCandidateWarehousesAsync(Guid ownerId, Guid shopId, CancellationToken ct = default, bool externalOnly = false)
    {
        // Shop warehouses if the shop has any; else the Owner's warehouses; else
        // every active warehouse (no routing set up yet: stock decides).
        var rows = await _db.QueryAsync<Guid>(new CommandDefinition(
            @"WITH sw AS (
                  SELECT x.WarehouseId, x.Priority FROM oms.ShopWarehouses x
                  JOIN oms.Shops s ON s.Id = x.ShopId AND s.OwnerId = @ownerId
                  WHERE x.ShopId = @shopId AND x.IsActive = 1),
              ow AS (
                  SELECT x.WarehouseId, x.RoutingPriority AS Priority FROM oms.OwnerWarehouseSettings x
                  WHERE x.OwnerId = @ownerId AND x.IsActive = 1),
              pick AS (
                  SELECT WarehouseId, Priority FROM sw
                  UNION ALL
                  SELECT WarehouseId, Priority FROM ow WHERE NOT EXISTS (SELECT 1 FROM sw)
                  UNION ALL
                  SELECT w.Id, 100 FROM master.Warehouses w
                  WHERE NOT EXISTS (SELECT 1 FROM sw) AND NOT EXISTS (SELECT 1 FROM ow))
              SELECT p.WarehouseId
              FROM pick p JOIN master.Warehouses w ON w.Id = p.WarehouseId AND w.IsActive = 1
              WHERE @externalOnly = 0 OR EXISTS (
                  SELECT 1 FROM oms.ExternalWmsWarehouses ew
                  JOIN oms.ExternalWmsConnections c ON c.Id = ew.ConnectionId AND c.IsActive = 1
                  WHERE ew.WarehouseId = p.WarehouseId)
              ORDER BY p.Priority, w.Code",
            new { ownerId, shopId, externalOnly }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<WarehouseQtyRow>> GetFreeStockAsync(
        Guid ownerId, IReadOnlyCollection<Guid> warehouseIds, IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        if (warehouseIds.Count == 0 || productIds.Count == 0) return Array.Empty<WarehouseQtyRow>();

        // Free = what WMS allocation could take (OnHand - Allocated, any location
        // of the warehouse, same rule as IStockRepository.GetAllocationCandidatesAsync)
        // minus OMS demand already sent to that warehouse but not yet allocated
        // or picked there.
        // A warehouse run by an external WMS: free = what that system last reported
        // (it excludes orders it had taken by then) minus our parts it has not
        // taken yet or took after that report.
        var rows = await _db.QueryAsync<WarehouseQtyRow>(new CommandDefinition(
            @"WITH ext AS (
                  SELECT ew.WarehouseId FROM oms.ExternalWmsWarehouses ew
                  JOIN oms.ExternalWmsConnections c ON c.Id = ew.ConnectionId AND c.IsActive = 1
                  WHERE ew.WarehouseId IN @warehouseIds),
              -- everything in base units (migration 040): WMS stock is base already, external
              -- stock and OMS lines are converted with the Pack Key factor.
              stock AS (
                  SELECT u.WarehouseId, u.ProductId, SUM(u.Qty) AS Qty FROM (
                      SELECT loc.WarehouseId, s.ProductId, s.QuantityOnHand - s.QuantityAllocated AS Qty
                      FROM inventory.Stock s
                      JOIN master.Locations loc ON loc.Id = s.LocationId
                      WHERE s.OwnerId = @ownerId AND s.ProductId IN @productIds AND loc.WarehouseId IN @warehouseIds
                        AND loc.WarehouseId NOT IN (SELECT WarehouseId FROM ext)
                      UNION ALL
                      SELECT x.WarehouseId, x.ProductId, x.Available * ISNULL(f.Factor, 1)
                      FROM oms.ExternalStock x
                      OUTER APPLY master.tvf_UomFactor(x.ProductId, x.UomId) f
                      WHERE x.OwnerId = @ownerId AND x.ProductId IN @productIds AND x.WarehouseId IN (SELECT WarehouseId FROM ext)) u
                  GROUP BY u.WarehouseId, u.ProductId),
              demand AS (
                  SELECT fo.WarehouseId, fol.ProductId,
                         SUM(CASE WHEN d.OpenQty > 0 THEN d.OpenQty ELSE 0 END) AS Qty
                  FROM oms.FulfillmentOrderLines fol
                  JOIN oms.FulfillmentOrders fo ON fo.Id = fol.FulfillmentOrderId
                  OUTER APPLY master.tvf_UomFactor(fol.ProductId, fol.UomId) f
                  LEFT JOIN outbound.SalesOrderLines sol ON sol.Id = fol.SalesOrderLineId
                  LEFT JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
                  LEFT JOIN oms.ExternalStock xs ON fo.ExternalConnectionId IS NOT NULL AND xs.WarehouseId = fo.WarehouseId
                       AND xs.OwnerId = fo.OwnerId AND xs.ProductId = fol.ProductId AND xs.UomId = fol.UomId
                  CROSS APPLY (SELECT CASE
                      WHEN fo.ExternalConnectionId IS NULL
                          THEN fol.Quantity * ISNULL(f.Factor, 1) - ISNULL(sol.AllocatedQuantity, 0) - ISNULL(sol.PickedQuantity, 0)
                      WHEN fo.ExternalAckedAt IS NULL OR xs.ReportedAt IS NULL OR fo.ExternalAckedAt > xs.ReportedAt
                          THEN fol.Quantity * ISNULL(f.Factor, 1)
                      ELSE 0 END AS OpenQty) d
                  WHERE fo.OwnerId = @ownerId AND fol.ProductId IN @productIds AND fo.WarehouseId IN @warehouseIds
                    AND fo.Status NOT IN ('Cancelled', 'Shipped', 'Delivered', 'Returned')
                    AND (so.Id IS NULL OR so.Status <> 'Cancelled')
                  GROUP BY fo.WarehouseId, fol.ProductId),
              free AS (
                  SELECT s.WarehouseId, s.ProductId, s.Qty - ISNULL(d.Qty, 0) AS Qty
                  FROM stock s
                  LEFT JOIN demand d ON d.WarehouseId = s.WarehouseId AND d.ProductId = s.ProductId)
              -- one row per unit on the product's Pack Key (level 1 = base), quantity in that unit
              SELECT fr.WarehouseId, fr.ProductId, l.UomId, fr.Qty / l.QtyPerBase AS Quantity
              FROM free fr
              JOIN master.Products p ON p.Id = fr.ProductId
              JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND (l.IsActive = 1 OR l.UomId = p.BaseUomId)",
            new { ownerId, warehouseIds, productIds }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<WarehouseQtyRow>> GetLotFreeStockAsync(
        Guid ownerId, IReadOnlyCollection<Guid> warehouseIds, Guid productId, string lotCriteria, CancellationToken ct = default)
    {
        var criteria = LotCriteria.Parse(lotCriteria);
        if (warehouseIds.Count == 0 || criteria.Count == 0) return Array.Empty<WarehouseQtyRow>();
        var (lotSql, lotParams) = LotCriteria.ToSql(criteria, "lot");
        var p = new DynamicParameters(new { ownerId, warehouseIds, productId, crit = LotCriteria.ToJson(criteria) });
        foreach (var kv in lotParams) p.Add(kv.Key, kv.Value);

        // Same allocatable rules as IStockRepository.GetAllocationCandidatesAsync (lot Active and not
        // expired, location active, not quarantine/transit, pallet not on hold) plus the lot filter.
        // Open demand = OMS lines already sent to that warehouse with the SAME criteria, not yet
        // allocated or picked. An external WMS has no lot detail: its product free stock stands in.
        // Seeks: IX_Stock_AllocPool (ProductId, OwnerId, UomId); lots by PK.
        var rows = await _db.QueryAsync<WarehouseQtyRow>(new CommandDefinition(
            @"WITH ext AS (
                  SELECT ew.WarehouseId FROM oms.ExternalWmsWarehouses ew
                  JOIN oms.ExternalWmsConnections c ON c.Id = ew.ConnectionId AND c.IsActive = 1
                  WHERE ew.WarehouseId IN @warehouseIds),
              stock AS (
                  SELECT u.WarehouseId, SUM(u.Qty) AS Qty FROM (
                      SELECT loc.WarehouseId, s.QuantityOnHand - s.QuantityAllocated AS Qty
                      FROM inventory.Stock s
                      JOIN master.Locations loc ON loc.Id = s.LocationId
                      JOIN master.Zones z ON z.Id = loc.ZoneId
                      JOIN inventory.Lots lot ON lot.Id = s.LotId
                      LEFT JOIN inventory.Pallets lpn ON lpn.Id = s.PalletId
                      LEFT JOIN inventory.Pallets lpnp ON lpnp.Id = lpn.ParentPalletId
                      WHERE s.ProductId = @productId AND s.OwnerId = @ownerId AND loc.WarehouseId IN @warehouseIds
                        AND loc.WarehouseId NOT IN (SELECT WarehouseId FROM ext)
                        AND s.QuantityOnHand > s.QuantityAllocated
                        AND loc.IsActive = 1 AND loc.Status = 'Active'
                        AND z.Type NOT IN ('Quarantine', 'Transit')
                        AND (s.PalletId IS NULL OR (lpn.Status NOT IN ('Hold', 'Damaged') AND (lpnp.Id IS NULL OR lpnp.Status NOT IN ('Hold', 'Damaged'))))
                        AND lot.Status = 'Active'
                        AND (lot.ExpiryDate IS NULL OR lot.ExpiryDate >= CAST(SYSUTCDATETIME() AS date))" + lotSql + @"
                      UNION ALL
                      SELECT x.WarehouseId, x.Available * ISNULL(f.Factor, 1)
                      FROM oms.ExternalStock x
                      OUTER APPLY master.tvf_UomFactor(x.ProductId, x.UomId) f
                      WHERE x.OwnerId = @ownerId AND x.ProductId = @productId AND x.WarehouseId IN (SELECT WarehouseId FROM ext)) u
                  GROUP BY u.WarehouseId),
              demand AS (
                  SELECT fo.WarehouseId,
                         SUM(CASE WHEN d.OpenQty > 0 THEN d.OpenQty ELSE 0 END) AS Qty
                  FROM oms.FulfillmentOrderLines fol
                  JOIN oms.FulfillmentOrders fo ON fo.Id = fol.FulfillmentOrderId
                  JOIN outbound.SalesOrderLines sol ON sol.Id = fol.SalesOrderLineId AND sol.LotCriteria = @crit
                  JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
                  OUTER APPLY master.tvf_UomFactor(fol.ProductId, fol.UomId) f
                  CROSS APPLY (SELECT fol.Quantity * ISNULL(f.Factor, 1) - sol.AllocatedQuantity - sol.PickedQuantity AS OpenQty) d
                  WHERE fo.OwnerId = @ownerId AND fol.ProductId = @productId AND fo.WarehouseId IN @warehouseIds
                    AND fo.ExternalConnectionId IS NULL
                    AND fo.Status NOT IN ('Cancelled', 'Shipped', 'Delivered', 'Returned')
                    AND so.Status <> 'Cancelled'
                  GROUP BY fo.WarehouseId)
              SELECT s.WarehouseId, p.Id AS ProductId, l.UomId, (s.Qty - ISNULL(d.Qty, 0)) / l.QtyPerBase AS Quantity
              FROM stock s
              LEFT JOIN demand d ON d.WarehouseId = s.WarehouseId
              JOIN master.Products p ON p.Id = @productId
              JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND (l.IsActive = 1 OR l.UomId = p.BaseUomId)",
            p, cancellationToken: ct));
        return rows.ToList();
    }

    public Task AcquireRoutingLockAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (Transaction.Current is null)
            throw new InvalidOperationException("Routing lock needs an ambient transaction.");
        // Two routings for the same Owner would both see the same free stock;
        // serialise them for the rest of the transaction.
        return _db.ExecuteAsync(new CommandDefinition(
            @"DECLARE @r INT;
              EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
              IF @r < 0 THROW 50010, 'Another routing for this owner is still running; try again.', 1;",
            new { res = $"oms-route:{ownerId:N}" }, cancellationToken: ct));
    }

    public async Task<(Guid Id, string Number)> CreateAsync(
        Guid ownerId, Guid channelOrderId, Guid warehouseId, string deliveryMethod, decimal codAmount,
        string routingStrategy, IReadOnlyList<NewFulfillmentLine> lines, Guid? userId, CancellationToken ct = default)
    {
        if (Transaction.Current is null)
            throw new InvalidOperationException("Creating a fulfilment order needs an ambient transaction.");

        var prefix = $"FO-{DateTime.UtcNow:yyyyMMdd}-";
        var id = Guid.NewGuid();
        var number = await _db.QuerySingleAsync<string>(new CommandDefinition(
            @"DECLARE @n INT = 1 + ISNULL((
                  SELECT MAX(TRY_CAST(SUBSTRING(FulfillmentNumber, LEN(@prefix) + 1, 10) AS INT))
                  FROM oms.FulfillmentOrders WITH (UPDLOCK, HOLDLOCK)
                  WHERE FulfillmentNumber LIKE @prefix + '%'), 0);
              DECLARE @seq INT = 1 + ISNULL((
                  SELECT MAX(Sequence) FROM oms.FulfillmentOrders WITH (UPDLOCK, HOLDLOCK)
                  WHERE ChannelOrderId = @channelOrderId), 0);
              DECLARE @number VARCHAR(50) = @prefix + RIGHT('0000' + CAST(@n AS VARCHAR(10)), CASE WHEN @n > 9999 THEN 10 ELSE 4 END);

              INSERT INTO oms.FulfillmentOrders
                  (Id, FulfillmentNumber, ChannelOrderId, Sequence, OwnerId, WarehouseId, Status,
                   DeliveryMethod, CodAmount, RoutingStrategy, RoutedAt, CreatedBy)
              SELECT @id, @number, o.Id, @seq, o.OwnerId, @warehouseId, 'Pending',
                     @deliveryMethod, @codAmount, @routingStrategy, SYSUTCDATETIME(), @userId
              FROM oms.ChannelOrders o
              WHERE o.Id = @channelOrderId AND o.OwnerId = @ownerId;

              IF @@ROWCOUNT <> 1 THROW 50011, 'Channel order not found for this owner.', 1;
              SELECT @number;",
            new { id, prefix, ownerId, channelOrderId, warehouseId, deliveryMethod, codAmount, routingStrategy, userId },
            cancellationToken: ct));

        foreach (var l in lines)
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.FulfillmentOrderLines
                      (FulfillmentOrderId, LineNumber, ChannelOrderLineId, ProductId, OwnerId, UomId, Quantity, FromBundleSkuMappingId)
                  VALUES (@id, @LineNumber, @ChannelOrderLineId, @ProductId, @ownerId, @UomId, @Quantity, @FromBundleSkuMappingId);",
                new { id, ownerId, l.LineNumber, l.ChannelOrderLineId, l.ProductId, l.UomId, l.Quantity, l.FromBundleSkuMappingId },
                cancellationToken: ct));
        }
        return (id, number);
    }

    public async Task<bool> LinkSalesOrderAsync(
        Guid ownerId, Guid fulfillmentOrderId, Guid salesOrderId, DateTime? shipByDeadline, Guid? userId, CancellationToken ct = default)
    {
        // Sales order lines are created with the same LineNumber as the
        // fulfilment lines, which is how the two are paired here.
        var n = await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.FulfillmentOrders
              SET SalesOrderId = @salesOrderId, Status = 'SentToWms',
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @fulfillmentOrderId AND OwnerId = @ownerId AND Status = 'Pending' AND SalesOrderId IS NULL;

              IF @@ROWCOUNT = 1
              BEGIN
                  UPDATE fol SET SalesOrderLineId = sol.Id
                  FROM oms.FulfillmentOrderLines fol
                  JOIN outbound.SalesOrderLines sol
                    ON sol.SalesOrderId = @salesOrderId AND sol.LineNumber = fol.LineNumber
                  WHERE fol.FulfillmentOrderId = @fulfillmentOrderId;

                  -- Virtual kit components: stamp the kit they belong to (group = kit order line number).
                  UPDATE sol SET LineKind = 'Component', KitProductId = ksm.ProductId, KitGroupNo = k.LineNumber,
                         KitQuantity = (k.Quantity - k.CancelledQty) * ISNULL(kf.Factor, 1), QtyPerKit = c.QtyPerKit
                  FROM oms.FulfillmentOrderLines fol
                  JOIN outbound.SalesOrderLines sol ON sol.Id = fol.SalesOrderLineId
                  JOIN oms.ChannelOrderLines c ON c.Id = fol.ChannelOrderLineId AND c.LineKind = 'Component'
                  JOIN oms.ChannelOrderLines k ON k.Id = c.ParentLineId
                  JOIN oms.SkuMappings ksm ON ksm.Id = k.SkuMappingId
                  OUTER APPLY master.tvf_UomFactor(ksm.ProductId, ksm.UomId) kf
                  WHERE fol.FulfillmentOrderId = @fulfillmentOrderId;

                  UPDATE outbound.SalesOrders SET ShipByDeadline = @shipByDeadline WHERE Id = @salesOrderId;
              END",
            new { ownerId, fulfillmentOrderId, salesOrderId, shipByDeadline, userId }, cancellationToken: ct));
        return n > 0;
    }

    public async Task<IReadOnlyList<FulfillmentOrderView>> GetByChannelOrderAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<FulfillmentOrderView>(new CommandDefinition(
            @"SELECT fo.Id, fo.FulfillmentNumber, fo.Sequence, fo.Status, fo.WarehouseId,
                     w.Code AS WarehouseCode, w.Name AS WarehouseName,
                     fo.SalesOrderId, so.SoNumber, so.Status AS SoStatus,
                     fo.RoutingStrategy, fo.RoutedAt, fo.ShippedAt, fo.CodAmount, fo.WmsCancelResult,
                     fo.ExternalConnectionId, xc.Name AS ExternalConnectionName, fo.ExternalAckedAt, fo.ExternalReference,
                     fo.CarrierName, fo.TrackingNumber,
                     (SELECT COUNT(*) FROM oms.FulfillmentOrderLines l WHERE l.FulfillmentOrderId = fo.Id) AS LineCount,
                     (SELECT ISNULL(SUM(l.Quantity), 0) FROM oms.FulfillmentOrderLines l WHERE l.FulfillmentOrderId = fo.Id) AS TotalQuantity
              FROM oms.FulfillmentOrders fo
              JOIN master.Warehouses w ON w.Id = fo.WarehouseId
              LEFT JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
              LEFT JOIN oms.ExternalWmsConnections xc ON xc.Id = fo.ExternalConnectionId
              WHERE fo.ChannelOrderId = @channelOrderId AND fo.OwnerId = @ownerId
              ORDER BY fo.Sequence",
            new { ownerId, channelOrderId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<int> SyncFromWmsAsync(CancellationToken ct = default)
    {
        // Until WMS writes integration.OutboxEvents (Part C3e), read the sales
        // order status directly. Fulfilment orders follow their sales order;
        // channel orders in the warehouse follow their fulfilment orders.
        var opened = _db.State != ConnectionState.Open;
        if (opened) _db.Open();
        try
        {
            using var tx = Transaction.Current is null ? _db.BeginTransaction() : null;
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE fo SET
                      Status = m.NewStatus,
                      ShippedAt = CASE WHEN m.NewStatus = 'Shipped' THEN COALESCE(sh.ShippedAt, SYSUTCDATETIME()) ELSE fo.ShippedAt END,
                      UpdatedAt = SYSUTCDATETIME(), Version = fo.Version + 1
                  FROM oms.FulfillmentOrders fo
                  JOIN outbound.SalesOrders so ON so.Id = fo.SalesOrderId
                  OUTER APPLY (SELECT TOP (1) s.ShippedAt FROM outbound.Shipments s
                               WHERE s.SalesOrderId = so.Id AND s.Status = 'Shipped') sh
                  CROSS APPLY (SELECT CASE so.Status
                      WHEN 'Open' THEN 'SentToWms'
                      WHEN 'Allocating' THEN 'Allocated' WHEN 'Allocated' THEN 'Allocated'
                      WHEN 'Picking' THEN 'Picking' WHEN 'Picked' THEN 'Picking' WHEN 'PartiallyPicked' THEN 'Picking'
                      WHEN 'Packed' THEN 'Packed'
                      WHEN 'Shipped' THEN 'Shipped'
                      WHEN 'Cancelled' THEN 'Cancelled'
                      ELSE fo.Status END AS NewStatus) m
                  WHERE fo.Status IN ('SentToWms', 'Allocated', 'Picking', 'Packed', 'ReadyToShip')
                    AND m.NewStatus <> fo.Status;",
                transaction: tx, cancellationToken: ct));

            var changed = await _db.QueryAsync<(Guid Id, string FromStatus, string ToStatus)>(new CommandDefinition(
                @"DECLARE @moved TABLE (Id UNIQUEIDENTIFIER, FromStatus VARCHAR(20), ToStatus VARCHAR(20));
                  UPDATE o SET Status = t.ToStatus, UpdatedAt = SYSUTCDATETIME(), Version = o.Version + 1
                  OUTPUT inserted.Id, deleted.Status, inserted.Status INTO @moved
                  FROM oms.ChannelOrders o
                  CROSS APPLY (
                      SELECT SUM(CASE WHEN fo.Status IN ('Shipped', 'Delivered') THEN 1 ELSE 0 END) AS Shipped,
                             SUM(CASE WHEN fo.Status NOT IN ('Shipped', 'Delivered', 'Cancelled', 'Returned') THEN 1 ELSE 0 END) AS OpenParts
                      FROM oms.FulfillmentOrders fo WHERE fo.ChannelOrderId = o.Id) f
                  CROSS APPLY (SELECT CASE
                      WHEN f.Shipped > 0 AND f.OpenParts = 0 THEN 'Shipped'
                      WHEN f.Shipped > 0 THEN 'PartiallyShipped'
                      ELSE o.Status END AS ToStatus) t
                  WHERE o.Status IN ('InFulfillment', 'PartiallyShipped') AND t.ToStatus <> o.Status;

                  INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note)
                  SELECT Id, FromStatus, ToStatus, 'System', 'WMS' FROM @moved;
                  SELECT Id, FromStatus, ToStatus FROM @moved;",
                transaction: tx, cancellationToken: ct));
            tx?.Commit();
            return changed.Count();
        }
        finally
        {
            if (opened) _db.Close();
        }
    }
}
