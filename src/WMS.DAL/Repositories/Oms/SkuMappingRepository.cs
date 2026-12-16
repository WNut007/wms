using System.Data;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// oms.ChannelItems → oms.SkuMappings (+ components). A mapping is never edited
// in place: saving closes the current one (EffectiveTo, Superseded) and inserts
// a new one, so order lines that point at the old SkuMappingId keep their
// meaning. Every query joins oms.Shops on OwnerId.
internal sealed class SkuMappingRepository : ISkuMappingRepository
{
    private readonly IDbConnection _db;

    public SkuMappingRepository(IDbConnection db) => _db = db;

    // Current mapping per item + display columns. @ownerId is bound by callers.
    private const string ItemSelect = @"
        ci.Id, ci.ShopId, s.ShopName, c.Code AS ChannelCode, c.Name AS ChannelName,
        ci.ExternalItemId, ci.ExternalVariationId, ci.SellerSku, ci.ItemName, ci.VariationName, ci.LivePrice,
        ci.MappingStatus, ci.Version,
        m.Id AS MappingId, m.MappingType, m.MatchMethod, m.EffectiveFrom AS MappedAt,
        p.Code AS ProductCode, p.Name AS ProductName, p.NameEn AS ProductNameEn, u.Code AS UomCode, m.QuantityPerUnit,
        (SELECT COUNT(*) FROM oms.SkuMappingComponents k WHERE k.SkuMappingId = m.Id) AS ComponentCount,
        (SELECT COUNT(DISTINCT o.Id)
           FROM oms.ChannelOrderLines l
           JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId AND o.OwnerId = @ownerId AND o.Status = 'OnHold'
          WHERE l.ChannelItemId = ci.Id
            AND EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h
                        WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open' AND h.ReasonCode = 'UnmappedSku')) AS WaitingOrders
        FROM oms.ChannelItems ci
        JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
        JOIN master.Channels c ON c.Id = s.ChannelId
        OUTER APPLY (SELECT TOP (1) sm.Id, sm.MappingType, sm.MatchMethod, sm.EffectiveFrom, sm.ProductId, sm.UomId, sm.QuantityPerUnit
                     FROM oms.SkuMappings sm
                     WHERE sm.ChannelItemId = ci.Id AND sm.OwnerId = @ownerId
                       AND sm.EffectiveTo IS NULL AND sm.Status = 'Active') m
        LEFT JOIN master.Products p ON p.Id = m.ProductId
        LEFT JOIN master.UnitsOfMeasure u ON u.Id = m.UomId";

    private const string Filter = @"
        WHERE (@shopId IS NULL OR ci.ShopId = @shopId)
          AND (@status IS NULL
               OR (@status = 'Unmapped' AND ci.MappingStatus IN ('Unmapped', 'Suggested'))
               OR ci.MappingStatus = @status)
          AND (@search IS NULL
               OR ci.SellerSku LIKE @prefix ESCAPE '\'
               OR ci.ExternalItemId LIKE @prefix ESCAPE '\'
               OR ci.ItemName LIKE @contains ESCAPE '\'
               OR p.Code LIKE @prefix ESCAPE '\'
               OR p.Name LIKE @contains ESCAPE '\'
               OR p.NameEn LIKE @contains ESCAPE '\')";

    public async Task<SkuItemPage> GetPageAsync(SkuItemQuery q, CancellationToken ct = default)
    {
        var size = Math.Clamp(q.PageSize, 1, 200);
        var page = Math.Max(1, q.Page);
        var search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim();
        var args = new
        {
            ownerId = q.OwnerId, shopId = q.ShopId, status = q.MappingStatus, search,
            prefix = OmsCatalogRepository.EscapeLike(search ?? "") + "%",
            contains = "%" + OmsCatalogRepository.EscapeLike(search ?? "") + "%",
            skip = (page - 1) * size, size,
        };
        // Waiting items first (they block orders), then unmapped, then by SKU.
        var rows = (await _db.QueryAsync<SkuItemRow>(new CommandDefinition(
            $@"SELECT * FROM (SELECT {ItemSelect} {Filter}) x
               ORDER BY CASE WHEN x.WaitingOrders > 0 THEN 0 WHEN x.MappingStatus IN ('Unmapped','Suggested') THEN 1 ELSE 2 END,
                        x.SellerSku, x.ExternalItemId, x.ExternalVariationId
               OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY",
            args, cancellationToken: ct))).AsList();
        var total = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            $@"SELECT COUNT(*)
               FROM oms.ChannelItems ci
               JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
               OUTER APPLY (SELECT TOP (1) sm.ProductId FROM oms.SkuMappings sm
                            WHERE sm.ChannelItemId = ci.Id AND sm.OwnerId = @ownerId
                              AND sm.EffectiveTo IS NULL AND sm.Status = 'Active') m
               LEFT JOIN master.Products p ON p.Id = m.ProductId
               {Filter}",
            args, cancellationToken: ct));
        return new SkuItemPage(rows, total);
    }

