using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace WMS.DAL.Repositories.Oms;

// Platform orders, items, parcels and tracking for the connectors.
internal sealed partial class IntegrationRepository
{
    // One ChannelItem per (shop, item, variation); refreshed with what the
    // platform shows now. Returns the current mapping, if any.
    public Task<PlatformItemLink> EnsurePlatformItemAsync(Guid shopId, PlatformItemUpsert i, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"MERGE oms.ChannelItems WITH (HOLDLOCK) AS t
                  USING (SELECT @shopId AS ShopId, @ExternalItemId AS ExternalItemId, @ExternalVariationId AS ExternalVariationId) AS s
                     ON t.ShopId = s.ShopId AND t.ExternalItemId = s.ExternalItemId AND t.ExternalVariationId = s.ExternalVariationId
                  WHEN MATCHED THEN UPDATE SET
                      SellerSku = COALESCE(@SellerSku, t.SellerSku), ItemName = LEFT(@ItemName, 500),
                      VariationName = COALESCE(LEFT(@VariationName, 200), t.VariationName),
                      LivePrice = COALESCE(@LivePrice, t.LivePrice), LastSeenAt = SYSUTCDATETIME()
                  WHEN NOT MATCHED THEN INSERT
                      (ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName, VariationName, LivePrice, MappingStatus, LastSeenAt)
                    VALUES (@shopId, @ExternalItemId, @ExternalVariationId, @SellerSku, LEFT(@ItemName, 500), LEFT(@VariationName, 200),
                            @LivePrice, 'Unmapped', SYSUTCDATETIME());",
                new { shopId, i.ExternalItemId, i.ExternalVariationId, i.SellerSku, ItemName = string.IsNullOrWhiteSpace(i.ItemName) ? i.ExternalItemId : i.ItemName,
                      i.VariationName, i.LivePrice }, tx, cancellationToken: ct));

            return await _db.QuerySingleAsync<PlatformItemLink>(new CommandDefinition(
                @"SELECT ci.Id AS ItemId, ci.Version, ci.MappingStatus, ci.SellerSku, m.Id AS MappingId
                  FROM oms.ChannelItems ci
                  OUTER APPLY (SELECT TOP (1) sm.Id FROM oms.SkuMappings sm
                               WHERE sm.ChannelItemId = ci.Id AND sm.EffectiveTo IS NULL AND sm.Status = 'Active') m
                  WHERE ci.ShopId = @shopId AND ci.ExternalItemId = @ExternalItemId AND ci.ExternalVariationId = @ExternalVariationId",
                new { shopId, i.ExternalItemId, i.ExternalVariationId }, tx, cancellationToken: ct));
        }, ct);

    public Task<ExistingPlatformOrder?> FindPlatformOrderAsync(Guid shopId, string externalOrderId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ExistingPlatformOrder?>(new CommandDefinition(
            @"SELECT Id, OwnerId, Status, Version, PlatformUpdatedAt, ExternalStatus
              FROM oms.ChannelOrders WHERE ShopId = @shopId AND ExternalOrderId = @externalOrderId",
            new { shopId, externalOrderId }, cancellationToken: ct));

    public Task CreatePlatformOrderAsync(NewPlatformOrder o, IReadOnlyList<NewPlatformOrderLine> lines,
        IReadOnlyList<NewChannelOrderHold> holds, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ChannelOrders
                    (Id, OwnerId, ShopId, ChannelId, ExternalOrderId, ExternalOrderNumber, IntakeSource, Status, ExternalStatus,
                     PlatformUpdatedAt, OrderedAt, PaidAt, ShipByDeadline, PaymentMethod, PaymentStatus, CodAmount, Currency,
                     ItemsSubtotal, ShippingFeeBuyer, SellerDiscount, PlatformDiscount, TotalAmount, DeliveryMethod, PlatformCarrierName,
                     RecipientName, RecipientPhone, AddressLine, PostalCode, SubDistrictId, DistrictId, ProvinceId,
                     SubDistrict, District, Province, AddressQuality, IsBuyerDataMasked, BuyerDataPurgeAfter, BuyerNote,
                     ExternalBuyerId, BuyerUsername, SourceInboundMessageId, PlatformDataJson)
                  VALUES
                    (@Id, @OwnerId, @ShopId, @ChannelId, @ExternalOrderId, @ExternalOrderNumber, 'Platform', @Status, @ExternalStatus,
                     @PlatformUpdatedAt, @OrderedAt, @PaidAt, @ShipByDeadline, @PaymentMethod, 'NotRequired', @CodAmount, @Currency,
                     @ItemsSubtotal, @ShippingFeeBuyer, @SellerDiscount, @PlatformDiscount, @TotalAmount, 'PlatformLogistics', @PlatformCarrierName,
                     @RecipientName, @RecipientPhone, @AddressLine, @PostalCode, @SubDistrictId, @DistrictId, @ProvinceId,
                     @SubDistrict, @District, @Province, @AddressQuality, @IsBuyerDataMasked, @BuyerDataPurgeAfter, @BuyerNote,
                     @ExternalBuyerId, @BuyerUsername, @SourceInboundMessageId, @PlatformDataJson);",
                o, tx, cancellationToken: ct));

            foreach (var l in lines)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.ChannelOrderLines
                        (ChannelOrderId, LineNumber, ExternalLineId, ChannelItemId, ExternalItemId, ExternalVariationId, SellerSku,
                         ItemName, Quantity, UnitPrice, LineDiscount, LineTotal, SkuMappingId, IsGift, Status, ExternalPackageId,
                         OriginalPrice, PlatformDiscount)
                      VALUES
                        (@orderId, @LineNumber, LEFT(@ExternalLineId, 100), @ChannelItemId, @ExternalItemId, @ExternalVariationId, @SellerSku,
                         LEFT(@ItemName, 500), @Quantity, @UnitPrice, @LineDiscount, @lineTotal, @SkuMappingId, @IsGift, 'Active', @ExternalPackageId,
                         @OriginalPrice, @PlatformDiscount);",
                    new
                    {
                        orderId = o.Id, l.LineNumber, l.ExternalLineId, l.ChannelItemId, l.ExternalItemId, l.ExternalVariationId, l.SellerSku,
                        ItemName = string.IsNullOrWhiteSpace(l.ItemName) ? l.ExternalItemId : l.ItemName,
                        l.Quantity, l.UnitPrice, l.LineDiscount,
                        lineTotal = Math.Round(l.Quantity * l.UnitPrice - l.LineDiscount, 2, MidpointRounding.AwayFromZero),
                        l.SkuMappingId, l.IsGift, l.ExternalPackageId, l.OriginalPrice, l.PlatformDiscount,
                    }, tx, cancellationToken: ct));

            foreach (var h in holds)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO oms.ChannelOrderHolds (ChannelOrderId, ReasonCode, Detail, Status)
                      VALUES (@orderId, @ReasonCode, LEFT(@Detail, 500), 'Open');",
                    new { orderId = o.Id, h.ReasonCode, h.Detail }, tx, cancellationToken: ct));

            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note)
                  VALUES (@orderId, NULL, @status, 'Platform', @note);",
                new { orderId = o.Id, status = o.Status, note = "Received from platform (" + o.ExternalStatus + ")" }, tx, cancellationToken: ct));
            return 0;
        }, ct);

    public async Task<bool> UpdatePlatformStateAsync(Guid orderId, string externalStatus, DateTime platformUpdatedAt,
        string? carrierName, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelOrders
              SET ExternalStatus = LEFT(@externalStatus, 50), PlatformUpdatedAt = @platformUpdatedAt,
                  PlatformCarrierName = COALESCE(LEFT(@carrierName, 100), PlatformCarrierName),
                  UpdatedAt = SYSUTCDATETIME()
              WHERE Id = @orderId AND (PlatformUpdatedAt IS NULL OR PlatformUpdatedAt <= @platformUpdatedAt)",
            new { orderId, externalStatus, platformUpdatedAt, carrierName }, cancellationToken: ct)) == 1;

    // ---------------- parcels ----------------

    public async Task<LabelJobContext?> GetLabelContextAsync(Guid fulfillmentOrderId, CancellationToken ct = default)
    {
        var ctx = await _db.QuerySingleOrDefaultAsync<LabelJobContext?>(new CommandDefinition(
            @"SELECT fo.Id AS FulfillmentOrderId, fo.FulfillmentNumber, fo.Status AS FulfillmentStatus, co.Id AS ChannelOrderId,
                     co.OwnerId, co.ShopId, co.ExternalOrderId, co.PlatformCarrierName, fo.CodAmount,
                     p.Id AS ParcelId, p.ExternalPackageId, p.TrackingNumber, p.LabelStatus, p.LabelFileId
              FROM oms.FulfillmentOrders fo
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              OUTER APPLY (SELECT TOP (1) * FROM shipping.Parcels x
                           WHERE x.FulfillmentOrderId = fo.Id AND x.Status <> 'Cancelled' ORDER BY x.CreatedAt) p
              WHERE fo.Id = @fulfillmentOrderId",
            new { fulfillmentOrderId }, cancellationToken: ct));
        if (ctx is null) return null;
        var lines = await _db.QueryAsync<(string? PackageId, string? ExternalLineId)>(new CommandDefinition(
            @"SELECT DISTINCT l.ExternalPackageId, l.ExternalLineId
              FROM oms.FulfillmentOrderLines fl
              JOIN oms.ChannelOrderLines l ON l.Id = fl.ChannelOrderLineId
              WHERE fl.FulfillmentOrderId = @fulfillmentOrderId",
            new { fulfillmentOrderId }, cancellationToken: ct));
        foreach (var (pkg, line) in lines)
        {
            if (!string.IsNullOrEmpty(pkg) && !ctx.LinePackageIds.Contains(pkg)) ctx.LinePackageIds.Add(pkg);
            if (!string.IsNullOrEmpty(line) && !ctx.ExternalLineIds.Contains(line)) ctx.ExternalLineIds.Add(line);
        }
        return ctx;
    }

    public Task<Guid> UpsertPlatformParcelAsync(Guid fulfillmentOrderId, string packageId, string? trackingNumber, string? carrierName,
        decimal codAmount, CancellationToken ct = default) =>
        InTransactionAsync(async tx =>
        {
            var existing = await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                @"SELECT TOP (1) Id FROM shipping.Parcels WITH (UPDLOCK, HOLDLOCK)
                  WHERE FulfillmentOrderId = @fulfillmentOrderId AND Status <> 'Cancelled' ORDER BY CreatedAt",
                new { fulfillmentOrderId }, tx, cancellationToken: ct));
            if (existing is { } id)
            {
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE shipping.Parcels
                      SET ExternalPackageId = @packageId, TrackingNumber = COALESCE(@trackingNumber, TrackingNumber),
                          CarrierNameText = COALESCE(LEFT(@carrierName, 100), CarrierNameText),
                          LabelStatus = CASE WHEN LabelStatus = 'Ready' THEN 'Ready' ELSE 'Requested' END,
                          LabelRequestedAt = COALESCE(LabelRequestedAt, SYSUTCDATETIME()),
                          UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
                      WHERE Id = @id",
                    new { id, packageId, trackingNumber, carrierName }, tx, cancellationToken: ct));
                return id;
            }
            var newId = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO shipping.Parcels
                    (Id, ParcelNumber, FulfillmentOrderId, LabelSource, CarrierNameText, TrackingNumber, ExternalPackageId,
                     LabelStatus, LabelRequestedAt, Status, CodAmount)
                  SELECT @newId, LEFT(fo.FulfillmentNumber + '-' + CAST((SELECT COUNT(*) + 1 FROM shipping.Parcels x WHERE x.FulfillmentOrderId = fo.Id) AS VARCHAR(5)), 50),
                         fo.Id, 'Platform', LEFT(@carrierName, 100), @trackingNumber, @packageId,
                         'Requested', SYSUTCDATETIME(), 'Created', @codAmount
                  FROM oms.FulfillmentOrders fo WHERE fo.Id = @fulfillmentOrderId",
                new { newId, fulfillmentOrderId, carrierName, trackingNumber, packageId, codAmount }, tx, cancellationToken: ct));
            return newId;
        }, ct);

    public Task SetParcelLabelAsync(Guid parcelId, Guid fileId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels
              SET LabelFileId = @fileId, LabelStatus = 'Ready',
                  Status = CASE WHEN Status = 'Created' THEN 'LabelReady' ELSE Status END,
                  UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @parcelId",
            new { parcelId, fileId }, cancellationToken: ct));

    public Task SetParcelLabelFailedAsync(Guid parcelId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels SET LabelStatus = 'Failed', UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @parcelId AND LabelStatus <> 'Ready'",
            new { parcelId }, cancellationToken: ct));

    private const string ParcelSelect = @"
        SELECT p.Id, p.ParcelNumber, p.FulfillmentOrderId, fo.FulfillmentNumber, co.ShopId, co.ExternalOrderId,
               p.ExternalPackageId, p.TrackingNumber, p.CarrierNameText, p.LabelStatus, p.LabelSource, p.LabelFileId, p.Status,
               p.HandedOverAt, p.DeliveredAt, ev.Description AS LastEvent, ev.OccurredAt AS LastEventAt
        FROM shipping.Parcels p
        JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
        JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
        OUTER APPLY (SELECT TOP (1) e.Description, e.OccurredAt FROM shipping.ParcelTrackingEvents e
                     WHERE e.ParcelId = p.Id ORDER BY e.OccurredAt DESC) ev";

    public Task<ParcelRow?> GetParcelAsync(Guid parcelId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ParcelRow?>(new CommandDefinition(
            ParcelSelect + " WHERE p.Id = @parcelId", new { parcelId }, cancellationToken: ct));

    public Task<ParcelRow?> GetParcelForOwnerAsync(Guid ownerId, Guid parcelId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<ParcelRow?>(new CommandDefinition(
            ParcelSelect + " WHERE p.Id = @parcelId AND co.OwnerId = @ownerId", new { ownerId, parcelId }, cancellationToken: ct));

    public async Task<IReadOnlyList<ParcelRow>> GetParcelsForOrderAsync(Guid ownerId, Guid channelOrderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ParcelRow>(new CommandDefinition(
            ParcelSelect + " WHERE co.Id = @channelOrderId AND co.OwnerId = @ownerId ORDER BY p.CreatedAt",
            new { ownerId, channelOrderId }, cancellationToken: ct))).AsList();

    public async Task<bool> MarkParcelHandedOverAsync(Guid parcelId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels SET Status = 'HandedOver', HandedOverAt = COALESCE(HandedOverAt, SYSUTCDATETIME()),
                     UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @parcelId AND Status IN ('Created', 'LabelReady')",
            new { parcelId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<ParcelRow>> GetParcelsToTrackAsync(DateTime checkedBefore, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ParcelRow>(new CommandDefinition(
            ParcelSelect.Replace("SELECT p.Id", "SELECT TOP (@top) p.Id") + @"
              JOIN oms.Shops s ON s.Id = co.ShopId AND s.Status = 'Active'
              WHERE p.LabelSource = 'Platform' AND p.Status IN ('LabelReady', 'HandedOver', 'InTransit')
                AND COALESCE(p.UpdatedAt, p.CreatedAt) < @checkedBefore
              ORDER BY COALESCE(p.UpdatedAt, p.CreatedAt)",
            new { checkedBefore, top }, cancellationToken: ct))).AsList();

    public async Task<int> AddTrackingEventsAsync(Guid parcelId, IReadOnlyList<TrackingEventRow> events, CancellationToken ct = default)
    {
        var added = 0;
        foreach (var e in events)
        {
            try
            {
                added += await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO shipping.ParcelTrackingEvents (ParcelId, EventCode, Description, Location, OccurredAt)
                      SELECT @parcelId, LEFT(@EventCode, 50), LEFT(@Description, 500), LEFT(@Location, 200), @OccurredAt
                      WHERE NOT EXISTS (SELECT 1 FROM shipping.ParcelTrackingEvents
                                        WHERE ParcelId = @parcelId AND EventCode = LEFT(@EventCode, 50) AND OccurredAt = @OccurredAt);",
                    new { parcelId, e.EventCode, e.Description, e.Location, e.OccurredAt }, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601) { }
        }
        return added;
    }

    // status: null keeps the current one. Forward moves only (a stale poll never un-delivers).
    public Task SetParcelTrackingAsync(Guid parcelId, string? trackingNumber, string? status, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.Parcels
              SET TrackingNumber = COALESCE(TrackingNumber, @trackingNumber),
                  Status = CASE
                      WHEN @status IS NULL THEN Status
                      WHEN Status IN ('Delivered', 'ReturnedToSender', 'Lost', 'Cancelled') THEN Status
                      ELSE @status END,
                  HandedOverAt = CASE WHEN @status IN ('InTransit', 'Delivered') THEN COALESCE(HandedOverAt, SYSUTCDATETIME()) ELSE HandedOverAt END,
                  DeliveredAt = CASE WHEN @status = 'Delivered' THEN COALESCE(DeliveredAt, SYSUTCDATETIME()) ELSE DeliveredAt END,
                  UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @parcelId",
            new { parcelId, trackingNumber, status }, cancellationToken: ct));
}
