using System.Data;
using System.Text;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Domain.Entities.Oms;

namespace WMS.DAL.Repositories.Oms;

// oms.ChannelOrders + lines / holds / status history.
//
// List paging is KEYSET (docs/oms/OMS_Schema_v1.2.sql performance rule 2): the
// page CTE seeks IX_ChannelOrders_Owner_Status_OrderedAt (or _Owner_OrderedAt
// when no status filter) and takes TOP (n+1); the display joins run on those
// n rows only. Writes own a transaction unless an ambient TransactionScope
// exists (TD-022 pattern).
internal sealed class ChannelOrderRepository : IChannelOrderRepository
{
    private readonly IDbConnection _db;

    public ChannelOrderRepository(IDbConnection db) => _db = db;

    // ── List ────────────────────────────────────────────────────────────

    public async Task<ChannelOrderPage> GetPageAsync(ChannelOrderQuery q, CancellationToken ct = default)
    {
        var pageSize = Math.Clamp(q.PageSize, 1, 200);
        var p = new DynamicParameters();
        var where = BuildWhere(q, p);

        var (keyExpr, desc) = q.Sort switch
        {
            ChannelOrderSort.OrderedAtAsc => ("o.OrderedAt", false),
            ChannelOrderSort.ShipByAsc => ("ISNULL(o.ShipByDeadline, CONVERT(DATETIME2, '9999-12-31'))", false),
            _ => ("o.OrderedAt", true),
        };

        var backwards = q.Before is not null;
        var cursor = q.Before ?? q.After;
        var scanDesc = backwards ? !desc : desc;
        var pageWhere = new StringBuilder(where);
        if (cursor is not null)
        {
            // The tie-break on Id runs opposite to the date: the index stores
            // (…, OrderedAt DESC) + the clustered key Id ASC, so "OrderedAt DESC, Id ASC"
            // (or its exact reverse) is read straight off the index with no sort.
            var op = scanDesc ? "<" : ">";
            var idOp = scanDesc ? ">" : "<";
            pageWhere.Append($" AND ({keyExpr} {op} @cAt OR ({keyExpr} = @cAt AND o.Id {idOp} @cId))");
            p.Add("cAt", cursor.SortValue, DbType.DateTime2);   // datetime would round the cursor and skip rows
            p.Add("cId", cursor.Id);
        }
        var dir = scanDesc ? "DESC" : "ASC";
        var idDir = scanDesc ? "ASC" : "DESC";
        p.Add("take", pageSize + 1);

        var sql = $@"
WITH page AS (
    SELECT TOP (@take) o.Id, {keyExpr} AS SortKey
    FROM oms.ChannelOrders o
    WHERE {pageWhere}
    ORDER BY {keyExpr} {dir}, o.Id {idDir})
SELECT o.Id, o.ExternalOrderId, o.ExternalOrderNumber, o.Status, o.OrderedAt, o.ShipByDeadline,
       c.Code AS ChannelCode, c.Name AS ChannelName, s.ShopName, ow.Name AS OwnerName,
       ISNULL(l.Pieces, 0) AS Pieces, o.TotalAmount, o.PaymentMethod, o.PaymentStatus, o.DeliveryMethod,
       o.RecipientName, o.Province, h.ReasonCode AS OpenHoldReason, h.Detail AS OpenHoldDetail,
       page.SortKey
FROM page
JOIN oms.ChannelOrders o ON o.Id = page.Id
JOIN oms.Shops s         ON s.Id = o.ShopId
JOIN master.Channels c   ON c.Id = o.ChannelId
JOIN master.Owners ow    ON ow.Id = o.OwnerId
OUTER APPLY (SELECT SUM(x.Quantity - x.CancelledQty) AS Pieces FROM oms.ChannelOrderLines x
             WHERE x.ChannelOrderId = o.Id AND x.Status = 'Active' AND x.LineKind <> 'Component') l
OUTER APPLY (SELECT TOP (1) y.ReasonCode, y.Detail FROM oms.ChannelOrderHolds y
             WHERE y.ChannelOrderId = o.Id AND y.Status = 'Open' ORDER BY y.CreatedAt) h
ORDER BY page.SortKey {dir}, o.Id {idDir};

SELECT COUNT_BIG(*) FROM oms.ChannelOrders o WHERE {where};";

        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(sql, p, cancellationToken: ct));
        var rows = (await grid.ReadAsync<PageRow>()).AsList();
        var total = (int)await grid.ReadSingleAsync<long>();

