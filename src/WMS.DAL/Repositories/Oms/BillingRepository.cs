using System.Data;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// 3PL billing. Activities are facts collected from what the warehouse did (receipts, WMS shipments,
// parcels, return receipts, a daily storage count); rate cards price them inside a billing run.
// Every owner-facing call filters by OwnerId. Dates are Bangkok calendar dates (UTC+7).
internal sealed partial class BillingRepository : IBillingRepository
{
    private readonly IDbConnection _db;
    public BillingRepository(IDbConnection db) => _db = db;

    private const string BkkDate = "CAST(DATEADD(HOUR, 7, {0}) AS DATE)";
    private static string Bkk(string col) => string.Format(BkkDate, col);

    // Set-based and idempotent (unique IdempotencyKey). One collector at a time (app lock).
    // sinceUtc bounds the scan of source tables; snapshotDate is the day the storage count is for.
    public Task<BillingCollectResult> CollectAsync(DateTime sinceUtc, DateTime snapshotDate, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.QuerySingleAsync<BillingCollectResult>(new CommandDefinition(
            $@"EXEC sp_getapplock @Resource = 'billing-collect', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
              DECLARE @added INT = 0, @updated INT = 0, @dropped INT = 0;

              -- Receiving: one activity per posted receipt and owner.
              INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit,
                     PieceCount, LineCount, SourceType, SourceId, SourceNumber, IdempotencyKey)
              SELECT x.OwnerId, x.WarehouseId, 'Receiving', {Bkk("x.ReceivedAt")}, x.ReceivedAt, x.Qty, 'Piece', x.Qty, x.Lines,
                     'ReceivingHeader', x.Id, x.ReceivingNumber, x.K
              FROM (SELECT h.Id, h.ReceivingNumber, h.WarehouseId, h.ReceivedAt, l.OwnerId, SUM(l.ReceivedQuantity) Qty, COUNT(*) Lines,
                           CONCAT('ReceivingHeader:', h.Id, ':', l.OwnerId, ':Receiving') K
                    FROM inbound.ReceivingHeaders h JOIN inbound.ReceivingLines l ON l.ReceivingHeaderId = h.Id
                    WHERE h.Status = 'Posted' AND h.ReceivedAt >= @sinceUtc
                    GROUP BY h.Id, h.ReceivingNumber, h.WarehouseId, h.ReceivedAt, l.OwnerId) x
              WHERE x.Qty > 0 AND NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = x.K);
              SET @added += @@ROWCOUNT;

              -- A receipt cancelled after it was collected: drop it while not yet billed.
              DELETE a FROM billing.BillableActivities a
              JOIN inbound.ReceivingHeaders h ON h.Id = a.SourceId
              WHERE a.SourceType = 'ReceivingHeader' AND a.BillingRunId IS NULL AND h.Status = 'Cancelled';
              SET @dropped += @@ROWCOUNT;

              -- Outbound (any WMS shipment, OMS or not): pick per order, pick per piece, pack per carton.
              INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit,
                     PieceCount, LineCount, ParcelCount, SourceType, SourceId, SourceNumber, IdempotencyKey)
              SELECT x.OwnerId, x.WarehouseId, t.ActivityType, {Bkk("x.ShippedAt")}, x.ShippedAt,
                     CASE t.ActivityType WHEN 'PickOrder' THEN 1 WHEN 'PickPiece' THEN x.Qty ELSE x.Cartons END,
                     CASE t.ActivityType WHEN 'PickOrder' THEN 'Order' WHEN 'PickPiece' THEN 'Piece' ELSE 'Parcel' END,
                     x.Qty, x.Lines, x.Cartons, 'Shipment', x.Id, x.Number,
                     CONCAT('Shipment:', x.Id, ':', x.OwnerId, ':', t.ActivityType)
              FROM (SELECT sh.Id, sh.ShippedAt, so.WarehouseId, l.OwnerId,
                           LEFT(COALESCE(MAX(co.ExternalOrderNumber), MAX(co.ExternalOrderId), so.SoNumber), 50) Number,
                           SUM(l.PickedQuantity) Qty, COUNT(*) Lines,
                           (SELECT CASE WHEN COUNT(*) = 0 THEN 1 ELSE COUNT(*) END FROM outbound.Cartons c WHERE c.ShipmentId = sh.Id) Cartons
                    FROM outbound.Shipments sh
                    JOIN outbound.SalesOrders so ON so.Id = sh.SalesOrderId
                    JOIN outbound.SalesOrderLines l ON l.SalesOrderId = so.Id AND l.PickedQuantity > 0
                    LEFT JOIN oms.FulfillmentOrders fo ON fo.SalesOrderId = so.Id
                    LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                    WHERE sh.Status = 'Shipped' AND sh.ShippedAt >= @sinceUtc
                    GROUP BY sh.Id, sh.ShippedAt, so.WarehouseId, so.SoNumber, l.OwnerId) x
              CROSS JOIN (VALUES ('PickOrder'), ('PickPiece'), ('Pack')) t (ActivityType)
              WHERE NOT EXISTS (SELECT 1 FROM billing.BillableActivities a
                                WHERE a.IdempotencyKey = CONCAT('Shipment:', x.Id, ':', x.OwnerId, ':', t.ActivityType));
              SET @added += @@ROWCOUNT;