    public async Task<IReadOnlyDictionary<string, int>> GetCountsAsync(Guid ownerId, Guid? shopId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<(string Status, int N)>(new CommandDefinition(
            @"SELECT CASE WHEN ci.MappingStatus = 'Suggested' THEN 'Unmapped' ELSE ci.MappingStatus END AS Status, COUNT(*) AS N
              FROM oms.ChannelItems ci
              JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
              WHERE (@shopId IS NULL OR ci.ShopId = @shopId)
              GROUP BY CASE WHEN ci.MappingStatus = 'Suggested' THEN 'Unmapped' ELSE ci.MappingStatus END",
            new { ownerId, shopId }, cancellationToken: ct));
        var d = rows.ToDictionary(r => r.Status, r => r.N, StringComparer.Ordinal);
        d["all"] = d.Values.Sum();
        return d;
    }

    public async Task<SkuItemDetail?> GetDetailAsync(Guid ownerId, Guid itemId, CancellationToken ct = default)
    {
        var item = await _db.QuerySingleOrDefaultAsync<SkuItemRow>(new CommandDefinition(
            $"SELECT {ItemSelect} WHERE ci.Id = @itemId", new { ownerId, itemId }, cancellationToken: ct));
        if (item is null) return null;

        var current = item.MappingId is { } mid
            ? await _db.QuerySingleAsync<(Guid? ProductId, Guid? UomId)>(new CommandDefinition(
                "SELECT ProductId, UomId FROM oms.SkuMappings WHERE Id = @mid", new { mid }, cancellationToken: ct))
            : default;

        var components = item.MappingId is { } bid && item.MappingType == "Bundle"
            ? (await _db.QueryAsync<SkuComponentRow>(new CommandDefinition(
                @"SELECT k.ProductId, p.Code AS ProductCode, p.Name AS ProductName, p.NameEn AS ProductNameEn, k.UomId, u.Code AS UomCode, k.Quantity, k.IsGift
                  FROM oms.SkuMappingComponents k
                  JOIN master.Products p ON p.Id = k.ProductId
                  JOIN master.UnitsOfMeasure u ON u.Id = k.UomId
                  WHERE k.SkuMappingId = @bid
                  ORDER BY k.IsGift, p.Code", new { bid }, cancellationToken: ct))).AsList()
            : new List<SkuComponentRow>();

        var history = (await _db.QueryAsync<SkuMappingHistoryRow>(new CommandDefinition(
            @"SELECT TOP (20) sm.Id, sm.MappingType, sm.Status, sm.MatchMethod, sm.EffectiveFrom, sm.EffectiveTo,
                     p.Code AS ProductCode, u.Code AS UomCode, sm.QuantityPerUnit,
                     (SELECT COUNT(*) FROM oms.SkuMappingComponents k WHERE k.SkuMappingId = sm.Id) AS ComponentCount,
                     COALESCE(us.FullName, us.Email) AS CreatedByName
              FROM oms.SkuMappings sm
              LEFT JOIN master.Products p ON p.Id = sm.ProductId
              LEFT JOIN master.UnitsOfMeasure u ON u.Id = sm.UomId
              LEFT JOIN security.Users us ON us.Id = sm.CreatedBy
              WHERE sm.ChannelItemId = @itemId AND sm.OwnerId = @ownerId
              ORDER BY sm.EffectiveFrom DESC", new { ownerId, itemId }, cancellationToken: ct))).AsList();

        return new SkuItemDetail
        {
            Item = item,
            ProductId = current.ProductId,
            UomId = current.UomId,
            Components = components,
            History = history,
        };
    }

    public async Task<Guid?> SaveMappingAsync(
        Guid ownerId, Guid itemId, int expectedVersion, NewSkuMapping m, Guid? userId, CancellationToken ct = default)
    {
        var mappingId = Guid.NewGuid();
        return await InTransactionAsync(async tx =>
        {
            if (!await TouchItemAsync(ownerId, itemId, expectedVersion, "Mapped", userId, tx, ct)) return (Guid?)null;
            await CloseCurrentAsync(ownerId, itemId, "Superseded", userId, tx, ct);

            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.SkuMappings (Id, ChannelItemId, OwnerId, MappingType, ProductId, UomId, QuantityPerUnit,
                                               EffectiveFrom, Status, MatchMethod, MappedBySide, CreatedBy)
                  VALUES (@mappingId, @itemId, @ownerId, @MappingType, @ProductId, @UomId, @QuantityPerUnit,
                          SYSUTCDATETIME(), 'Active', @MatchMethod, 'Operator', @userId);",
                new
                {
                    mappingId, itemId, ownerId, m.MappingType,
                    ProductId = m.MappingType == "Single" ? m.ProductId : null,
                    UomId = m.MappingType == "Single" ? m.UomId : null,
                    QuantityPerUnit = m.MappingType == "Single" ? m.QuantityPerUnit : null,
                    m.MatchMethod, userId,
                }, tx, cancellationToken: ct));

            if (m.MappingType == "Bundle")
            {
                foreach (var k in m.Components)
                {
                    await _db.ExecuteAsync(new CommandDefinition(
                        @"INSERT INTO oms.SkuMappingComponents (SkuMappingId, ProductId, UomId, Quantity, IsGift)
                          VALUES (@mappingId, @ProductId, @UomId, @Quantity, @IsGift);",
                        new { mappingId, k.ProductId, k.UomId, k.Quantity, k.IsGift }, tx, cancellationToken: ct));
                }
            }
            return mappingId;
        }, ct);
    }

    public Task<bool> SetIgnoredAsync(Guid ownerId, Guid itemId, int expectedVersion, bool ignore, Guid? userId, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            if (!await TouchItemAsync(ownerId, itemId, expectedVersion, ignore ? "Ignored" : "Unmapped", userId, tx, ct)) return false;
            // Ignoring an item turns its mapping off (Disabled) so no new order
            // resolves through it; un-ignoring starts from Unmapped.
            if (ignore) await CloseCurrentAsync(ownerId, itemId, "Disabled", userId, tx, ct);
            return true;
        }, ct);

    public async Task<Guid> CreateSellerSkuAsync(
        Guid ownerId, Guid shopId, string sellerSku, string name, decimal? price, Guid? userId, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        // Off-platform SKUs use (ExternalItemId = SKU, ExternalVariationId = '').
        // Items created for plain products use the UOM code as variation, so the
        // two never collide on UX_ChannelItems_Shop_Item_Variation.
        var n = await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.ChannelItems (Id, ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName,
                                           ListingStatus, LivePrice, MappingStatus, CreatedBy)
              SELECT @id, s.Id, @sku, '', @sku, @name, 'Live', @price, 'Unmapped', @userId
              FROM oms.Shops s
              WHERE s.Id = @shopId AND s.OwnerId = @ownerId
                AND NOT EXISTS (SELECT 1 FROM oms.ChannelItems x WITH (UPDLOCK, HOLDLOCK)
                                JOIN oms.Shops s2 ON s2.Id = x.ShopId AND s2.OwnerId = @ownerId
                                JOIN master.Channels c2 ON c2.Id = s2.ChannelId AND c2.Code IN ('MANUAL', 'IMPORT')
                                WHERE x.SellerSku = @sku AND x.ExternalVariationId = '');",
            new { id, ownerId, shopId, sku = sellerSku, name, price, userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException($"มี SKU \"{sellerSku}\" อยู่แล้ว");
        return id;
    }

    public Task<SellerSkuHit?> FindSellerSkuAsync(Guid ownerId, string sellerSku, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<SellerSkuHit?>(new CommandDefinition(
            $@"SELECT TOP (1) {SellerSkuColumns}
               {SellerSkuFrom} ci.SellerSku = @sku
               ORDER BY c.Code",
            new { ownerId, sku = sellerSku.Trim() }, cancellationToken: ct));

    public async Task<IReadOnlyList<SellerSkuHit>> SearchSellerSkusAsync(Guid ownerId, string term, int top, CancellationToken ct = default)
    {
        term = (term ?? "").Trim();
        return (await _db.QueryAsync<SellerSkuHit>(new CommandDefinition(
            $@"SELECT TOP (@top) {SellerSkuColumns}
               {SellerSkuFrom} (ci.SellerSku LIKE @prefix ESCAPE '\'
                    OR (LEN(@term) >= 2 AND ci.ItemName LIKE @contains ESCAPE '\'))
               ORDER BY ci.SellerSku",
            new
            {
                ownerId, term, top = Math.Clamp(top, 1, 50),
                prefix = OmsCatalogRepository.EscapeLike(term) + "%",
                contains = "%" + OmsCatalogRepository.EscapeLike(term) + "%",
            }, cancellationToken: ct))).AsList();
    }

    // Owner-defined SKUs only (variation ''), on the Owner's off-platform shops,
    // with a current mapping. Product items (variation = UOM code) are found
    // through the product catalogue instead.
    private const string SellerSkuColumns =
        "ci.Id AS ItemId, m.Id AS MappingId, ci.SellerSku, ci.ItemName, m.MappingType, ci.LivePrice AS Price";
    private const string SellerSkuFrom = @"
        FROM oms.ChannelItems ci
        JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
        JOIN master.Channels c ON c.Id = s.ChannelId AND c.Code IN ('MANUAL', 'IMPORT')
        CROSS APPLY (SELECT TOP (1) sm.Id, sm.MappingType FROM oms.SkuMappings sm
                     WHERE sm.ChannelItemId = ci.Id AND sm.OwnerId = @ownerId
                       AND sm.EffectiveTo IS NULL AND sm.Status = 'Active') m
        WHERE ci.ExternalVariationId = '' AND ci.MappingStatus = 'Mapped'
          AND ";

    public async Task<IReadOnlyList<UnmappedItemRow>> GetUnmappedAsync(Guid ownerId, Guid? shopId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<UnmappedItemRow>(new CommandDefinition(
            @"SELECT TOP (@top) ci.Id, ci.Version, ci.SellerSku
              FROM oms.ChannelItems ci
              JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
              WHERE ci.MappingStatus IN ('Unmapped', 'Suggested') AND ci.SellerSku IS NOT NULL
                AND (@shopId IS NULL OR ci.ShopId = @shopId)
              ORDER BY ci.SellerSku",
            new { ownerId, shopId, top = Math.Clamp(top, 1, 2000) }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<WaitingOrderRow>> GetWaitingOrdersAsync(
        Guid ownerId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default)
    {
        if (itemIds.Count == 0) return Array.Empty<WaitingOrderRow>();
        return (await _db.QueryAsync<WaitingOrderRow>(new CommandDefinition(
            @"SELECT DISTINCT o.Id AS OrderId, o.Version
              FROM oms.ChannelOrders o
              JOIN oms.ChannelOrderLines l ON l.ChannelOrderId = o.Id
              WHERE o.OwnerId = @ownerId AND o.Status = 'OnHold' AND l.ChannelItemId IN @itemIds
                AND EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h
                            WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open' AND h.ReasonCode = 'UnmappedSku')",
            new { ownerId, itemIds = itemIds.Distinct().ToArray() }, cancellationToken: ct))).AsList();
    }

    public Task<UnmappedHoldOutcome> ResolveUnmappedHoldAsync(
        Guid ownerId, Guid orderId, int expectedVersion, Guid? userId, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            // Every active line must resolve to a current mapping (or already carry one).
            var missing = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"SELECT COUNT(*)
                  FROM oms.ChannelOrderLines l
                  JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId AND o.OwnerId = @ownerId
                  WHERE l.ChannelOrderId = @orderId AND l.Status = 'Active' AND l.SkuMappingId IS NULL
                    AND NOT EXISTS (SELECT 1 FROM oms.SkuMappings sm
                                    WHERE sm.ChannelItemId = l.ChannelItemId AND sm.OwnerId = @ownerId
                                      AND sm.EffectiveTo IS NULL AND sm.Status = 'Active')",
                new { ownerId, orderId }, tx, cancellationToken: ct));
            if (missing > 0) return UnmappedHoldOutcome.NotReady;

            // Pin the mapping each line resolved through (meaning stays fixed if it changes later).
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE l SET SkuMappingId = sm.Id, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = l.Version + 1
                  FROM oms.ChannelOrderLines l
                  JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId AND o.OwnerId = @ownerId
                  JOIN oms.SkuMappings sm ON sm.ChannelItemId = l.ChannelItemId AND sm.OwnerId = @ownerId
                                         AND sm.EffectiveTo IS NULL AND sm.Status = 'Active'
                  WHERE l.ChannelOrderId = @orderId AND l.Status = 'Active' AND l.SkuMappingId IS NULL",
                new { ownerId, orderId, userId }, tx, cancellationToken: ct));

            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE h SET Status = 'Resolved', ResolutionAction = 'Mapped', ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @userId,
                             UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = h.Version + 1
                  FROM oms.ChannelOrderHolds h
                  JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
                  WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open' AND h.ReasonCode = 'UnmappedSku'",
                new { ownerId, orderId, userId }, tx, cancellationToken: ct));

            // Last open hold gone → back to Received, guarded by Version.
            var moved = await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.ChannelOrders
                  SET Status = 'Received', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @orderId AND OwnerId = @ownerId AND Status = 'OnHold' AND Version = @expectedVersion
                    AND NOT EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open');
                  IF @@ROWCOUNT = 1
                      INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedBy)
                      VALUES (@orderId, 'OnHold', 'Received', 'User', N'จับคู่ SKU แล้ว', @userId);",
                new { ownerId, orderId, expectedVersion, userId }, tx, cancellationToken: ct));
            return moved > 0 ? UnmappedHoldOutcome.Released : UnmappedHoldOutcome.HoldClosed;
        }, ct);

