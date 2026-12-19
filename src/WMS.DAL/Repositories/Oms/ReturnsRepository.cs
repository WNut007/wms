using System.Data;
using System.Text.Json;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Returns. Owner-facing calls filter by OwnerId; the background calls (RTS detection,
// restock, completion) are tenant-wide and set-based.
internal sealed class ReturnsRepository : IReturnsRepository
{
    private readonly IDbConnection _db;
    public ReturnsRepository(IDbConnection db) => _db = db;

    // Parcels coming back to the sender become RTS return requests, with the parcel's
    // fulfilment lines as what is expected back. One request per parcel (unique index).
    public Task<int> CreateRtsRequestsAsync(CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"DECLARE @new TABLE (Id UNIQUEIDENTIFIER, FulfillmentOrderId UNIQUEIDENTIFIER, ChannelOrderId UNIQUEIDENTIFIER);
              INSERT INTO returns.ReturnRequests (Id, ReturnNumber, OwnerId, ReturnType, ChannelOrderId, FulfillmentOrderId,
                     OriginalParcelId, ReasonCode, ReasonText, ReturnTrackingNumber, ExpectedWarehouseId, Status)
              OUTPUT inserted.Id, inserted.FulfillmentOrderId, inserted.ChannelOrderId INTO @new
              SELECT NEWID(), LEFT('RT-' + p.ParcelNumber + COALESCE('-' + CAST(NULLIF((SELECT COUNT(*) FROM returns.ReturnRequests x WHERE x.OriginalParcelId = p.Id), 0) + 1 AS VARCHAR(5)), ''), 50), fo.OwnerId, 'RTS', fo.ChannelOrderId, fo.Id, p.Id,
                     'ReturnToSender', N'พัสดุตีกลับ', p.TrackingNumber, fo.WarehouseId,
                     'InTransit'
              FROM shipping.Parcels p
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              WHERE p.Status IN ('Returning', 'ReturnedToSender')
                AND NOT EXISTS (SELECT 1 FROM returns.ReturnRequests r WHERE r.OriginalParcelId = p.Id AND r.Status <> 'Cancelled');

              INSERT INTO returns.ReturnRequestLines (ReturnRequestId, ChannelOrderLineId, ProductId, OwnerId, UomId, ExpectedQuantity)
              SELECT n.Id, l.ChannelOrderLineId, l.ProductId, l.OwnerId, l.UomId, SUM(l.Quantity)
              FROM @new n JOIN oms.FulfillmentOrderLines l ON l.FulfillmentOrderId = n.FulfillmentOrderId
              GROUP BY n.Id, l.ChannelOrderLineId, l.ProductId, l.OwnerId, l.UomId;

              DECLARE @moved TABLE (Id UNIQUEIDENTIFIER, FromStatus VARCHAR(20));
              UPDATE o SET Status = 'ReturnRequested', UpdatedAt = SYSUTCDATETIME(), Version = o.Version + 1
              OUTPUT inserted.Id, deleted.Status INTO @moved
              FROM oms.ChannelOrders o WHERE o.Id IN (SELECT ChannelOrderId FROM @new) AND o.Status IN ('Shipped', 'Delivered');
              INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note)
              SELECT Id, FromStatus, 'ReturnRequested', 'System', N'พัสดุตีกลับ' FROM @moved;

              SELECT COUNT(*) FROM @new;", transaction: tx, cancellationToken: ct)), ct);

    // Buyer return keyed by the operator: everything shipped on the order is expected back;
    // the receiver records what actually arrived. Null when nothing of the order has shipped.
    public Task<Guid?> CreateFromOrderAsync(Guid ownerId, Guid channelOrderId, string? reason, string? trackingNumber,
        Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var id = Guid.NewGuid();
            var n = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"DECLARE @shipped TABLE (ChannelOrderLineId UNIQUEIDENTIFIER, ProductId UNIQUEIDENTIFIER, OwnerId UNIQUEIDENTIFIER,
                                          UomId UNIQUEIDENTIFIER, Qty DECIMAL(18,4), WarehouseId UNIQUEIDENTIFIER);
                  INSERT INTO @shipped
                  SELECT l.ChannelOrderLineId, l.ProductId, l.OwnerId, l.UomId, l.Quantity, fo.WarehouseId
                  FROM oms.FulfillmentOrders fo
                  JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = @ownerId
                  JOIN oms.FulfillmentOrderLines l ON l.FulfillmentOrderId = fo.Id
                  WHERE fo.ChannelOrderId = @channelOrderId AND fo.OwnerId = @ownerId AND fo.Status IN ('Shipped', 'Delivered', 'Returned');
                  IF NOT EXISTS (SELECT 1 FROM @shipped) BEGIN SELECT 0; RETURN; END

                  INSERT INTO returns.ReturnRequests (Id, ReturnNumber, OwnerId, ReturnType, ChannelOrderId, ReasonCode, ReasonText,
                         ReturnTrackingNumber, ExpectedWarehouseId, Status, CreatedBy)
                  SELECT @id, LEFT('RT-' + COALESCE(co.ExternalOrderNumber, co.ExternalOrderId) + '-' + CAST((SELECT COUNT(*) + 1 FROM returns.ReturnRequests x WHERE x.ChannelOrderId = co.Id) AS VARCHAR(5)), 50),
                         @ownerId, 'BuyerReturn', co.Id, 'Buyer', @reason, @tracking, (SELECT TOP (1) WarehouseId FROM @shipped), 'Requested', @userId
                  FROM oms.ChannelOrders co WHERE co.Id = @channelOrderId AND co.OwnerId = @ownerId;

                  INSERT INTO returns.ReturnRequestLines (ReturnRequestId, ChannelOrderLineId, ProductId, OwnerId, UomId, ExpectedQuantity)
                  SELECT @id, ChannelOrderLineId, ProductId, OwnerId, UomId, SUM(Qty) FROM @shipped
                  GROUP BY ChannelOrderLineId, ProductId, OwnerId, UomId;

                  DECLARE @moved TABLE (FromStatus VARCHAR(20));
                  UPDATE oms.ChannelOrders SET Status = 'ReturnRequested', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  OUTPUT deleted.Status INTO @moved
                  WHERE Id = @channelOrderId AND OwnerId = @ownerId AND Status IN ('Shipped', 'Delivered');
                  INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, ChangedBy, Note)
                  SELECT @channelOrderId, FromStatus, 'ReturnRequested', 'User', @userId, N'ลูกค้าคืนสินค้า' FROM @moved;
                  SELECT 1;",
                new
                {
                    id, ownerId, channelOrderId, userId,
                    reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                    tracking = string.IsNullOrWhiteSpace(trackingNumber) ? null : trackingNumber.Trim(),
                }, tx, cancellationToken: ct));
            return n == 1 ? id : (Guid?)null;
        }, ct);

    private const string ListSelect = @"
        SELECT r.Id, r.ReturnNumber, r.ReturnType, r.Status, r.ChannelOrderId, co.ExternalOrderNumber AS OrderNumber,
               co.RecipientName, r.ReturnTrackingNumber, r.ReasonText, w.Name AS WarehouseName,
               ISNULL(e.Qty, 0) AS ExpectedQty, ISNULL(g.Qty, 0) AS ReceivedQty, r.CreatedAt, g.ReceivedAt
        FROM returns.ReturnRequests r
        LEFT JOIN oms.ChannelOrders co ON co.Id = r.ChannelOrderId
        LEFT JOIN master.Warehouses w ON w.Id = r.ExpectedWarehouseId
        OUTER APPLY (SELECT SUM(ExpectedQuantity) AS Qty FROM returns.ReturnRequestLines WHERE ReturnRequestId = r.Id) e
        OUTER APPLY (SELECT SUM(rl.Quantity) AS Qty, MAX(rc.ReceivedAt) AS ReceivedAt
                     FROM returns.ReturnReceipts rc JOIN returns.ReturnReceiptLines rl ON rl.ReturnReceiptId = rc.Id
                     WHERE rc.ReturnRequestId = r.Id) g";

    public async Task<IReadOnlyList<ReturnListRow>> GetListAsync(ReturnFilter f, CancellationToken ct = default)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return (await _db.QueryAsync<ReturnListRow>(new CommandDefinition(
            ListSelect + @"
              WHERE r.OwnerId = @OwnerId
                AND (@tab = 'all'
                     OR (@tab = 'open' AND r.Status IN ('Requested', 'InTransit'))
                     OR (@tab = 'received' AND r.Status IN ('Received', 'Inspected'))
                     OR (@tab = 'done' AND r.Status IN ('Completed', 'Cancelled')))
                AND (@search IS NULL OR r.ReturnNumber LIKE @like OR r.ReturnTrackingNumber = @search
                     OR co.ExternalOrderNumber LIKE @like OR co.RecipientName LIKE @like)
              ORDER BY r.CreatedAt DESC
              OFFSET 0 ROWS FETCH NEXT @top ROWS ONLY",
            new { f.OwnerId, tab = f.Tab, search, like = search is null ? null : "%" + search + "%", top = Math.Clamp(f.Top, 1, 1000) },
            cancellationToken: ct))).AsList();
    }

    public Task<ReturnSummary> GetSummaryAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleAsync<ReturnSummary>(new CommandDefinition(
            @"SELECT ISNULL(SUM(CASE WHEN Status IN ('Requested', 'InTransit') THEN 1 ELSE 0 END), 0) AS [Open],
                     ISNULL(SUM(CASE WHEN Status IN ('Received', 'Inspected') THEN 1 ELSE 0 END), 0) AS Received,
                     ISNULL(SUM(CASE WHEN Status = 'Completed' THEN 1 ELSE 0 END), 0) AS Completed
              FROM returns.ReturnRequests WHERE OwnerId = @ownerId", new { ownerId }, cancellationToken: ct));

    // A scanned code: return number, return tracking, the original parcel's tracking, or the order number.
    // Open requests first.
    public Task<Guid?> FindAsync(Guid ownerId, string code, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            @"SELECT TOP (1) r.Id
              FROM returns.ReturnRequests r
              LEFT JOIN oms.ChannelOrders co ON co.Id = r.ChannelOrderId
              LEFT JOIN shipping.Parcels p ON p.Id = r.OriginalParcelId
              WHERE r.OwnerId = @ownerId AND r.Status <> 'Cancelled'
                AND (r.ReturnNumber = @code OR r.ReturnTrackingNumber = @code OR p.TrackingNumber = @code
                     OR co.ExternalOrderNumber = @code OR co.ExternalOrderId = @code)
              ORDER BY CASE WHEN r.Status IN ('Requested', 'InTransit') THEN 0 ELSE 1 END, r.CreatedAt DESC",
            new { ownerId, code = code.Trim() }, cancellationToken: ct));

    public async Task<ReturnDetail?> GetDetailAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(
            ListSelect + @" WHERE r.Id = @id AND r.OwnerId = @ownerId;
              SELECT r.ExpectedWarehouseId FROM returns.ReturnRequests r WHERE r.Id = @id AND r.OwnerId = @ownerId;
              SELECT l.Id, l.ProductId, p.Code AS ProductCode, p.Name AS ProductName, l.UomId, u.Code AS UomCode, l.ExpectedQuantity,
                     ISNULL((SELECT SUM(x.Quantity) FROM returns.ReturnReceiptLines x WHERE x.ReturnRequestLineId = l.Id), 0) AS ReceivedQuantity
              FROM returns.ReturnRequestLines l
              JOIN returns.ReturnRequests r ON r.Id = l.ReturnRequestId AND r.OwnerId = @ownerId
              JOIN master.Products p ON p.Id = l.ProductId
              JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
              WHERE l.ReturnRequestId = @id ORDER BY p.Code;
              SELECT x.Id, rc.ReceiptNumber, rc.ReceivedAt, p.Code AS ProductCode, p.Name AS ProductName, u.Code AS UomCode,
                     x.Quantity, x.Grade, x.Disposition, loc.Code AS LocationCode, x.RestockedAt, x.InspectionNote
              FROM returns.ReturnReceipts rc
              JOIN returns.ReturnRequests r ON r.Id = rc.ReturnRequestId AND r.OwnerId = @ownerId
              JOIN returns.ReturnReceiptLines x ON x.ReturnReceiptId = rc.Id
              JOIN master.Products p ON p.Id = x.ProductId
              JOIN master.UnitsOfMeasure u ON u.Id = x.UomId
              LEFT JOIN master.Locations loc ON loc.Id = x.LocationId
              WHERE rc.ReturnRequestId = @id ORDER BY rc.ReceivedAt, p.Code;",
            new { ownerId, id }, cancellationToken: ct));
        var header = await m.ReadSingleOrDefaultAsync<ReturnListRow>();
        if (header is null) return null;
        return new ReturnDetail
        {
            Header = header,
            WarehouseId = await m.ReadSingleOrDefaultAsync<Guid?>(),
            Lines = (await m.ReadAsync<ReturnDetailLine>()).AsList(),
            Received = (await m.ReadAsync<ReturnReceiptLineRow>()).AsList(),
        };
    }

    public async Task<IReadOnlyList<ReturnLocationRow>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ReturnLocationRow>(new CommandDefinition(
            @"SELECT l.Id, l.Code, z.Type AS ZoneType
              FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
              WHERE l.WarehouseId = @warehouseId AND l.IsActive = 1 AND ISNULL(l.Status, 'Active') = 'Active'
              ORDER BY CASE z.Type WHEN 'Returns' THEN 0 WHEN 'Quarantine' THEN 1 WHEN 'Storage' THEN 2 WHEN 'Picking' THEN 3 ELSE 4 END, l.Code",
            new { warehouseId }, cancellationToken: ct))).AsList();

    // Records what arrived (one receipt). Lines must belong to the request; the request must be open
    // or partly received. Stock is written afterwards (GetLinesToRestock / MarkRestocked).
    public Task<Guid?> ReceiveAsync(Guid ownerId, Guid requestId, Guid warehouseId, string? scanned,
        IReadOnlyList<ReturnReceiveLine> lines, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var receiptId = Guid.NewGuid();
            var json = JsonSerializer.Serialize(lines.Select(l => new
            {
                rl = l.ReturnRequestLineId, q = l.Quantity, g = l.Grade, d = l.Disposition, loc = l.LocationId,
                note = string.IsNullOrWhiteSpace(l.Note) ? null : l.Note.Trim(),
            }));
            var ok = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"IF NOT EXISTS (SELECT 1 FROM returns.ReturnRequests WITH (UPDLOCK)
                                 WHERE Id = @requestId AND OwnerId = @ownerId AND Status IN ('Requested', 'InTransit', 'Received'))
                  BEGIN SELECT 0; RETURN; END
                  IF EXISTS (SELECT 1 FROM OPENJSON(@json) WITH (rl UNIQUEIDENTIFIER) j
                             WHERE NOT EXISTS (SELECT 1 FROM returns.ReturnRequestLines l WHERE l.Id = j.rl AND l.ReturnRequestId = @requestId))
                     OR EXISTS (SELECT 1 FROM OPENJSON(@json) WITH (loc UNIQUEIDENTIFIER) j
                                WHERE NOT EXISTS (SELECT 1 FROM master.Locations x WHERE x.Id = j.loc AND x.WarehouseId = @warehouseId))
                  BEGIN SELECT -1; RETURN; END

                  -- Receipts have no owner (an unmatched box may not have one yet), so the number runs per tenant per day.
                  DECLARE @prefix VARCHAR(20) = 'RR-' + FORMAT(SYSUTCDATETIME(), 'yyMMdd') + '-';
                  DECLARE @seq INT = 1 + (SELECT COUNT(*) FROM returns.ReturnReceipts WITH (UPDLOCK, HOLDLOCK) WHERE ReceiptNumber LIKE @prefix + '%');
                  INSERT INTO returns.ReturnReceipts (Id, ReceiptNumber, ReturnRequestId, WarehouseId, ScannedTrackingNumber, Status, ReceivedBy, CreatedBy)
                  SELECT @receiptId, @prefix + FORMAT(@seq, '0000'),
                         r.Id, @warehouseId, @scanned, 'Received', @userId, @userId
                  FROM returns.ReturnRequests r WHERE r.Id = @requestId;

                  INSERT INTO returns.ReturnReceiptLines (ReturnReceiptId, ReturnRequestLineId, ProductId, OwnerId, UomId, Quantity,
                         Grade, Disposition, LocationId, InspectionNote, CreatedBy)
                  SELECT @receiptId, l.Id, l.ProductId, l.OwnerId, l.UomId, j.q, j.g, j.d, j.loc, j.note, @userId
                  FROM OPENJSON(@json) WITH (rl UNIQUEIDENTIFIER, q DECIMAL(18,4), g VARCHAR(10), d VARCHAR(20), loc UNIQUEIDENTIFIER, note NVARCHAR(500)) j
                  JOIN returns.ReturnRequestLines l ON l.Id = j.rl
                  WHERE j.q > 0;

                  UPDATE returns.ReturnRequests SET Status = 'Received', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @requestId;
                  SELECT 1;",
                new { requestId, ownerId, warehouseId, scanned = string.IsNullOrWhiteSpace(scanned) ? null : scanned.Trim(), json, receiptId, userId },
                tx, cancellationToken: ct));
            return ok switch
            {
                1 => receiptId,
                -1 => throw new InvalidOperationException("รายการหรือตำแหน่งจัดเก็บไม่ตรงกับใบคืนหรือคลังนี้"),
                _ => (Guid?)null,
            };
        }, ct);

    public async Task<IReadOnlyList<ReturnLineToRestock>> GetLinesToRestockAsync(int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ReturnLineToRestock>(new CommandDefinition(
            @"SELECT TOP (@top) x.Id, rc.ReceiptNumber, x.ProductId, x.OwnerId, x.UomId, x.LocationId, x.Quantity, rc.ReceivedBy,
                     CAST(CASE WHEN EXISTS (SELECT 1 FROM inventory.StockMovements m
                                            WHERE m.ReferenceType = 'ReturnReceiptLine' AND m.ReferenceId = x.Id) THEN 1 ELSE 0 END AS BIT) AS HasMovement
              FROM returns.ReturnReceiptLines x
              JOIN returns.ReturnReceipts rc ON rc.Id = x.ReturnReceiptId
              WHERE x.RestockedAt IS NULL AND x.LocationId IS NOT NULL AND x.Quantity > 0
              ORDER BY x.CreatedAt",
            new { top }, cancellationToken: ct))).AsList();

    public async Task MarkRestockedAsync(Guid receiptLineId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE returns.ReturnReceiptLines SET RestockedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @receiptLineId AND RestockedAt IS NULL",
            new { receiptLineId }, cancellationToken: ct));

    // Receipts whose every line is in stock are Completed; their requests too. An RTS request
    // completes its fulfilment order (Returned); an order with no open return left becomes Returned.
    public Task<int> CompleteAsync(CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"UPDATE rc SET Status = 'Completed', UpdatedAt = SYSUTCDATETIME(), Version = rc.Version + 1
              FROM returns.ReturnReceipts rc
              WHERE rc.Status <> 'Completed'
                AND NOT EXISTS (SELECT 1 FROM returns.ReturnReceiptLines x WHERE x.ReturnReceiptId = rc.Id AND x.RestockedAt IS NULL AND x.Quantity > 0);

              DECLARE @done TABLE (Id UNIQUEIDENTIFIER, ReturnType VARCHAR(20), FulfillmentOrderId UNIQUEIDENTIFIER, ChannelOrderId UNIQUEIDENTIFIER);
              UPDATE r SET Status = 'Completed', UpdatedAt = SYSUTCDATETIME(), Version = r.Version + 1
              OUTPUT inserted.Id, inserted.ReturnType, inserted.FulfillmentOrderId, inserted.ChannelOrderId INTO @done
              FROM returns.ReturnRequests r
              WHERE r.Status = 'Received'
                AND NOT EXISTS (SELECT 1 FROM returns.ReturnReceipts rc WHERE rc.ReturnRequestId = r.Id AND rc.Status <> 'Completed');

              UPDATE fo SET Status = 'Returned', UpdatedAt = SYSUTCDATETIME(), Version = fo.Version + 1
              FROM oms.FulfillmentOrders fo JOIN @done d ON d.FulfillmentOrderId = fo.Id
              WHERE d.ReturnType = 'RTS' AND fo.Status IN ('Shipped', 'Delivered');

              DECLARE @moved TABLE (Id UNIQUEIDENTIFIER);
              UPDATE o SET Status = 'Returned', UpdatedAt = SYSUTCDATETIME(), Version = o.Version + 1
              OUTPUT inserted.Id INTO @moved
              FROM oms.ChannelOrders o
              WHERE o.Id IN (SELECT ChannelOrderId FROM @done) AND o.Status = 'ReturnRequested'
                AND NOT EXISTS (SELECT 1 FROM returns.ReturnRequests r WHERE r.ChannelOrderId = o.Id
                                AND r.Status IN ('Requested', 'InTransit', 'Received', 'Inspected'));
              INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note)
              SELECT Id, 'ReturnRequested', 'Returned', 'System', N'รับคืนเข้าคลังแล้ว' FROM @moved;

              SELECT COUNT(*) FROM @done;", transaction: tx, cancellationToken: ct)), ct);

    public Task<bool> CancelAsync(Guid ownerId, Guid id, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"DECLARE @order UNIQUEIDENTIFIER;
              UPDATE returns.ReturnRequests SET Status = 'Cancelled', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                     Version = Version + 1, @order = ChannelOrderId
              WHERE Id = @id AND OwnerId = @ownerId AND Status IN ('Requested', 'InTransit');
              IF @@ROWCOUNT = 0 BEGIN SELECT 0; RETURN; END
              -- Back to Shipped when no other return is open on the order.
              IF @order IS NOT NULL AND NOT EXISTS (SELECT 1 FROM returns.ReturnRequests WHERE ChannelOrderId = @order
                                                    AND Status IN ('Requested', 'InTransit', 'Received', 'Inspected'))
              BEGIN
                  DECLARE @back VARCHAR(20) = ISNULL((SELECT TOP (1) FromStatus FROM oms.ChannelOrderStatusHistory
                      WHERE ChannelOrderId = @order AND ToStatus = 'ReturnRequested' AND FromStatus IN ('Shipped', 'Delivered')
                      ORDER BY ChangedAt DESC, Id DESC), 'Shipped');
                  UPDATE oms.ChannelOrders SET Status = @back, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @order AND Status = 'ReturnRequested';
                  IF @@ROWCOUNT = 1
                      INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, ChangedBy, Note)
                      VALUES (@order, 'ReturnRequested', @back, 'User', @userId, N'ยกเลิกใบคืน');
              END
              SELECT 1;", new { ownerId, id, userId }, tx, cancellationToken: ct)) == 1, ct);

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
