using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// oms.ChannelStockLevels / StockSyncLog and the inputs for the sellable
// quantity each platform shop is told it may sell.
internal sealed class StockSyncRepository : IStockSyncRepository
{
    private readonly IDbConnection _db;

    public StockSyncRepository(IDbConnection db) => _db = db;

    private const string ShopColumns = @"
        s.Id, s.OwnerId, s.ChannelId, c.Code AS ChannelCode, s.ShopName, s.Status, s.StockSyncEnabled,
        s.StockAllocationMode, s.StockAllocationPct, s.LastStockSyncAt";

    // Connected platform shops whose tokens work. Stock sync on or off is the caller's call.
    public async Task<IReadOnlyList<StockSyncShopRow>> GetPlatformShopsAsync(Guid? ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StockSyncShopRow>(new CommandDefinition(
            $@"SELECT {ShopColumns}
               FROM oms.Shops s
               JOIN master.Channels c ON c.Id = s.ChannelId
               JOIN integration.ShopCredentials sc ON sc.ShopId = s.Id
               WHERE c.Code IN ('SHOPEE', 'LAZADA', 'TIKTOK') AND s.Status = 'Active' AND sc.Status = 'Valid'
                 AND (@ownerId IS NULL OR s.OwnerId = @ownerId)
               ORDER BY s.ShopName",
            new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<StockSyncItemRow>> GetMappedItemsAsync(Guid shopId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StockSyncItemRow>(new CommandDefinition(
            @"SELECT ci.Id AS ChannelItemId, ci.ExternalItemId, ci.ExternalVariationId,
                     JSON_VALUE(ci.PlatformDataJson, '$.locationId') AS LocationId,
                     m.Id AS MappingId, m.MappingType, m.ProductId, m.UomId, m.QuantityPerUnit
              FROM oms.ChannelItems ci
              CROSS APPLY (SELECT TOP (1) sm.Id, sm.MappingType, sm.ProductId, sm.UomId, sm.QuantityPerUnit
                           FROM oms.SkuMappings sm
                           WHERE sm.ChannelItemId = ci.Id AND sm.EffectiveTo IS NULL AND sm.Status = 'Active'
                           ORDER BY sm.EffectiveFrom DESC) m
              WHERE ci.ShopId = @shopId AND ci.MappingStatus = 'Mapped'
                AND ci.ListingStatus NOT IN ('Deleted', 'Inactive')",
            new { shopId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<BundleComponentRow>> GetComponentsAsync(IReadOnlyCollection<Guid> mappingIds, CancellationToken ct = default)
    {
        if (mappingIds.Count == 0) return Array.Empty<BundleComponentRow>();
        return (await _db.QueryAsync<BundleComponentRow>(new CommandDefinition(
            @"SELECT SkuMappingId, ProductId, UomId, Quantity, IsGift
              FROM oms.SkuMappingComponents WHERE SkuMappingId IN @mappingIds",
            new { mappingIds }, cancellationToken: ct))).AsList();
    }

    public async Task<StockSyncOwnerSettings> GetOwnerSettingsAsync(Guid ownerId, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<StockSyncOwnerSettings>(new CommandDefinition(
            @"SELECT SellableStage, MinShelfLifeDaysForSale, DefaultBufferQty, DefaultBufferPct, BlackoutBufferPct
              FROM oms.OwnerSettings WHERE OwnerId = @ownerId",
            new { ownerId }, cancellationToken: ct)) ?? new StockSyncOwnerSettings();

    public async Task<IReadOnlyList<StockBufferRuleRow>> GetBufferRulesAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StockBufferRuleRow>(new CommandDefinition(
            @"SELECT Id, ShopId, ProductId, BufferQty, BufferPct
              FROM oms.StockBufferRules WHERE OwnerId = @ownerId AND IsActive = 1",
            new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<ShopStockAllocationRow>> GetShopAllocationsAsync(Guid shopId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ShopStockAllocationRow>(new CommandDefinition(
            "SELECT ProductId, Mode, Value FROM oms.ShopStockAllocations WHERE ShopId = @shopId AND IsActive = 1",
            new { shopId }, cancellationToken: ct))).AsList();

    // Sellable = on hand - allocated in the shop's warehouses, counting only
    // locations the Owner's sellable stage allows and lots with enough shelf
    // life left; minus demand WMS has not allocated yet: fulfilment order lines
    // sent to those warehouses, and channel order lines of this Owner not yet
    // routed anywhere (they will take stock from somewhere).
    public async Task<IReadOnlyList<SellableQtyRow>> GetSellableAsync(Guid ownerId, IReadOnlyCollection<Guid> warehouseIds,
        IReadOnlyCollection<Guid> productIds, DateTime today, CancellationToken ct = default)
    {
        if (warehouseIds.Count == 0 || productIds.Count == 0) return Array.Empty<SellableQtyRow>();
        var rows = await _db.QueryAsync<SellableQtyRow>(new CommandDefinition(
            @"DECLARE @stage VARCHAR(20), @shelf INT;
              SELECT @stage = SellableStage, @shelf = MinShelfLifeDaysForSale FROM oms.OwnerSettings WHERE OwnerId = @ownerId;
              SET @stage = ISNULL(@stage, 'AfterPutaway');

              WITH stock AS (
                  SELECT s.ProductId, SUM(s.QuantityOnHand - s.QuantityAllocated) AS Qty
                  FROM inventory.Stock s
                  JOIN master.Locations loc ON loc.Id = s.LocationId
                  JOIN master.Zones z ON z.Id = loc.ZoneId
                  LEFT JOIN oms.OwnerWarehouseSettings ows ON ows.OwnerId = @ownerId AND ows.WarehouseId = loc.WarehouseId
                  LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
                  WHERE s.OwnerId = @ownerId AND s.ProductId IN @productIds AND loc.WarehouseId IN @warehouseIds
                    AND z.Type NOT IN ('Quarantine', 'Returns')
                    AND (ISNULL(ows.SellableStageOverride, @stage) = 'AfterReceived' OR z.Type NOT IN ('Receiving', 'Staging'))
                    AND (@shelf IS NULL OR lot.ExpiryDate IS NULL OR lot.ExpiryDate >= DATEADD(DAY, @shelf, @today))
                  GROUP BY s.ProductId),
              fo AS (
                  SELECT fol.ProductId,
                         SUM(CASE WHEN d.OpenQty > 0 THEN d.OpenQty ELSE 0 END) AS Qty
                  FROM oms.FulfillmentOrderLines fol
                  JOIN oms.FulfillmentOrders f ON f.Id = fol.FulfillmentOrderId
                  OUTER APPLY master.tvf_UomFactor(fol.ProductId, fol.UomId) uf
                  LEFT JOIN outbound.SalesOrderLines sol ON sol.Id = fol.SalesOrderLineId
                  LEFT JOIN outbound.SalesOrders so ON so.Id = f.SalesOrderId
                  CROSS APPLY (SELECT fol.Quantity * ISNULL(uf.Factor, 1) - ISNULL(sol.AllocatedQuantity, 0) - ISNULL(sol.PickedQuantity, 0) AS OpenQty) d
                  WHERE f.OwnerId = @ownerId AND fol.ProductId IN @productIds AND f.WarehouseId IN @warehouseIds
                    AND f.Status NOT IN ('Cancelled', 'Shipped', 'Delivered', 'Returned')
                    AND (so.Id IS NULL OR so.Status <> 'Cancelled')
                  GROUP BY fol.ProductId),
              open_lines AS (
                  SELECT l.Id, l.Quantity - l.CancelledQty AS Qty, l.SkuMappingId
                  FROM oms.ChannelOrderLines l
                  JOIN oms.ChannelOrders co ON co.Id = l.ChannelOrderId
                  WHERE co.OwnerId = @ownerId AND l.Status = 'Active' AND l.SkuMappingId IS NOT NULL AND l.LineKind <> 'Kit'
                    AND co.Status IN ('Received', 'OnHold', 'Routed', 'InFulfillment', 'PartiallyShipped')
                    AND NOT EXISTS (SELECT 1 FROM oms.FulfillmentOrderLines x
                                    JOIN oms.FulfillmentOrders xf ON xf.Id = x.FulfillmentOrderId
                                    WHERE x.ChannelOrderLineId = l.Id AND xf.Status <> 'Cancelled')),
              unrouted AS (
                  SELECT u.ProductId, SUM(u.Qty * ISNULL(uf.Factor, 1)) AS Qty
                  FROM (
                      SELECT sm.ProductId, sm.UomId, ol.Qty * sm.QuantityPerUnit AS Qty
                      FROM open_lines ol JOIN oms.SkuMappings sm ON sm.Id = ol.SkuMappingId
                      WHERE sm.MappingType = 'Single'
                      UNION ALL
                      SELECT c.ProductId, c.UomId, ol.Qty * c.Quantity
                      FROM open_lines ol JOIN oms.SkuMappingComponents c ON c.SkuMappingId = ol.SkuMappingId
                  ) u
                  OUTER APPLY master.tvf_UomFactor(u.ProductId, u.UomId) uf
                  WHERE u.ProductId IN @productIds
                  GROUP BY u.ProductId),
              keys AS (
                  SELECT ProductId FROM stock UNION SELECT ProductId FROM fo UNION SELECT ProductId FROM unrouted),
              free AS (
                  SELECT k.ProductId, ISNULL(s.Qty, 0) - ISNULL(f.Qty, 0) - ISNULL(u.Qty, 0) AS Qty
                  FROM keys k
                  LEFT JOIN stock s ON s.ProductId = k.ProductId
                  LEFT JOIN fo f ON f.ProductId = k.ProductId
                  LEFT JOIN unrouted u ON u.ProductId = k.ProductId)
              -- base units (migration 040), returned once per unit on the product's Pack Key
              SELECT fr.ProductId, l.UomId, fr.Qty / l.QtyPerBase AS Quantity
              FROM free fr
              JOIN master.Products p ON p.Id = fr.ProductId
              JOIN master.PackKeyLevels l ON l.PackKeyId = p.PackKeyId AND (l.IsActive = 1 OR l.UomId = p.BaseUomId);",
            new { ownerId, warehouseIds, productIds, today = today.Date }, cancellationToken: ct));
        return rows.AsList();
    }

    // Stores the new numbers. NeedsPush when the number changed, the last push
    // did not land, or the platform has not heard from us for a day (drift).
    public async Task SaveComputedAsync(Guid shopId, IReadOnlyList<ComputedStockLevel> levels, DateTime staleBefore, CancellationToken ct = default)
    {
        foreach (var chunk in levels.Chunk(200))
        {
            var ids = chunk.Select(c => c.ChannelItemId).ToList();
            var qtys = chunk.Select(c => c.Quantity).ToList();
            var json = System.Text.Json.JsonSerializer.Serialize(chunk.Select(c => new { id = c.ChannelItemId, q = c.Quantity }));
            await _db.ExecuteAsync(new CommandDefinition(
                @"MERGE oms.ChannelStockLevels AS t
                  USING (SELECT j.id AS ChannelItemId, j.q AS Qty
                         FROM OPENJSON(@json) WITH (id UNIQUEIDENTIFIER '$.id', q DECIMAL(18,4) '$.q') j
                         JOIN oms.ChannelItems ci ON ci.Id = j.id AND ci.ShopId = @shopId) AS s
                     ON t.ChannelItemId = s.ChannelItemId
                  WHEN MATCHED THEN UPDATE SET
                      ComputedQty = s.Qty, LastComputedAt = SYSUTCDATETIME(),
                      NeedsPush = CASE WHEN t.SyncEnabled = 0 THEN 0
                                       WHEN t.LastPushedQty IS NULL OR t.LastPushedQty <> s.Qty THEN 1
                                       WHEN t.LastPushStatus NOT IN ('Ok') THEN 1
                                       WHEN t.LastPushedAt IS NULL OR t.LastPushedAt < @staleBefore THEN 1
                                       ELSE 0 END
                  WHEN NOT MATCHED THEN INSERT (ChannelItemId, ComputedQty, LastComputedAt, NeedsPush)
                      VALUES (s.ChannelItemId, s.Qty, SYSUTCDATETIME(), 1);",
                new { json, shopId, staleBefore }, cancellationToken: ct));
        }
        await _db.ExecuteAsync(new CommandDefinition(
            "UPDATE oms.Shops SET LastStockSyncAt = SYSUTCDATETIME() WHERE Id = @shopId",
            new { shopId }, cancellationToken: ct));
    }

    // Items to push now: an item the platform refused waits until `retryBefore` has passed its last try.
    public async Task<IReadOnlyList<StockPushCandidateRow>> GetPushCandidatesAsync(Guid shopId, DateTime retryBefore, int top,
        CancellationToken ct = default) =>
        (await _db.QueryAsync<StockPushCandidateRow>(new CommandDefinition(
            @"SELECT TOP (@top) l.ChannelItemId, ci.ExternalItemId, ci.ExternalVariationId,
                     JSON_VALUE(ci.PlatformDataJson, '$.locationId') AS LocationId,
                     l.ComputedQty, l.LastPushedQty, l.LastPushStatus
              FROM oms.ChannelStockLevels l
              JOIN oms.ChannelItems ci ON ci.Id = l.ChannelItemId
              WHERE ci.ShopId = @shopId AND l.NeedsPush = 1 AND l.SyncEnabled = 1 AND ci.MappingStatus = 'Mapped'
                AND (l.LastPushStatus NOT IN ('Failed', 'BlockedByPlatform') OR l.LastAttemptAt IS NULL OR l.LastAttemptAt < @retryBefore)
              ORDER BY CASE WHEN l.LastPushedQty IS NULL OR l.LastPushedQty > l.ComputedQty THEN 0 ELSE 1 END, l.LastComputedAt",
            new { shopId, retryBefore, top }, cancellationToken: ct))).AsList();

    // result: Ok / Failed / BlockedByPlatform / Blackout.
    public Task RecordPushAsync(Guid shopId, Guid channelItemId, decimal qty, string trigger, string result,
        string? errorCode, string? errorMessage, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelStockLevels
              SET LastAttemptAt = SYSUTCDATETIME(), LastPushStatus = @result,
                  LastPushedQty = CASE WHEN @result = 'Ok' THEN @qty ELSE LastPushedQty END,
                  LastPushedAt = CASE WHEN @result = 'Ok' THEN SYSUTCDATETIME() ELSE LastPushedAt END,
                  LastError = CASE WHEN @result = 'Ok' THEN NULL ELSE LEFT(@errorMessage, 300) END,
                  NeedsPush = CASE WHEN @result = 'Ok' AND ComputedQty = @qty THEN 0 ELSE NeedsPush END
              WHERE ChannelItemId = @channelItemId;
              IF @result <> 'Blackout'
                  INSERT INTO oms.StockSyncLog (ShopId, ChannelItemId, QtySent, TriggerType, Result, ErrorCode, ErrorMessage)
                  VALUES (@shopId, @channelItemId, @qty, @trigger, @result, LEFT(@errorCode, 60), LEFT(@errorMessage, 500));",
            new { shopId, channelItemId, qty, trigger, result, errorCode, errorMessage }, cancellationToken: ct));

    // Marks items held back by a blackout, once (the log is not flooded every pass).
    public Task MarkBlackoutAsync(Guid shopId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE l SET LastPushStatus = 'Blackout', LastError = NULL
              FROM oms.ChannelStockLevels l JOIN oms.ChannelItems ci ON ci.Id = l.ChannelItemId
              WHERE ci.ShopId = @shopId AND l.NeedsPush = 1 AND l.SyncEnabled = 1 AND l.LastPushStatus <> 'Blackout'",
            new { shopId }, cancellationToken: ct));

    // The blackout covering `at`, else the next one starting before `until`.
    public Task<PlatformBlackoutRow?> GetBlackoutAsync(Guid channelId, DateTime at, DateTime until, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<PlatformBlackoutRow?>(new CommandDefinition(
            @"SELECT TOP (1) Id, ApiGroup, StartsAt, EndsAt, Title
              FROM integration.PlatformBlackouts
              WHERE ChannelId = @channelId AND ApiGroup IN ('Stock', 'All') AND Region = 'TH'
                AND EndsAt > @at AND StartsAt < @until
              ORDER BY StartsAt",
            new { channelId, at, until }, cancellationToken: ct));

    // ---------------- catalogue import ----------------

    public Task SetItemPlatformStockAsync(Guid channelItemId, string? locationId, decimal? reportedQty, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelItems
              SET PlatformDataJson = CASE WHEN @locationId IS NULL THEN PlatformDataJson
                                          ELSE JSON_MODIFY(ISNULL(PlatformDataJson, '{}'), '$.locationId', @locationId) END,
                  ListingStatus = CASE WHEN ListingStatus IN ('Inactive', 'Deleted') THEN 'Live' ELSE ListingStatus END
              WHERE Id = @channelItemId;
              IF @reportedQty IS NOT NULL
                  MERGE oms.ChannelStockLevels AS t
                  USING (SELECT @channelItemId AS ChannelItemId) AS s ON t.ChannelItemId = s.ChannelItemId
                  WHEN MATCHED THEN UPDATE SET PlatformReportedQty = @reportedQty, PlatformCheckedAt = SYSUTCDATETIME()
                  WHEN NOT MATCHED THEN INSERT (ChannelItemId, PlatformReportedQty, PlatformCheckedAt)
                      VALUES (@channelItemId, @reportedQty, SYSUTCDATETIME());",
            new { channelItemId, locationId, reportedQty }, cancellationToken: ct));

    // ---------------- screen ----------------

    public async Task<IReadOnlyList<StockLevelListRow>> GetLevelsAsync(StockLevelFilter f, CancellationToken ct = default) =>
        (await _db.QueryAsync<StockLevelListRow>(new CommandDefinition(
            @"SELECT TOP (@Top) ci.Id AS ChannelItemId, s.Id AS ShopId, s.ShopName, c.Code AS ChannelCode,
                     ci.ItemName, ci.VariationName, ci.SellerSku, ci.MappingStatus,
                     p.Code AS ProductCode,
                     l.ComputedQty, l.LastComputedAt, l.LastPushedQty, l.LastPushedAt,
                     ISNULL(l.LastPushStatus, 'Never') AS LastPushStatus, l.LastError, l.PlatformReportedQty,
                     ISNULL(l.SyncEnabled, 1) AS SyncEnabled, ISNULL(l.NeedsPush, 0) AS NeedsPush
              FROM oms.ChannelItems ci
              JOIN oms.Shops s ON s.Id = ci.ShopId
              JOIN master.Channels c ON c.Id = s.ChannelId
              LEFT JOIN oms.ChannelStockLevels l ON l.ChannelItemId = ci.Id
              OUTER APPLY (SELECT TOP (1) sm.ProductId FROM oms.SkuMappings sm
                           WHERE sm.ChannelItemId = ci.Id AND sm.EffectiveTo IS NULL AND sm.Status = 'Active') m
              LEFT JOIN master.Products p ON p.Id = m.ProductId
              WHERE s.OwnerId = @OwnerId AND c.Code IN ('SHOPEE', 'LAZADA', 'TIKTOK')
                AND ci.ListingStatus NOT IN ('Deleted')
                AND (@ShopId IS NULL OR s.Id = @ShopId)
                AND (@Search IS NULL OR ci.ItemName LIKE '%' + @Search + '%' OR ci.SellerSku LIKE '%' + @Search + '%'
                     OR p.Code LIKE '%' + @Search + '%')
                AND (@ProblemsOnly = 0 OR ci.MappingStatus <> 'Mapped' OR l.LastPushStatus IN ('Failed', 'BlockedByPlatform')
                     OR (l.PlatformReportedQty IS NOT NULL AND l.LastPushedQty IS NOT NULL AND l.PlatformReportedQty <> l.LastPushedQty))
              ORDER BY CASE WHEN l.LastPushStatus = 'Failed' THEN 0 WHEN ci.MappingStatus <> 'Mapped' THEN 1 ELSE 2 END,
                       s.ShopName, ci.ItemName, ci.VariationName",
            new { f.OwnerId, f.ShopId, Search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim(), f.ProblemsOnly, f.Top },
            cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<StockSyncLogRow>> GetLogAsync(Guid ownerId, Guid channelItemId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<StockSyncLogRow>(new CommandDefinition(
            @"SELECT TOP (@top) g.Id, g.QtySent, g.TriggerType, g.Result, g.ErrorCode, g.ErrorMessage, g.CreatedAt
              FROM oms.StockSyncLog g JOIN oms.Shops s ON s.Id = g.ShopId
              WHERE g.ChannelItemId = @channelItemId AND s.OwnerId = @ownerId
              ORDER BY g.CreatedAt DESC, g.Id DESC",
            new { ownerId, channelItemId, top }, cancellationToken: ct))).AsList();

    public async Task<bool> SetItemSyncEnabledAsync(Guid ownerId, Guid channelItemId, bool enabled, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"IF EXISTS (SELECT 1 FROM oms.ChannelItems ci JOIN oms.Shops s ON s.Id = ci.ShopId
                         WHERE ci.Id = @channelItemId AND s.OwnerId = @ownerId)
              MERGE oms.ChannelStockLevels AS t
              USING (SELECT @channelItemId AS ChannelItemId) AS s ON t.ChannelItemId = s.ChannelItemId
              WHEN MATCHED THEN UPDATE SET SyncEnabled = @enabled,
                  NeedsPush = CASE WHEN @enabled = 1 THEN 1 ELSE 0 END,
                  LastPushStatus = CASE WHEN @enabled = 0 THEN 'Disabled' WHEN t.LastPushStatus = 'Disabled' THEN 'Never' ELSE t.LastPushStatus END
              WHEN NOT MATCHED THEN INSERT (ChannelItemId, SyncEnabled, NeedsPush, LastPushStatus)
                  VALUES (@channelItemId, @enabled, @enabled, CASE WHEN @enabled = 1 THEN 'Never' ELSE 'Disabled' END);",
            new { ownerId, channelItemId, enabled }, cancellationToken: ct)) > 0;

    public async Task<bool> SaveShopSettingsAsync(Guid ownerId, StockShopSettingsSave s, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.Shops
              SET StockSyncEnabled = @StockSyncEnabled, StockAllocationMode = @Mode,
                  StockAllocationPct = CASE WHEN @Mode = 'Percentage' THEN @Pct ELSE NULL END,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @ShopId AND OwnerId = @ownerId",
            new { ownerId, s.ShopId, s.StockSyncEnabled, s.Mode, s.Pct, userId }, cancellationToken: ct)) > 0;

    public Task SaveOwnerBufferAsync(Guid ownerId, OwnerBufferSave s, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"MERGE oms.OwnerSettings WITH (HOLDLOCK) AS t
              USING (SELECT @ownerId AS OwnerId) AS src ON t.OwnerId = src.OwnerId
              WHEN MATCHED THEN UPDATE SET DefaultBufferQty = @DefaultBufferQty, DefaultBufferPct = @DefaultBufferPct,
                  BlackoutBufferPct = @BlackoutBufferPct, MinShelfLifeDaysForSale = @MinShelfLifeDaysForSale,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = t.Version + 1
              WHEN NOT MATCHED THEN INSERT (OwnerId, DefaultBufferQty, DefaultBufferPct, BlackoutBufferPct, MinShelfLifeDaysForSale, CreatedBy)
                  VALUES (@ownerId, @DefaultBufferQty, @DefaultBufferPct, @BlackoutBufferPct, @MinShelfLifeDaysForSale, @userId);",
            new { ownerId, s.DefaultBufferQty, s.DefaultBufferPct, s.BlackoutBufferPct, s.MinShelfLifeDaysForSale, userId },
            cancellationToken: ct));

    // Manual "push everything now" for one shop.
    public Task<int> MarkShopForPushAsync(Guid ownerId, Guid shopId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE l SET NeedsPush = 1, LastAttemptAt = NULL
              FROM oms.ChannelStockLevels l
              JOIN oms.ChannelItems ci ON ci.Id = l.ChannelItemId
              JOIN oms.Shops s ON s.Id = ci.ShopId
              WHERE s.Id = @shopId AND s.OwnerId = @ownerId AND l.SyncEnabled = 1",
            new { ownerId, shopId }, cancellationToken: ct));
}