    // Item row: owner check + optimistic concurrency + new MappingStatus.
    private async Task<bool> TouchItemAsync(Guid ownerId, Guid itemId, int expectedVersion, string status, Guid? userId, IDbTransaction? tx, CancellationToken ct)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE ci SET MappingStatus = @status, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = ci.Version + 1
              FROM oms.ChannelItems ci
              JOIN oms.Shops s ON s.Id = ci.ShopId AND s.OwnerId = @ownerId
              WHERE ci.Id = @itemId AND ci.Version = @expectedVersion",
            new { ownerId, itemId, expectedVersion, status, userId }, tx, cancellationToken: ct));
        return n == 1;
    }

    // EffectiveTo must be later than EffectiveFrom (CK_SkuMappings_Effective);
    // a mapping replaced within the same clock tick gets EffectiveFrom + 1 µs.
    private Task CloseCurrentAsync(Guid ownerId, Guid itemId, string status, Guid? userId, IDbTransaction? tx, CancellationToken ct) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.SkuMappings
              SET Status = @status,
                  EffectiveTo = CASE WHEN SYSUTCDATETIME() > EffectiveFrom THEN SYSUTCDATETIME() ELSE DATEADD(MICROSECOND, 1, EffectiveFrom) END,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE ChannelItemId = @itemId AND OwnerId = @ownerId AND EffectiveTo IS NULL AND Status = 'Active'",
            new { ownerId, itemId, status, userId }, tx, cancellationToken: ct));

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
