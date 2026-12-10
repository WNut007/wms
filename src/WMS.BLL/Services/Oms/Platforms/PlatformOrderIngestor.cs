using System.Text.Json;
using Microsoft.Extensions.Logging;
using WMS.DAL.Repositories.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms.Platforms;

public enum IngestOutcome { Created, Updated, Unchanged, Skipped, Stale }

public sealed record IngestResult(IngestOutcome Outcome, Guid? OrderId, string? Note);

// Turns a platform order into an oms.ChannelOrder (first time) or moves the
// existing one (later updates). Items unknown to the OMS become ChannelItems;
// an item whose seller SKU is one of the Owner's product codes / SKUs is
// mapped on the spot, any other one holds the order (UnmappedSku) until it is
// mapped on /Oms/Skus. Orders without holds go to WMS straight away.
public sealed class PlatformOrderIngestor
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly IChannelOrderService _orders;
    private readonly IOrderReleaseService _release;
    private readonly ILogger<PlatformOrderIngestor> _logger;

    public PlatformOrderIngestor(IOmsRepositoryFactory repos, IChannelOrderService orders, IOrderReleaseService release,
        ILogger<PlatformOrderIngestor> logger)
    {
        _repos = repos;
        _orders = orders;
        _release = release;
        _logger = logger;
    }

    public async Task<IngestResult> IngestAsync(Guid tenantId, PlatformShopRow shop, PlatformOrder po, long? messageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(po.OrderId)) return new(IngestOutcome.Skipped, null, "no order id");
        var integ = _repos.Integration(tenantId);
        var existing = await integ.FindPlatformOrderAsync(shop.Id, po.OrderId, ct);
        if (existing is null)
        {
            if (po.State != PlatformOrderState.ToShip)
                return new(IngestOutcome.Skipped, null, $"platform status {po.RawStatus}");
            try
            {
                return await CreateAsync(tenantId, shop, po, messageId, ct);
            }
            catch (Exception ex) when (IsDuplicate(ex))
            {
                existing = await integ.FindPlatformOrderAsync(shop.Id, po.OrderId, ct);
                if (existing is null) throw;
            }
        }
        return await UpdateAsync(tenantId, shop, existing, po, ct);
    }

    private static bool IsDuplicate(Exception ex) =>
        ex.GetType().Name == "SqlException" && ex.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);

    private async Task<IngestResult> CreateAsync(Guid tenantId, PlatformShopRow shop, PlatformOrder po, long? messageId, CancellationToken ct)
    {
        var integ = _repos.Integration(tenantId);
        var lines = new List<NewPlatformOrderLine>();
        var unmapped = new List<string>();
        var n = 0;
        foreach (var l in po.Lines.Where(l => l.Quantity > 0))
        {
            var link = await integ.EnsurePlatformItemAsync(shop.Id, new PlatformItemUpsert(
                Cut(l.ItemId, 100)!, Cut(l.VariationId, 100) ?? "", Cut(l.SellerSku, 100), l.ItemName, l.VariationName, l.UnitPrice), ct);
            var mappingId = link.MappingId;
            if (mappingId is null && link.MappingStatus != "Ignored")
                mappingId = await TryAutoMapAsync(tenantId, shop.OwnerId, link, ct);
            if (mappingId is null)
                unmapped.Add(l.SellerSku ?? $"{l.ItemId}/{l.VariationId}");

            lines.Add(new NewPlatformOrderLine(++n, l.ExternalLineId, link.ItemId, Cut(l.ItemId, 100)!, Cut(l.VariationId, 100) ?? "",
                Cut(l.SellerSku, 100), l.VariationName is null ? l.ItemName : $"{l.ItemName} · {l.VariationName}",
                l.Quantity, l.UnitPrice, l.LineDiscount, l.PlatformDiscount, l.OriginalPrice, mappingId, l.IsGift, Cut(l.PackageId, 100)));
        }
        if (lines.Count == 0) return new(IngestOutcome.Skipped, null, "no lines");

        var holds = new List<NewChannelOrderHold>();
        if (unmapped.Count > 0)
            holds.Add(new NewChannelOrderHold("UnmappedSku", "ยังไม่จับคู่ SKU: " + string.Join(", ", unmapped.Distinct().Take(10))));

        var order = new NewPlatformOrder
        {
            OwnerId = shop.OwnerId,
            ShopId = shop.Id,
            ChannelId = shop.ChannelId,
            ExternalOrderId = Cut(po.OrderId, 100)!,
            ExternalOrderNumber = Cut(po.OrderNumber, 100),
            Status = holds.Count > 0 ? S.OnHold : S.Received,
            ExternalStatus = Cut(po.RawStatus, 50) ?? "",
            PlatformUpdatedAt = po.UpdatedAt,
            OrderedAt = po.CreatedAt,
            PaidAt = po.PaidAt,
            ShipByDeadline = po.ShipBy,
            Currency = Cut(po.Currency, 3) ?? "THB",
            ItemsSubtotal = po.ItemsSubtotal,
            ShippingFeeBuyer = po.ShippingFeeBuyer,
            SellerDiscount = po.SellerDiscount,
            PlatformDiscount = po.PlatformDiscount,
            TotalAmount = po.TotalAmount,
            PlatformCarrierName = Cut(po.CarrierName, 100),
            RecipientName = Cut(po.RecipientName, 200),
            RecipientPhone = Cut(po.RecipientPhone, 30),
            AddressLine = Cut(po.AddressLine, 500),
            PostalCode = po.PostalCode is { Length: 5 } pc && pc.All(char.IsDigit) ? pc : null,
            SubDistrict = Cut(po.SubDistrict, 100),
            District = Cut(po.District, 100),
            Province = Cut(po.Province, 100),
            BuyerNote = Cut(po.BuyerNote, 1000),
            ExternalBuyerId = Cut(po.ExternalBuyerId, 100),
            BuyerUsername = Cut(po.BuyerUsername, 100),
            SourceInboundMessageId = messageId,
            PlatformDataJson = JsonSerializer.Serialize(po.Extra.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value)),
        };
        if (po.IsCod && po.TotalAmount > 0)
        {
            order.PaymentMethod = "COD";
            order.CodAmount = po.TotalAmount;
        }
        order.IsBuyerDataMasked = IsMasked(po.RecipientName) || IsMasked(po.RecipientPhone) || IsMasked(po.AddressLine);
        await ResolveAddressAsync(tenantId, order, ct);

        await _repos.Integration(tenantId).CreatePlatformOrderAsync(order, lines, holds, ct);
        _orders.InvalidateCounts(tenantId, shop.OwnerId);

        if (order.Status == S.Received)
        {
            try
            {
                await _release.ReleaseAsync(tenantId, shop.OwnerId, order.Id, null, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The order is in; it stays Received and the user can send it by hand.
                _logger.LogWarning(ex, "Auto-release failed for platform order {OrderId}", order.Id);
            }
        }
        return new(IngestOutcome.Created, order.Id, holds.Count > 0 ? holds[0].Detail : null);
    }

    internal async Task<Guid?> TryAutoMapAsync(Guid tenantId, Guid ownerId, PlatformItemLink link, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(link.SellerSku)) return null;
        var hit = await _repos.Catalog(tenantId).FindOwnerProductAsync(ownerId, link.SellerSku, ct);
        if (hit is null) return null;
        var mapping = new NewSkuMapping("Single", hit.ProductId, hit.BaseUomId, 1m, Array.Empty<NewSkuComponent>(), "AutoSku");
        return await _repos.SkuMappings(tenantId).SaveMappingAsync(ownerId, link.ItemId, link.Version, mapping, null, ct);
    }

    private async Task<IngestResult> UpdateAsync(Guid tenantId, PlatformShopRow shop, ExistingPlatformOrder existing, PlatformOrder po, CancellationToken ct)
    {
        var integ = _repos.Integration(tenantId);
        if (!await integ.UpdatePlatformStateAsync(existing.Id, po.RawStatus, po.UpdatedAt, po.CarrierName, ct))
            return new(IngestOutcome.Stale, existing.Id, "older than what we have");

        var orders = _repos.Orders(tenantId);
        var from = existing.Status;
        string? to = null;
        string? note = null;
        switch (po.State)
        {
            case PlatformOrderState.Cancelled:
                to = ChannelOrderStateMachine.CanCancelDirectly(from) ? S.Cancelled
                    : ChannelOrderStateMachine.CanMove(from, S.CancelRequested) ? S.CancelRequested : null;
                note = "ยกเลิกบนแพลตฟอร์ม" + (po.CancelReason is null ? "" : ": " + po.CancelReason);
                break;
            case PlatformOrderState.CancelRequested:
                to = ChannelOrderStateMachine.CanMove(from, S.CancelRequested) ? S.CancelRequested : null;
                note = "ผู้ซื้อขอยกเลิก" + (po.CancelReason is null ? "" : ": " + po.CancelReason);
                break;
            case PlatformOrderState.Delivered when from == S.Shipped:
                to = S.Delivered;
                note = "ส่งถึงผู้ซื้อแล้ว";
                break;
        }
        if (to is null || to == from) return new(IngestOutcome.Unchanged, existing.Id, null);

        // The ordering guard above bumped nothing on the order's Version (state columns only).
        if (!await orders.ChangeStatusAsync(existing.OwnerId, existing.Id, from, to, existing.Version, "Platform", note, null, ct))
            return new(IngestOutcome.Unchanged, existing.Id, "order moved meanwhile");
        if (to is S.Cancelled or S.CancelRequested)
        {
            await orders.SetCancelInfoAsync(existing.OwnerId, existing.Id, Cut(po.CancelReason, 500) ?? "Cancelled on platform", "platform", ct);
            if (to == S.Cancelled)
                await orders.CloseOpenHoldsAsync(existing.OwnerId, existing.Id, "Dismissed", "Cancelled", null, ct);
        }
        _orders.InvalidateCounts(tenantId, existing.OwnerId);
        return new(IngestOutcome.Updated, existing.Id, $"{from} → {to}");
    }

    // Structured when the postal code + sub-district name land on one geo row.
    private async Task ResolveAddressAsync(Guid tenantId, NewPlatformOrder o, CancellationToken ct)
    {
        if (o.IsBuyerDataMasked) { o.AddressQuality = "Masked"; return; }
        o.AddressQuality = "Raw";
        if (o.PostalCode is null) return;
        var matches = await _repos.Geo(tenantId).FindByPostalCodeAsync(o.PostalCode, ct);
        if (matches.Count == 0) return;
        var sub = Normalise(o.SubDistrict);
        var hit = sub is null ? null : matches.FirstOrDefault(m => Normalise(m.SubDistrictTh) == sub || Normalise(m.SubDistrictEn) == sub);
        if (hit is null && matches.Count == 1) hit = matches[0];
        if (hit is null) { o.AddressQuality = "Parsed"; return; }
        o.SubDistrictId = hit.SubDistrictId;
        o.DistrictId = hit.DistrictId;
        o.ProvinceId = hit.ProvinceId;
        o.SubDistrict ??= hit.SubDistrictTh;
        o.District ??= hit.DistrictTh;
        o.Province ??= hit.ProvinceTh;
        o.AddressQuality = "Structured";
    }

    private static readonly string[] AreaPrefixes = { "ตำบล", "แขวง", "ต.", "Tambon", "Khwaeng" };

    internal static string? Normalise(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        foreach (var p in AreaPrefixes)
            if (t.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { t = t[p.Length..].Trim(); break; }
        return t.Replace(" ", "").ToLowerInvariant();
    }

    private static bool IsMasked(string? s) => s is not null && s.Contains('*');

    private static string? Cut(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();
}
