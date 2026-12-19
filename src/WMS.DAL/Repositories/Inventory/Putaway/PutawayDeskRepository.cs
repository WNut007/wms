using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Inventory.Putaway;

// /Inventory/Putaway (desktop, real). The waiting queue itself is MobileScanRepository.PutQueueAsync (stock in Receiving /
// Staging zones), shared with the scan app so both screens show the same work. This repository adds what the desk view needs:
//   TopSuggestAsync  best storage bin per SKU for a whole page in one round trip (same rule as MobileScanRepository.SuggestAsync)
//   ReceiptsAsync    which receipt (GR no.) brought each stock row in: IX_StockMovements_Stock (StockId, PerformedAt) -> ReceivingLines PK
//   DoneAsync        putaways since a time: IX_StockMovements_PerformedAt, then Stock / Locations PK seeks
// No schema change; no new index needed (the queue is the small set of rows in receiving zones).
public sealed class PaTop
{
    public Guid ProductId { get; set; } public Guid LocationId { get; set; } public string Code { get; set; } = ""; public string? ZoneName { get; set; }
    public int SameSku { get; set; } public int Items { get; set; } public bool Empty { get; set; }
}

public sealed class PaDone
{
    public Guid Id { get; set; } public DateTime At { get; set; } public string Sku { get; set; } = ""; public string Name { get; set; } = ""; public string Uom { get; set; } = "";
    public string Owner { get; set; } = ""; public decimal Qty { get; set; } public string? Lpn { get; set; } public string? Lot { get; set; } public DateTime? Exp { get; set; }
    public string? From { get; set; } public string? To { get; set; } public string? By { get; set; } public string? Notes { get; set; }
}

public interface IPutawayDeskRepository
{
    Task<IReadOnlyList<PaTop>> TopSuggestAsync(Guid warehouseId, IReadOnlyCollection<Guid> productIds, bool lpn, CancellationToken ct = default);
    Task<Dictionary<Guid, string>> ReceiptsAsync(IReadOnlyCollection<Guid> stockIds, CancellationToken ct = default);
    Task<IReadOnlyList<PaDone>> DoneAsync(Guid warehouseId, DateTime sinceUtc, CancellationToken ct = default);
}

public interface IPutawayDeskRepositoryFactory { IPutawayDeskRepository For(Guid tenantId); }

public sealed class PutawayDeskRepositoryFactory : IPutawayDeskRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public PutawayDeskRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IPutawayDeskRepository For(Guid tenantId) => new PutawayDeskRepository(_cf.CreateConnection(tenantId));
}

internal sealed class PutawayDeskRepository : IPutawayDeskRepository
{
    private readonly IDbConnection _c;
    public PutawayDeskRepository(IDbConnection c) => _c = c;

    public async Task<IReadOnlyList<PaTop>> TopSuggestAsync(Guid warehouseId, IReadOnlyCollection<Guid> productIds, bool lpn, CancellationToken ct = default)
    {
        if (productIds.Count == 0) return Array.Empty<PaTop>();
        return (await _c.QueryAsync<PaTop>(new CommandDefinition(@"
SELECT p.Id ProductId, t.LocationId, t.Code, t.ZoneName, t.SameSku, t.Items, t.Empty
FROM master.Products p
CROSS APPLY (
  SELECT TOP 1 l.Id LocationId, l.Code, z.Name ZoneName, ISNULL(x.Same, 0) SameSku, ISNULL(x.Items, 0) Items, CAST(CASE WHEN ISNULL(x.Items, 0) = 0 THEN 1 ELSE 0 END AS bit) Empty
  FROM master.Locations l JOIN master.Zones z ON z.Id = l.ZoneId
  OUTER APPLY (SELECT COUNT(*) Items, COUNT(DISTINCT s.PalletId) Lpns,
                      (SELECT COUNT(*) FROM inventory.Stock s2 WHERE s2.LocationId = l.Id AND s2.ProductId = p.Id AND s2.QuantityOnHand > 0) Same
               FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) x
  WHERE l.WarehouseId = @wh AND l.IsActive = 1 AND l.Status = 'Active' AND z.Type = 'Storage'
    AND (ISNULL(x.Items, 0) = 0 OR ISNULL(x.Same, 0) > 0 OR l.AllowMultipleItems = 1)
    AND (@lpn = 0 OR l.MaxLpnCount IS NULL OR ISNULL(x.Lpns, 0) < l.MaxLpnCount)
  ORDER BY CASE WHEN ISNULL(x.Same, 0) > 0 THEN 0 WHEN ISNULL(x.Items, 0) = 0 THEN 1 ELSE 2 END, l.IsPickface, ISNULL(l.BinRank, 999), l.Code
) t
WHERE p.Id IN @pids;", new { wh = warehouseId, pids = productIds, lpn }, cancellationToken: ct))).AsList();
    }

    public async Task<Dictionary<Guid, string>> ReceiptsAsync(IReadOnlyCollection<Guid> stockIds, CancellationToken ct = default)
    {
        if (stockIds.Count == 0) return new();
        var rows = await _c.QueryAsync<(Guid StockId, string No)>(new CommandDefinition(@"
SELECT x.StockId, x.No FROM (
  SELECT m.StockId, h.ReceivingNumber No, ROW_NUMBER() OVER (PARTITION BY m.StockId ORDER BY m.PerformedAt DESC) rn
  FROM inventory.StockMovements m
  JOIN inbound.ReceivingLines rl ON rl.Id = m.ReferenceId JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId
  WHERE m.StockId IN @ids AND m.ReferenceType = 'ReceivingLine') x
WHERE x.rn = 1;", new { ids = stockIds }, cancellationToken: ct));
        return rows.ToDictionary(r => r.StockId, r => r.No);
    }

    // LPN putaway = Move rows with ReferenceType 'Putaway' (one per stock row on the LPN); loose = PutawayService (MovementType
    // 'Putaway', the +qty row) or the desk/scan move (Move + 'Putaway'). Only the arriving (+) side is read.
    public async Task<IReadOnlyList<PaDone>> DoneAsync(Guid warehouseId, DateTime sinceUtc, CancellationToken ct = default) =>
        (await _c.QueryAsync<PaDone>(new CommandDefinition(@"
SELECT m.Id, m.PerformedAt At, p.Code Sku, p.Name, u.Code Uom, o.Code Owner, m.QuantityDelta Qty, pl.PalletNumber Lpn, lt.LotNumber Lot,
       CAST(lt.ExpiryDate AS datetime2) Exp, fl.Code [From], tl.Code [To], COALESCE(us.FullName, us.Email) [By], m.Notes
FROM inventory.StockMovements m
JOIN inventory.Stock s ON s.Id = m.StockId
JOIN master.Locations tl ON tl.Id = COALESCE(m.ToLocationId, s.LocationId)
LEFT JOIN master.Locations fl ON fl.Id = m.FromLocationId
JOIN master.Products p ON p.Id = s.ProductId JOIN master.UnitsOfMeasure u ON u.Id = s.UomId JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
LEFT JOIN security.Users us ON us.Id = m.PerformedBy
WHERE m.PerformedAt >= @since AND m.QuantityDelta > 0 AND (m.MovementType = 'Putaway' OR m.ReferenceType = 'Putaway') AND tl.WarehouseId = @wh
ORDER BY m.PerformedAt DESC;", new { wh = warehouseId, since = sinceUtc }, cancellationToken: ct))).AsList();
}