              -- Shipping: one activity per parcel that left (weight, size, COD, province, cost for surcharges/pass-through).
              DECLARE @parcels TABLE (Id UNIQUEIDENTIFIER PRIMARY KEY, OwnerId UNIQUEIDENTIFIER, WarehouseId UNIQUEIDENTIFIER, LeftAt DATETIME2,
                     Number VARCHAR(100), WeightKg DECIMAL(10,3), Vol DECIMAL(10,3), Longest DECIMAL(10,2), Cod DECIMAL(18,2),
                     Province NVARCHAR(100), Cost DECIMAL(18,2));
              INSERT INTO @parcels
              SELECT p.Id, fo.OwnerId, fo.WarehouseId, COALESCE(p.HandedOverAt, fo.ShippedAt, p.CreatedAt),
                     COALESCE(p.TrackingNumber, p.ParcelNumber), p.WeightKg, p.VolumetricWeightKg,
                     (SELECT MAX(v) FROM (VALUES (p.LengthCm), (p.WidthCm), (p.HeightCm)) d (v)),
                     NULLIF(p.CodAmount, 0), co.Province, p.ShippingCost
              FROM shipping.Parcels p
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
              WHERE p.Status <> 'Cancelled'
                AND (p.Status IN ('HandedOver', 'InTransit', 'Delivered', 'Returning', 'ReturnedToSender', 'Lost')
                     OR fo.Status IN ('Shipped', 'Delivered', 'Returned'))
                AND COALESCE(p.HandedOverAt, fo.ShippedAt, p.CreatedAt) >= @sinceUtc;

              INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit,
                     ParcelCount, WeightKg, VolumetricWeightKg, LongestSideCm, CodAmount, Province, PassThroughCost,
                     SourceType, SourceId, SourceNumber, IdempotencyKey)
              SELECT x.OwnerId, x.WarehouseId, 'Shipping', {Bkk("x.LeftAt")}, x.LeftAt, 1, 'Parcel', 1, x.WeightKg, x.Vol, x.Longest,
                     x.Cod, x.Province, x.Cost, 'Parcel', x.Id, LEFT(x.Number, 50), CONCAT('Parcel:', x.Id, ':Shipping')
              FROM @parcels x
              WHERE NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = CONCAT('Parcel:', x.Id, ':Shipping'));
              SET @added += @@ROWCOUNT;

              -- Weight / cost often arrive after the parcel left: refresh what is not billed yet.
              UPDATE a SET WeightKg = x.WeightKg, VolumetricWeightKg = x.Vol, LongestSideCm = x.Longest, CodAmount = x.Cod,
                     Province = x.Province, PassThroughCost = x.Cost
              FROM billing.BillableActivities a JOIN @parcels x ON x.Id = a.SourceId
              WHERE a.SourceType = 'Parcel' AND a.BillingRunId IS NULL
                AND (ISNULL(a.WeightKg, -1) <> ISNULL(x.WeightKg, -1) OR ISNULL(a.VolumetricWeightKg, -1) <> ISNULL(x.Vol, -1)
                  OR ISNULL(a.LongestSideCm, -1) <> ISNULL(x.Longest, -1) OR ISNULL(a.CodAmount, -1) <> ISNULL(x.Cod, -1)
                  OR ISNULL(a.Province, N'') <> ISNULL(x.Province, N'') OR ISNULL(a.PassThroughCost, -1) <> ISNULL(x.Cost, -1));
              SET @updated += @@ROWCOUNT;

              -- Returns handled: one activity per return receipt and owner.
              INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit,
                     PieceCount, LineCount, SourceType, SourceId, SourceNumber, IdempotencyKey)
              SELECT x.OwnerId, x.WarehouseId, 'ReturnHandling', {Bkk("x.ReceivedAt")}, x.ReceivedAt, x.Qty, 'Piece', x.Qty, x.Lines,
                     'ReturnReceipt', x.Id, x.Number, x.K
              FROM (SELECT rc.Id, rc.WarehouseId, rc.ReceivedAt, l.OwnerId, LEFT(MAX(r.ReturnNumber), 50) Number,
                           SUM(l.Quantity) Qty, COUNT(*) Lines, CONCAT('ReturnReceipt:', rc.Id, ':', l.OwnerId, ':ReturnHandling') K
                    FROM returns.ReturnReceipts rc
                    JOIN returns.ReturnReceiptLines l ON l.ReturnReceiptId = rc.Id
                    LEFT JOIN returns.ReturnRequests r ON r.Id = rc.ReturnRequestId
                    WHERE rc.ReceivedAt >= @sinceUtc
                    GROUP BY rc.Id, rc.WarehouseId, rc.ReceivedAt, l.OwnerId) x
              WHERE x.Qty > 0 AND NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = x.K);
              SET @added += @@ROWCOUNT;

              -- Storage: what each owner occupies on the snapshot day (locations, pallets). First count of the day wins.
              INSERT INTO billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, Quantity, Unit,
                     SourceType, SourceNumber, IdempotencyKey)
              SELECT x.OwnerId, x.WarehouseId, 'Storage', @snapshotDate, x.Qty, x.Unit, 'StorageSnapshot',
                     FORMAT(@snapshotDate, 'yyyy-MM-dd'), x.K
              FROM (SELECT s.OwnerId, loc.WarehouseId, u.Unit,
                           CASE u.Unit WHEN 'Location' THEN COUNT(DISTINCT s.LocationId) ELSE COUNT(DISTINCT s.PalletId) END Qty,
                           CONCAT('Storage:', s.OwnerId, ':', loc.WarehouseId, ':', FORMAT(@snapshotDate, 'yyyyMMdd'), ':', u.Unit) K
                    FROM inventory.Stock s
                    JOIN master.Locations loc ON loc.Id = s.LocationId
                    CROSS JOIN (VALUES ('Location'), ('Pallet')) u (Unit)
                    WHERE s.QuantityOnHand > 0
                    GROUP BY s.OwnerId, loc.WarehouseId, u.Unit) x
              WHERE x.Qty > 0 AND NOT EXISTS (SELECT 1 FROM billing.BillableActivities a WHERE a.IdempotencyKey = x.K);
              SET @added += @@ROWCOUNT;

              SELECT @added AS Added, @updated AS Updated, @dropped AS Dropped;",
            new { sinceUtc, snapshotDate = snapshotDate.Date }, tx, commandTimeout: 300, cancellationToken: ct)), ct);

    public async Task<IReadOnlyList<UnbilledSummaryRow>> GetUnbilledSummaryAsync(Guid ownerId, DateTime from, DateTime to,
        CancellationToken ct = default) =>
        (await _db.QueryAsync<UnbilledSummaryRow>(new CommandDefinition(
            @"SELECT ActivityType, COUNT(*) AS Activities, SUM(Quantity) AS Quantity, MIN(ActivityDate) AS FirstDate, MAX(ActivityDate) AS LastDate
              FROM billing.BillableActivities
              WHERE OwnerId = @ownerId AND BillingRunId IS NULL AND ActivityDate BETWEEN @from AND @to
              GROUP BY ActivityType ORDER BY ActivityType",
            new { ownerId, from = from.Date, to = to.Date }, cancellationToken: ct))).ToList();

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