        var more = rows.Count > pageSize;
        if (more) rows.RemoveAt(rows.Count - 1);
        if (backwards) rows.Reverse();

        var page = new ChannelOrderPage
        {
            Items = rows.Select(r => (ChannelOrderListRow)r).ToList(),
            Total = total,
            HasNext = backwards || more,
            HasPrevious = backwards ? more : q.After is not null,
        };
        if (rows.Count > 0)
        {
            page.First = new ChannelOrderCursor(rows[0].SortKey, rows[0].Id);
            page.Last = new ChannelOrderCursor(rows[^1].SortKey, rows[^1].Id);
        }
        return page;
    }

    // Projection plus the keyset value; derived so the public row stays clean.
    private sealed class PageRow
    {
        public Guid Id { get; set; }
        public string ExternalOrderId { get; set; } = "";
        public string? ExternalOrderNumber { get; set; }
        public string Status { get; set; } = "";
        public DateTime OrderedAt { get; set; }
        public DateTime? ShipByDeadline { get; set; }
        public string ChannelCode { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public string ShopName { get; set; } = "";
        public string OwnerName { get; set; } = "";
        public decimal Pieces { get; set; }
        public decimal TotalAmount { get; set; }
        public string PaymentMethod { get; set; } = "";
        public string PaymentStatus { get; set; } = "";
        public string DeliveryMethod { get; set; } = "";
        public string? RecipientName { get; set; }
        public string? Province { get; set; }
        public string? OpenHoldReason { get; set; }
        public string? OpenHoldDetail { get; set; }
        public DateTime SortKey { get; set; }

        public static explicit operator ChannelOrderListRow(PageRow r) => new()
        {
            Id = r.Id, ExternalOrderId = r.ExternalOrderId, ExternalOrderNumber = r.ExternalOrderNumber,
            Status = r.Status, OrderedAt = r.OrderedAt, ShipByDeadline = r.ShipByDeadline,
            ChannelCode = r.ChannelCode, ChannelName = r.ChannelName, ShopName = r.ShopName, OwnerName = r.OwnerName,
            Pieces = r.Pieces, TotalAmount = r.TotalAmount, PaymentMethod = r.PaymentMethod,
            PaymentStatus = r.PaymentStatus, DeliveryMethod = r.DeliveryMethod, RecipientName = r.RecipientName,
            Province = r.Province, OpenHoldReason = r.OpenHoldReason, OpenHoldDetail = r.OpenHoldDetail,
        };
    }

    // Sargable predicates only: equality on Owner / Status / Shop / Channel /
    // payment, a range on OrderedAt, prefix search on order numbers, exact phone.
    internal static string BuildWhere(ChannelOrderQuery q, DynamicParameters p)
    {
        var w = new StringBuilder("o.OwnerId = @ownerId");
        p.Add("ownerId", q.OwnerId);
        if (q.Statuses is { Count: > 0 })
        {
            if (q.Statuses.Count == 1)
            {
                w.Append(" AND o.Status = @status");
                p.Add("status", q.Statuses[0], DbType.AnsiString, size: 20);
            }
            else
            {
                w.Append(" AND o.Status IN @statuses");
                p.Add("statuses", q.Statuses.Select(s => new DbString { Value = s, IsAnsi = true, Length = 20 }).ToList());
            }
        }
        if (q.ShopId is { } shopId) { w.Append(" AND o.ShopId = @shopId"); p.Add("shopId", shopId); }
        if (!string.IsNullOrWhiteSpace(q.ChannelCode))
        {
            w.Append(" AND o.ChannelId = (SELECT ch.Id FROM master.Channels ch WHERE ch.Code = @channelCode)");
            p.Add("channelCode", q.ChannelCode, DbType.AnsiString, size: 20);
        }
        if (!string.IsNullOrWhiteSpace(q.PaymentMethod))
        {
            w.Append(" AND o.PaymentMethod = @paymentMethod");
            p.Add("paymentMethod", q.PaymentMethod, DbType.AnsiString, size: 10);
        }
        if (q.OrderedFrom is { } from) { w.Append(" AND o.OrderedAt >= @orderedFrom"); p.Add("orderedFrom", from, DbType.DateTime2); }
        if (q.OrderedTo is { } to) { w.Append(" AND o.OrderedAt < @orderedTo"); p.Add("orderedTo", to, DbType.DateTime2); }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim();
            w.Append(" AND (o.ExternalOrderNumber LIKE @searchPrefix ESCAPE '\\' OR o.ExternalOrderId LIKE @searchPrefix ESCAPE '\\' OR o.RecipientPhone = @searchExact)");
            p.Add("searchPrefix", OmsCatalogRepository.EscapeLike(term) + "%", DbType.AnsiString, size: 101);
            p.Add("searchExact", term, DbType.AnsiString, size: 30);
        }
        return w.ToString();
    }

    public async Task<IReadOnlyList<StatusCount>> GetStatusCountsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StatusCount>(new CommandDefinition(
            @"SELECT Status, COUNT(*) AS [Count]
              FROM oms.ChannelOrders
              WHERE OwnerId = @ownerId
              GROUP BY Status",
            new { ownerId }, cancellationToken: ct))).AsList();

    // ── Detail ──────────────────────────────────────────────────────────

    public async Task<ChannelOrderDetail?> GetDetailAsync(Guid ownerId, Guid orderId, CancellationToken ct = default)
    {
        const string sql = @"
SELECT o.Id, o.OwnerId, ow.Code AS OwnerCode, ow.Name AS OwnerName, o.ShopId, s.ShopName,
       c.Code AS ChannelCode, c.Name AS ChannelName, o.ExternalOrderId, o.ExternalOrderNumber, o.IntakeSource,
       o.Status, o.OrderedAt, o.ShipByDeadline, o.PaymentMethod, o.PaymentStatus, o.CodAmount,
       o.ItemsSubtotal, o.ShippingFeeBuyer, o.SellerDiscount, o.TotalAmount, o.DeliveryMethod,
       o.RecipientName, o.RecipientPhone, o.AddressLine, o.PostalCode, o.SubDistrictId,
       o.SubDistrict, o.District, o.Province, o.AddressQuality, o.BuyerNote, o.SellerNote, o.CancelReason,
       o.CreatedAt, o.Version
FROM oms.ChannelOrders o
JOIN oms.Shops s ON s.Id = o.ShopId
JOIN master.Channels c ON c.Id = o.ChannelId
JOIN master.Owners ow ON ow.Id = o.OwnerId
WHERE o.Id = @orderId AND o.OwnerId = @ownerId;

SELECT l.Id, l.LineNumber, l.SellerSku, l.ItemName, l.Quantity, l.UnitPrice, l.LineDiscount, l.LineTotal, l.Status,
       sm.ProductId, COALESCE(p.Code, l.SellerSku) AS ProductCode, sm.UomId,
       CASE WHEN sm.MappingType = 'Bundle' OR l.LineKind = 'Kit' THEN N'ชุด' ELSE u.Code END AS UomCode,
       l.LineKind, pl.LineNumber AS ParentLineNumber
FROM oms.ChannelOrderLines l
JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId AND o.OwnerId = @ownerId
LEFT JOIN oms.ChannelOrderLines pl ON pl.Id = l.ParentLineId
LEFT JOIN oms.SkuMappings sm ON sm.Id = l.SkuMappingId
LEFT JOIN master.Products p ON p.Id = sm.ProductId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = sm.UomId
WHERE l.ChannelOrderId = @orderId
ORDER BY l.LineNumber;

SELECT h.Id, h.ReasonCode, h.Detail, h.Status, h.ResolutionAction, h.CreatedAt, h.ResolvedAt
FROM oms.ChannelOrderHolds h
JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
WHERE h.ChannelOrderId = @orderId
ORDER BY h.CreatedAt;

SELECT x.Id, x.ChannelOrderId, x.FromStatus, x.ToStatus, x.Source, x.Note, x.ChangedAt, x.ChangedBy,
       COALESCE(u.FullName, u.Email) AS ChangedByName
FROM oms.ChannelOrderStatusHistory x
JOIN oms.ChannelOrders o ON o.Id = x.ChannelOrderId AND o.OwnerId = @ownerId
LEFT JOIN security.Users u ON u.Id = x.ChangedBy
WHERE x.ChannelOrderId = @orderId
ORDER BY x.ChangedAt, x.Id;";

        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(sql, new { ownerId, orderId }, cancellationToken: ct));
        var header = await grid.ReadSingleOrDefaultAsync<ChannelOrderHeaderRow>();
        if (header is null) return null;
        return new ChannelOrderDetail
        {
            Header = header,
            Lines = (await grid.ReadAsync<ChannelOrderLineRow>()).AsList(),
            Holds = (await grid.ReadAsync<ChannelOrderHoldRow>()).AsList(),
            History = (await grid.ReadAsync<ChannelOrderStatusChange>()).AsList(),
        };
    }

    // ── Create ──────────────────────────────────────────────────────────

    public async Task<string> CreateAsync(
        ChannelOrder order,
        IReadOnlyList<NewChannelOrderLine> lines,
        IReadOnlyList<NewChannelOrderHold> holds,
        string numberPrefix,
        Guid? userId,
        CancellationToken ct = default)
    {
        var opened = EnsureOpen();
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            if (string.IsNullOrWhiteSpace(order.ExternalOrderId))
            {
                var prefix = $"{numberPrefix}-{order.OrderedAt:yyMM}-";
                // Range lock on UX_ChannelOrders_Shop_ExternalOrder for this prefix:
                // two concurrent creates for the same shop serialise here.
                var last = await _db.ExecuteScalarAsync<int?>(new CommandDefinition(
                    @"SELECT MAX(TRY_CAST(SUBSTRING(ExternalOrderId, LEN(@prefix) + 1, 10) AS INT))
                      FROM oms.ChannelOrders WITH (UPDLOCK, HOLDLOCK)
                      WHERE ShopId = @shopId AND ExternalOrderId LIKE @like",
                    new { prefix, shopId = order.ShopId, like = prefix + "%" }, tx, cancellationToken: ct));
                order.ExternalOrderId = $"{prefix}{(last ?? 0) + 1:D5}";
                order.ExternalOrderNumber ??= order.ExternalOrderId;
            }
            order.ExternalOrderNumber ??= order.ExternalOrderId;
            if (order.Id == Guid.Empty) order.Id = Guid.NewGuid();

            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ChannelOrders
                    (Id, OwnerId, ShopId, ChannelId, ExternalOrderId, ExternalOrderNumber, IntakeSource, IdempotencyKey,
                     Status, OrderedAt, PaidAt, ShipByDeadline, PaymentMethod, PaymentStatus, CodAmount, Currency,
                     ItemsSubtotal, ShippingFeeBuyer, SellerDiscount, TotalAmount, DeliveryMethod,
                     RecipientName, RecipientPhone, AddressLine, PostalCode, SubDistrictId, DistrictId, ProvinceId,
                     SubDistrict, District, Province, AddressQuality, BuyerNote, SellerNote, CreatedBy)
                  VALUES
                    (@Id, @OwnerId, @ShopId, @ChannelId, @ExternalOrderId, @ExternalOrderNumber, @IntakeSource, @IdempotencyKey,
                     @Status, @OrderedAt, @PaidAt, @ShipByDeadline, @PaymentMethod, @PaymentStatus, @CodAmount, @Currency,
                     @ItemsSubtotal, @ShippingFeeBuyer, @SellerDiscount, @TotalAmount, @DeliveryMethod,
                     @RecipientName, @RecipientPhone, @AddressLine, @PostalCode, @SubDistrictId, @DistrictId, @ProvinceId,
                     @SubDistrict, @District, @Province, @AddressQuality, @BuyerNote, @SellerNote, @UserId);",
                new
                {
                    order.Id, order.OwnerId, order.ShopId, order.ChannelId, order.ExternalOrderId, order.ExternalOrderNumber,
                    order.IntakeSource, order.IdempotencyKey, order.Status, order.OrderedAt, order.PaidAt, order.ShipByDeadline,
                    order.PaymentMethod, order.PaymentStatus, order.CodAmount, order.Currency, order.ItemsSubtotal,
                    order.ShippingFeeBuyer, order.SellerDiscount, order.TotalAmount, order.DeliveryMethod,
                    order.RecipientName, order.RecipientPhone, order.AddressLine, order.PostalCode, order.SubDistrictId,
                    order.DistrictId, order.ProvinceId, order.SubDistrict, order.District, order.Province,
                    order.AddressQuality, order.BuyerNote, order.SellerNote, UserId = userId,
                }, tx, cancellationToken: ct));

            var matchMethod = order.IntakeSource == "Import" ? "Import" : "Manual";
            var items = new Dictionary<(Guid, Guid), (Guid ItemId, Guid MappingId)>();
            var rows = new List<object>(lines.Count);
            foreach (var line in lines)
            {
                (Guid ItemId, Guid MappingId) link;
                if (line.ChannelItemId is { } skuItem && line.SkuMappingId is { } skuMapping)
                    link = (skuItem, skuMapping);   // Owner-defined seller SKU (pack / bundle), resolved by the caller
                else if (!items.TryGetValue((line.ProductId, line.UomId), out link))
                {
                    link = await EnsureItemAsync(order, line, matchMethod, userId, tx, ct);
                    items[(line.ProductId, line.UomId)] = link;
                }
                rows.Add(new
                {
                    n = line.LineNumber, item = link.ItemId, code = line.ProductCode, uom = line.UomCode, name = line.ProductName,
                    qty = line.Quantity, price = line.UnitPrice, disc = line.LineDiscount,
                    total = Math.Round(line.Quantity * line.UnitPrice - line.LineDiscount, 2, MidpointRounding.AwayFromZero),
                    map = link.MappingId, kg = line.WeightKg, lc = line.LotCriteria,
                    kind = line.LineKind, pn = line.ParentLineNumber, bom = line.BomId, per = line.QtyPerKit, share = line.PriceShare,
                });
            }

            // All lines in one statement: a 200-line order is one round trip, not 200.
            if (rows.Count > 0)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.ChannelOrderLines
                        (ChannelOrderId, LineNumber, ChannelItemId, ExternalItemId, ExternalVariationId, SellerSku,
                         ItemName, Quantity, UnitPrice, LineDiscount, LineTotal, SkuMappingId, WeightKg, LotCriteria, Status, CreatedBy,
                         LineKind, BomId, QtyPerKit, PriceShare)
                      SELECT @orderId, j.n, j.item, j.code, j.uom, j.code, j.name, j.qty, j.price, j.disc, j.total, j.map, j.kg, j.lc, 'Active', @userId,
                             ISNULL(j.kind, 'Item'), j.bom, j.per, j.share
                      FROM OPENJSON(@rows) WITH (
                          n INT, item UNIQUEIDENTIFIER, code VARCHAR(100), uom VARCHAR(100), name NVARCHAR(500),
                          qty DECIMAL(18,4), price DECIMAL(18,2), disc DECIMAL(18,2), total DECIMAL(18,2),
                          map UNIQUEIDENTIFIER, kg DECIMAL(10,3), lc NVARCHAR(1000),
                          kind VARCHAR(10), bom UNIQUEIDENTIFIER, per DECIMAL(18,6), share DECIMAL(9,4)) j;
                      -- kit components -> their kit line (the master group)
                      UPDATE c SET ParentLineId = k.Id
                      FROM oms.ChannelOrderLines c
                      JOIN OPENJSON(@rows) WITH (n INT, pn INT) j ON j.n = c.LineNumber AND j.pn IS NOT NULL
                      JOIN oms.ChannelOrderLines k ON k.ChannelOrderId = c.ChannelOrderId AND k.LineNumber = j.pn
                      WHERE c.ChannelOrderId = @orderId;",
                    new { orderId = order.Id, rows = System.Text.Json.JsonSerializer.Serialize(rows), userId },
                    tx, cancellationToken: ct));

            foreach (var hold in holds)
            {
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.ChannelOrderHolds (ChannelOrderId, ReasonCode, Detail, Status, CreatedBy)
                      VALUES (@orderId, @ReasonCode, @Detail, 'Open', @userId);",
                    new { orderId = order.Id, hold.ReasonCode, hold.Detail, userId }, tx, cancellationToken: ct));
            }

            await InsertHistoryAsync(order.Id, null, order.Status,
                order.IntakeSource == "Import" ? "System" : "User",
                order.IntakeSource == "Import" ? "Imported from Excel" : "Created", userId, tx, ct);

            tx?.Commit();
            return order.ExternalOrderId;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            // Inside an ambient TransactionScope the connection stays enlisted
            // until the scope ends; otherwise give it back to the pool now.
            if (opened && !hasAmbient) _db.Close();
        }
    }

    // The Owner's off-platform shop gets one ChannelItem per (product code, UOM
    // code) with a current Single mapping, qty 1 per unit sold.
    private async Task<(Guid ItemId, Guid MappingId)> EnsureItemAsync(
        ChannelOrder order, NewChannelOrderLine line, string matchMethod, Guid? userId, IDbTransaction? tx, CancellationToken ct)
    {
        var found = await _db.QuerySingleOrDefaultAsync<(Guid ItemId, Guid? MappingId)?>(new CommandDefinition(
            @"SELECT ci.Id AS ItemId, sm.Id AS MappingId
              FROM oms.ChannelItems ci WITH (UPDLOCK, HOLDLOCK)
              LEFT JOIN oms.SkuMappings sm ON sm.ChannelItemId = ci.Id AND sm.EffectiveTo IS NULL AND sm.Status = 'Active'
              WHERE ci.ShopId = @shopId AND ci.ExternalItemId = @code AND ci.ExternalVariationId = @uom",
            new { shopId = order.ShopId, code = line.ProductCode, uom = line.UomCode }, tx, cancellationToken: ct));

        var itemId = found?.ItemId ?? Guid.NewGuid();
        if (found is null)
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ChannelItems (Id, ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName,
                                               VariationName, ListingStatus, MappingStatus, CreatedBy)
                  VALUES (@itemId, @shopId, @code, @uom, @code, @name, @uom, 'Live', 'Mapped', @userId);",
                new { itemId, shopId = order.ShopId, code = line.ProductCode, uom = line.UomCode, name = line.ProductName, userId },
                tx, cancellationToken: ct));
        }

        if (found?.MappingId is { } existing) return (itemId, existing);

        var mappingId = Guid.NewGuid();
        await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.SkuMappings (Id, ChannelItemId, OwnerId, MappingType, ProductId, UomId, QuantityPerUnit,
                                           Status, MatchMethod, MappedBySide, CreatedBy)
              VALUES (@mappingId, @itemId, @ownerId, 'Single', @productId, @uomId, 1, 'Active', @matchMethod, 'Operator', @userId);",
            new { mappingId, itemId, ownerId = order.OwnerId, productId = line.ProductId, uomId = line.UomId, matchMethod, userId },
            tx, cancellationToken: ct));
        if (found is not null)
            await _db.ExecuteAsync(new CommandDefinition(
                "UPDATE oms.ChannelItems SET MappingStatus = 'Mapped', Version = Version + 1 WHERE Id = @itemId AND MappingStatus <> 'Mapped'",
                new { itemId }, tx, cancellationToken: ct));
        return (itemId, mappingId);
    }

    public async Task<IReadOnlySet<string>> GetExistingExternalIdsAsync(
        Guid ownerId, Guid shopId, IReadOnlyCollection<string> externalOrderIds, CancellationToken ct = default)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in externalOrderIds.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(900))
        {
            var found = await _db.QueryAsync<string>(new CommandDefinition(
                @"SELECT ExternalOrderId FROM oms.ChannelOrders
                  WHERE OwnerId = @ownerId AND ShopId = @shopId AND ExternalOrderId IN @ids",
                new { ownerId, shopId, ids = chunk }, cancellationToken: ct));
            result.UnionWith(found);
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetStatusByExternalIdsAsync(
        Guid ownerId, IReadOnlyCollection<string> externalOrderIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in externalOrderIds.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(900))
        {
            var found = await _db.QueryAsync<(string ExternalOrderId, string Status)>(new CommandDefinition(
                @"SELECT ExternalOrderId, Status FROM oms.ChannelOrders
                  WHERE OwnerId = @ownerId AND ExternalOrderId IN @ids",
                new { ownerId, ids = chunk }, cancellationToken: ct));
            foreach (var (id, status) in found) result.TryAdd(id, status);
        }
        return result;
    }

    // ── Status, holds, cancel, update ───────────────────────────────────

    public async Task<bool> ChangeStatusAsync(
        Guid ownerId, Guid orderId, string fromStatus, string toStatus, int expectedVersion,
        string source, string? note, Guid? userId, CancellationToken ct = default)
    {
        var opened = EnsureOpen();
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.ChannelOrders
                  SET Status = @toStatus, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @orderId AND OwnerId = @ownerId AND Status = @fromStatus AND Version = @expectedVersion",
                new { ownerId, orderId, fromStatus, toStatus, expectedVersion, userId }, tx, cancellationToken: ct));
            if (n == 1)
                await InsertHistoryAsync(orderId, fromStatus, toStatus, source, note, userId, tx, ct);
            tx?.Commit();
            return n == 1;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            // Inside an ambient TransactionScope the connection stays enlisted
            // until the scope ends; otherwise give it back to the pool now.
            if (opened && !hasAmbient) _db.Close();
        }
    }

    public Task<Guid> AddHoldAsync(Guid ownerId, Guid orderId, string reasonCode, string? detail, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid>(new CommandDefinition(
            @"INSERT INTO oms.ChannelOrderHolds (ChannelOrderId, ReasonCode, Detail, Status, CreatedBy)
              OUTPUT inserted.Id
              SELECT o.Id, @reasonCode, @detail, 'Open', @userId
              FROM oms.ChannelOrders o WHERE o.Id = @orderId AND o.OwnerId = @ownerId;",
            new { ownerId, orderId, reasonCode, detail, userId }, cancellationToken: ct));

    public Task<int> CloseOpenHoldsAsync(Guid ownerId, Guid orderId, string status, string resolutionAction, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE h SET Status = @status, ResolutionAction = @resolutionAction,
                         ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @userId,
                         UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = h.Version + 1
              FROM oms.ChannelOrderHolds h
              JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open'",
            new { ownerId, orderId, status, resolutionAction, userId }, cancellationToken: ct));

    public async Task<bool> SetCancelInfoAsync(Guid ownerId, Guid orderId, string reason, string cancelledBy, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelOrders
              SET CancelReason = @reason, CancelledBy = @cancelledBy, CancelRequestedAt = ISNULL(CancelRequestedAt, SYSUTCDATETIME())
              WHERE Id = @orderId AND OwnerId = @ownerId",
            new { ownerId, orderId, reason, cancelledBy }, cancellationToken: ct)) == 1;

    public async Task<bool> UpdateFieldsAsync(Guid ownerId, OrderUpdateFields f, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelOrders
              SET RecipientName  = COALESCE(@RecipientName, RecipientName),
                  RecipientPhone = COALESCE(@RecipientPhone, RecipientPhone),
                  AddressLine    = COALESCE(@AddressLine, AddressLine),
                  PostalCode     = COALESCE(@PostalCode, PostalCode),
                  SubDistrictId  = COALESCE(@SubDistrictId, SubDistrictId),
                  DistrictId     = COALESCE(@DistrictId, DistrictId),
                  ProvinceId     = COALESCE(@ProvinceId, ProvinceId),
                  SubDistrict    = COALESCE(@SubDistrict, SubDistrict),
                  District       = COALESCE(@District, District),
                  Province       = COALESCE(@Province, Province),
                  AddressQuality = CASE WHEN @SubDistrictId IS NOT NULL THEN 'Structured' ELSE AddressQuality END,
                  ShipByDeadline = COALESCE(@ShipByDeadline, ShipByDeadline),
                  SellerNote     = COALESCE(@SellerNote, SellerNote),
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE OwnerId = @ownerId AND ExternalOrderId = @ExternalOrderId
                AND Status IN ('Received', 'OnHold')",
            new
            {
                ownerId, userId, f.ExternalOrderId, f.RecipientName, f.RecipientPhone, f.AddressLine, f.PostalCode,
                f.SubDistrictId, f.DistrictId, f.ProvinceId, f.SubDistrict, f.District, f.Province, f.ShipByDeadline, f.SellerNote,
            }, cancellationToken: ct)) > 0;

    private Task InsertHistoryAsync(Guid orderId, string? from, string to, string source, string? note, Guid? userId, IDbTransaction? tx, CancellationToken ct) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedBy)
              VALUES (@orderId, @from, @to, @source, @note, @userId);",
            new { orderId, from, to, source, note, userId }, tx, cancellationToken: ct));

    private bool EnsureOpen()
    {
        if (_db.State == ConnectionState.Open) return false;
        _db.Open();
        return true;
    }
}
