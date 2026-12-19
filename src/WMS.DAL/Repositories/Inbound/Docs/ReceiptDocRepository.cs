using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Inventory.TransferDocs;

namespace WMS.DAL.Repositories.Inbound.Docs;

// Receive document screen (list -> pane). Draft save / discard live here; posting goes through
// IReceivingHeaderService.PostReceivingAsync (stock + movement log + PO bumps) and then
// StampAfterPostAsync records what the receiver typed (mode, entry unit, lot dates).
// All quantities passed to the service are BASE units.
public interface IReceiptDocRepository
{
    Task<PagedResult<ReceiptListRow>> GetPagedAsync(ReceiptFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(ReceiptFilter filter, CancellationToken ct = default);
    Task<ReceiptEdit?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<OpenPoRow>> OpenPosAsync(Guid? ownerId, Guid? warehouseId, string? search, int take, CancellationToken ct = default);
    Task<OpenPoRow?> GetOpenPoAsync(Guid poId, CancellationToken ct = default);
    Task<IReadOnlyList<PoReceiveLine>> PoLinesAsync(Guid poId, CancellationToken ct = default);
    Task<IReadOnlyList<InboundLocationItem>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct = default);
    Task<string> NextNumberAsync(CancellationToken ct = default);
    // Validates + converts entry qty to base (fills UomId / ReceivedQuantity / OwnerId).
    // InvalidOperationException carries a Thai message.
    Task NormalizeAsync(ReceiptEdit doc, CancellationToken ct = default);
    Task<Guid> SaveDraftAsync(ReceiptEdit doc, Guid userId, CancellationToken ct = default);
    Task DeleteDraftAsync(Guid id, CancellationToken ct = default);
    // After IReceivingHeaderService.PostReceivingAsync (same transaction): screen extras, ASN links + ASN status, PO statuses.
    Task AfterPostAsync(Guid headerId, ReceiptEdit doc, Guid userId, CancellationToken ct = default);
    // After CancelReceivingAsync (same transaction): ASN received quantities + status, PO statuses of every linked PO.
    Task AfterCancelAsync(Guid headerId, Guid userId, CancellationToken ct = default);
    // Link-later: lines of a posted blind receipt -> PO lines (split a line when only part of it is linked).
    Task<int> LinkAsync(Guid headerId, LinkBody body, Guid userId, CancellationToken ct = default);
    Task<int> UnlinkAsync(Guid headerId, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<UnlinkedReceiptRow>> UnlinkedForPoAsync(Guid poId, CancellationToken ct = default);
}

public interface IReceiptDocRepositoryFactory
{
    IReceiptDocRepository For(Guid tenantId);
}

public sealed class ReceiptDocRepositoryFactory : IReceiptDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public ReceiptDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IReceiptDocRepository For(Guid tenantId) => new ReceiptDocRepository(_cf.CreateConnection(tenantId));
}

// Index use: list ordered by IX_ReceivingHeaders_Status (Status, ReceivedAt DESC) / Warehouse;
// receipts per PO -> IX_ReceivingHeaders_PurchaseOrder; lines per receipt ->
// UX_ReceivingLines_Header_LineNumber; open PO picker -> IX_PurchaseOrders_Owner_Status +
// IX_PurchaseOrderLines_Open (filtered on open lines, INCLUDE Expected/Received).
internal sealed class ReceiptDocRepository : IReceiptDocRepository
{
    public static readonly string[] Modes = { "PO", "Blind", "ASN" };
    private readonly IDbConnection _db;
    public ReceiptDocRepository(IDbConnection db) => _db = db;

    private const string ListWhere = @"
        WHERE (@status IS NULL OR h.Status = @status)
          AND (@mode IS NULL OR h.Mode = @mode)
          AND (@ownerId IS NULL OR h.OwnerId = @ownerId)
          AND (@warehouseId IS NULL OR h.WarehouseId = @warehouseId)
          AND (@search IS NULL OR h.ReceivingNumber LIKE @likeA OR po.PoNumber LIKE @likeA OR h.VehicleRef LIKE @like
               OR h.Id IN (SELECT Id FROM #hit))";

    // Line-level search matches collected first (see SoDocRepository): an OR of correlated EXISTS made SQL walk
    // every document's lines (30k POs: 1.3 s per search).
    private const string HitSql = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT rl.ReceivingHeaderId FROM master.Products p JOIN inbound.ReceivingLines rl ON rl.ProductId = p.Id WHERE p.Code LIKE @likeA
UNION SELECT rl.ReceivingHeaderId FROM inbound.ReceivingLines rl WHERE rl.LotNumber = @searchA OR rl.PalletNumber = @searchA
UNION SELECT rl.ReceivingHeaderId FROM inbound.PurchaseOrders lpo JOIN inbound.PurchaseOrderLines pl ON pl.PurchaseOrderId = lpo.Id
      JOIN inbound.ReceivingLines rl ON rl.PurchaseOrderLineId = pl.Id WHERE lpo.PoNumber LIKE @likeA OR lpo.ExternalRef LIKE @like
UNION SELECT h.Id FROM inbound.Asns a JOIN inbound.ReceivingHeaders h ON h.AsnId = a.Id WHERE a.AsnNumber LIKE @likeA OR a.SupplierRef LIKE @like;";

    private static string Pre(object args) => args.GetType().GetProperty("search")!.GetValue(args) is null ? "" : HitSql;


    private static object ListArgs(ReceiptFilter f, int skip = 0, int take = 50)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return new
        {
            status = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, 20),
            mode = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Mode) ? null : f.Mode, 20),
            ownerId = f.OwnerId, warehouseId = f.WarehouseId, search, like = $"%{search}%", searchA = SqlParam.Ansi(search, 100), likeA = SqlParam.Ansi(search is null ? null : $"%{search}%", 200), skip, take,
        };
    }

    public async Task<PagedResult<ReceiptListRow>> GetPagedAsync(ReceiptFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = ListArgs(f, (page - 1) * size, size);
        var where = CatchAll.Prune(ListWhere, args); // only the filters in use reach SQL
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"{Pre(args)}
            SELECT COUNT(*) FROM inbound.ReceivingHeaders h LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId {where};
            SELECT h.Id, h.ReceivingNumber, h.Status, h.Mode, COALESCE(po.PoNumber, pp.FirstPo) AS PoNumber, ISNULL(pp.PoCount, 0) AS PoCount,
                   asn.AsnNumber, ISNULL(a.Unlinked, 0) AS UnlinkedLines,
                   o.Code AS OwnerCode, w.Code AS WarehouseCode, h.ReceivedAt,
                   COALESCE(u.FullName, u.Email) AS ReceivedByName, ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.Total, 0) AS TotalBase
            FROM inbound.ReceivingHeaders h
            LEFT JOIN inbound.Asns asn ON asn.Id = h.AsnId
            OUTER APPLY (SELECT MIN(lpo.PoNumber) AS FirstPo, COUNT(DISTINCT lpo.Id) AS PoCount
                         FROM inbound.ReceivingLines rl JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
                         JOIN inbound.PurchaseOrders lpo ON lpo.Id = pl.PurchaseOrderId WHERE rl.ReceivingHeaderId = h.Id) pp
            JOIN master.Warehouses w ON w.Id = h.WarehouseId
            LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId
            LEFT JOIN master.Owners o ON o.Id = COALESCE(h.OwnerId, po.OwnerId)
            LEFT JOIN security.Users u ON u.Id = h.CreatedBy
            OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(rl.ReceivedQuantity) AS Total,
                                SUM(CASE WHEN rl.PurchaseOrderLineId IS NULL THEN 1 ELSE 0 END) AS Unlinked
                         FROM inbound.ReceivingLines rl WHERE rl.ReceivingHeaderId = h.Id) a
            {where}
            ORDER BY h.ReceivedAt DESC, h.ReceivingNumber DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<ReceiptListRow>()).AsList();
        return new PagedResult<ReceiptListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size,
            TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(ReceiptFilter f, CancellationToken ct = default)
    {
        var where = CatchAll.Prune(ListWhere.Replace("(@status IS NULL OR h.Status = @status)", "1 = 1"), ListArgs(f));
        var rows = await _db.QueryAsync<InboundStatusCount>(new CommandDefinition(
            $"{Pre(ListArgs(f))} SELECT h.Status, COUNT(*) AS Count FROM inbound.ReceivingHeaders h LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId {where} GROUP BY h.Status",
            ListArgs(f), cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<ReceiptEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT h.Id, h.ReceivingNumber, h.Status, h.Mode, h.PurchaseOrderId, po.PoNumber, COALESCE(h.OwnerId, po.OwnerId) AS OwnerId,
                   h.WarehouseId, h.ReceivedAt, h.BlindReason, h.VehicleRef, h.Notes, h.CreatedAt, h.CancelReason,
                   COALESCE(u.FullName, u.Email) AS CreatedByName, COALESCE(sp.Code, asp.Code) AS SupplierCode, COALESCE(sp.Name, asp.Name) AS SupplierName,
                   COALESCE(po.ExternalRef, asn.SupplierRef) AS ExternalRef, h.AsnId, asn.AsnNumber,
                   (SELECT TOP 1 rl.LocationId FROM inbound.ReceivingLines rl WHERE rl.ReceivingHeaderId = h.Id ORDER BY rl.LineNumber) AS DefaultLocationId
            FROM inbound.ReceivingHeaders h
            LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId
            LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId
            LEFT JOIN inbound.Asns asn ON asn.Id = h.AsnId
            LEFT JOIN master.Owners asp ON asp.Id = asn.SupplierId
            LEFT JOIN security.Users u ON u.Id = h.CreatedBy
            WHERE h.Id = @id;
            SELECT rl.Id, COALESCE(rl.LineKey, rl.Id) AS LineKey, rl.LineNumber, rl.PurchaseOrderLineId, pl.LineNumber AS PoLineNumber, rl.ProductId, p.Code AS ProductCode,
                   p.Name AS ProductName, p.TrackingMethod, rl.UomId, bu.Code AS BaseUomCode, rl.EntryUomId, eu.Code AS EntryUomCode,
                   rl.EntryQuantity, rl.ReceivedQuantity, rl.LocationId, l.Code AS LocationCode, rl.LotNumber, rl.ManufactureDate,
                   COALESCE(rl.ExpiryDate, lot.ExpiryDate) AS ExpiryDate, rl.PalletNumber, rl.LotAttrs,
                   pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS ReceivedBefore, lpo.PoNumber, lpo.Id AS PurchaseOrderId, rl.LinkedAt,
                   rl.AsnLineId, al.Quantity AS AsnQuantity,
                   rl.KitProductId, kp.Code AS KitCode, kp.Name AS KitName, rl.KitGroupNo, rl.KitQuantity, rl.QtyPerKit
            FROM inbound.ReceivingLines rl
            LEFT JOIN master.Products kp ON kp.Id = rl.KitProductId
            JOIN master.Products p ON p.Id = rl.ProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = rl.UomId
            JOIN master.Locations l ON l.Id = rl.LocationId
            LEFT JOIN master.UnitsOfMeasure eu ON eu.Id = rl.EntryUomId
            LEFT JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
            LEFT JOIN inbound.PurchaseOrders lpo ON lpo.Id = pl.PurchaseOrderId
            LEFT JOIN inbound.AsnLines al ON al.Id = rl.AsnLineId
            LEFT JOIN inventory.Lots lot ON lot.Id = rl.LotId
            WHERE rl.ReceivingHeaderId = @id ORDER BY rl.LineNumber;", new { id }, cancellationToken: ct));
        var doc = await multi.ReadSingleOrDefaultAsync<ReceiptEdit>();
        if (doc is null) return null;
        doc.Lines = (await multi.ReadAsync<ReceiptLine>()).AsList();
        return doc;
    }

    private const string OpenPoSelect = @"
        SELECT TOP (@take) po.Id, po.PoNumber, po.Status, po.OwnerId, o.Code AS OwnerCode, sp.Code AS SupplierCode, sp.Name AS SupplierName,
               po.ExternalRef, po.ExpectedDate, po.WarehouseId, w.Code AS WarehouseCode, po.OverReceivePct,
               ISNULL(a.OpenLines, 0) AS OpenLines, ISNULL(a.Ordered, 0) AS OrderedBase, ISNULL(a.Received, 0) AS ReceivedBase
        FROM inbound.PurchaseOrders po
        JOIN master.Warehouses w ON w.Id = po.WarehouseId
        LEFT JOIN master.Owners o ON o.Id = po.OwnerId
        LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId
        OUTER APPLY (SELECT SUM(CASE WHEN l.Status IN ('Open','PartiallyReceived') THEN 1 ELSE 0 END) AS OpenLines,
                            SUM(l.ExpectedQuantity) AS Ordered, SUM(l.ReceivedQuantity) AS Received
                     FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id AND l.Status <> 'Cancelled') a";

    public async Task<IReadOnlyList<OpenPoRow>> OpenPosAsync(Guid? ownerId, Guid? warehouseId, string? search, int take, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = await _db.QueryAsync<OpenPoRow>(new CommandDefinition(OpenPoSelect + @"
            WHERE po.Status IN ('Open','Receiving')
              AND (@ownerId IS NULL OR po.OwnerId = @ownerId)
              AND (@warehouseId IS NULL OR po.WarehouseId = @warehouseId)
              AND (@s IS NULL OR po.PoNumber = @s OR po.ExternalRef = @s OR po.PoNumber LIKE @like OR po.ExternalRef LIKE @like
                   OR sp.Code LIKE @like OR sp.Name LIKE @like
                   OR EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines l JOIN master.Products p ON p.Id = l.ProductId
                              WHERE l.PurchaseOrderId = po.Id AND p.Code LIKE @like))
            ORDER BY CASE WHEN po.PoNumber = @s OR po.ExternalRef = @s THEN 0 ELSE 1 END, po.ExpectedDate, po.PoNumber",
            new { take = Math.Clamp(take, 1, 200), ownerId, warehouseId, s, like = $"%{s}%" }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<OpenPoRow?> GetOpenPoAsync(Guid poId, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<OpenPoRow>(new CommandDefinition(OpenPoSelect + " WHERE po.Id = @poId",
            new { take = 1, poId }, cancellationToken: ct));

    public async Task<IReadOnlyList<PoReceiveLine>> PoLinesAsync(Guid poId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<PoReceiveLine>(new CommandDefinition(@"
            SELECT l.Id AS PurchaseOrderLineId, l.LineNumber, l.ProductId, p.Code AS ProductCode, p.Name AS ProductName, p.TrackingMethod,
                   l.UomId, bu.Code AS BaseUomCode, l.OrderUomId, l.ExpectedQuantity AS Ordered, l.ReceivedQuantity AS Received,
                   l.Status, l.ExpectedLot, l.ExpectedExpiry,
                   l.KitProductId, kp.Code AS KitCode, kp.Name AS KitName, l.KitGroupNo, l.KitQuantity, l.QtyPerKit
            FROM inbound.PurchaseOrderLines l
            JOIN master.Products p ON p.Id = l.ProductId
            LEFT JOIN master.Products kp ON kp.Id = l.KitProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = l.UomId
            WHERE l.PurchaseOrderId = @poId AND l.Status <> 'Cancelled'
            ORDER BY l.LineNumber", new { poId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<InboundLocationItem>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<InboundLocationItem>(new CommandDefinition(@"
            SELECT l.Id, l.Code, z.Type AS ZoneType
            FROM master.Locations l LEFT JOIN master.Zones z ON z.Id = l.ZoneId
            WHERE l.WarehouseId = @warehouseId AND l.IsActive = 1 AND l.Status = 'Active'
              AND ISNULL(z.Type, '') NOT IN ('Transit')
            ORDER BY CASE z.Type WHEN 'Receiving' THEN 0 WHEN 'Staging' THEN 1 ELSE 2 END, l.Code",
            new { warehouseId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct = default)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return Array.Empty<ProductUnit>();
        var rows = await _db.QueryAsync<ProductUnit>(new CommandDefinition(@"
            SELECT p.Id AS ProductId, lv.UomId, u.Code, lv.QtyPerBase, lv.LevelNo, lv.LevelType, lv.UseReceive, lv.UsePick
            FROM master.Products p
            JOIN master.PackKeyLevels lv ON lv.PackKeyId = p.PackKeyId AND lv.IsActive = 1
            JOIN master.UnitsOfMeasure u ON u.Id = lv.UomId
            WHERE p.Id IN @ids ORDER BY p.Id, lv.LevelNo", new { ids }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<string> NextNumberAsync(CancellationToken ct = default)
    {
        var prefix = $"GR-{DateTime.UtcNow:yyyyMMdd}-";
        var max = await _db.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT MAX(TRY_CAST(SUBSTRING(ReceivingNumber, LEN(@p) + 1, 10) AS INT)) FROM inbound.ReceivingHeaders WITH (UPDLOCK, HOLDLOCK) WHERE ReceivingNumber LIKE @like",
            new { p = prefix, like = prefix + "%" }, cancellationToken: ct)) ?? 0;
        return $"{prefix}{max + 1:0000}";
    }

    public async Task NormalizeAsync(ReceiptEdit d, CancellationToken ct = default)
    {
        if (!Modes.Contains(d.Mode)) throw new InvalidOperationException("แบบการรับไม่ถูกต้อง");
        d.Lines = d.Lines.Where(l => (l.EntryQuantity ?? 0) != 0).ToList();
        if (d.Lines.Count == 0) throw new InvalidOperationException("ใส่จำนวนรับอย่างน้อย 1 รายการ");

        OpenPoRow? po = null;
        Dictionary<Guid, PoLineInfo> poLines = new();
        Dictionary<Guid, AsnLineInfo> asnLines = new();
        if (d.Mode == "PO")
        {
            d.AsnId = null;
            if (d.PurchaseOrderId is not { } poId) throw new InvalidOperationException("เลือก PO ที่จะรับ");
            po = await GetOpenPoAsync(poId, ct) ?? throw new InvalidOperationException("ไม่พบ PO");
            if (po.Status is not ("Open" or "Receiving")) throw new InvalidOperationException($"PO {po.PoNumber} ไม่ได้อยู่ในสถานะรอรับ");
            d.OwnerId = po.OwnerId;
            d.WarehouseId = po.WarehouseId;
            d.BlindReason = null;
            foreach (var l in d.Lines)
                if (l.PurchaseOrderLineId is null) throw new InvalidOperationException("ทุกรายการต้องอยู่ใน PO นี้");
        }
        else if (d.Mode == "ASN")
        {
            d.BlindReason = null;
            if (d.AsnId is not { } asnId) throw new InvalidOperationException("เลือก ASN ที่จะรับ");
            var asn = await _db.QuerySingleOrDefaultAsync<(string AsnNumber, string Status, Guid OwnerId, Guid WarehouseId)>(new CommandDefinition(
                "SELECT AsnNumber, Status, OwnerId, WarehouseId FROM inbound.Asns WHERE Id = @asnId", new { asnId }, cancellationToken: ct));
            if (asn.AsnNumber is null) throw new InvalidOperationException("ไม่พบ ASN");
            if (asn.Status is not ("Expected" or "Receiving")) throw new InvalidOperationException($"ASN {asn.AsnNumber} ไม่ได้อยู่ในสถานะรอรับ");
            d.OwnerId = asn.OwnerId;
            d.WarehouseId = asn.WarehouseId;
            asnLines = (await _db.QueryAsync<AsnLineInfo>(new CommandDefinition(
                "SELECT Id, PurchaseOrderLineId, ProductId, LpnNumber, KitGroupNo FROM inbound.AsnLines WHERE AsnId = @asnId", new { asnId }, cancellationToken: ct)))
                .ToDictionary(x => x.Id);
            foreach (var l in d.Lines)
            {
                if (l.AsnLineId is not { } al || !asnLines.TryGetValue(al, out var ai)) throw new InvalidOperationException("ทุกรายการต้องอยู่ใน ASN นี้");
                l.PurchaseOrderLineId = ai.PurchaseOrderLineId;
            }
            var poIds = (await PoLineInfosAsync(d.Lines.Select(l => l.PurchaseOrderLineId!.Value), ct)).Select(x => x.PurchaseOrderId).Distinct().ToList();
            d.PurchaseOrderId = poIds.Count == 1 ? poIds[0] : null;
        }
        else
        {
            d.PurchaseOrderId = null;
            d.AsnId = null;
            if (string.IsNullOrWhiteSpace(d.BlindReason)) throw new InvalidOperationException("ใส่เหตุผลที่รับโดยไม่มี PO");
            if (d.OwnerId is null || d.OwnerId == Guid.Empty) throw new InvalidOperationException("เลือกเจ้าของสินค้า (Storer)");
        }
        if (d.WarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังที่รับ");
        if (d.Mode != "Blind")
            poLines = (await PoLineInfosAsync(d.Lines.Select(l => l.PurchaseOrderLineId!.Value), ct)).ToDictionary(x => x.Id);

        var products = (await _db.QueryAsync<(Guid Id, Guid? OwnerId, Guid BaseUomId, string Code, string TrackingMethod)>(new CommandDefinition(
            "SELECT Id, OwnerId, BaseUomId, Code, TrackingMethod FROM master.Products WHERE Id IN @ids",
            new { ids = d.Lines.Select(l => l.ProductId).Distinct().ToArray() }, cancellationToken: ct))).ToDictionary(x => x.Id);
        var units = (await GetUnitsAsync(d.Lines.Select(l => l.ProductId), ct)).ToLookup(u => u.ProductId);
        var locs = (await GetLocationsAsync(d.WarehouseId, ct)).Select(l => l.Id).ToHashSet();

        var n = 0;
        foreach (var l in d.Lines)
        {
            n++;
            if (!products.TryGetValue(l.ProductId, out var p)) throw new InvalidOperationException($"รายการ {n}: ไม่พบสินค้า");
            if (p.OwnerId != d.OwnerId) throw new InvalidOperationException($"รายการ {n} ({p.Code}): สินค้าเป็นของเจ้าของอื่น");
            l.ProductCode = p.Code;
            l.TrackingMethod = p.TrackingMethod;
            var q = l.EntryQuantity ?? 0m;
            if (q <= 0) throw new InvalidOperationException($"รายการ {n} ({p.Code}): ใส่จำนวนมากกว่า 0");
            var uom = l.EntryUomId ?? p.BaseUomId;
            var unit = units[l.ProductId].FirstOrDefault(u => u.UomId == uom);
            var factor = unit?.QtyPerBase ?? (uom == p.BaseUomId ? 1m : 0m);
            if (factor <= 0) throw new InvalidOperationException($"รายการ {n} ({p.Code}): หน่วยนี้ไม่อยู่ใน Pack Key ของสินค้า");
            l.EntryUomId = uom;
            l.UomId = p.BaseUomId;
            l.ReceivedQuantity = Math.Round(q * factor, 4);
            l.LineNumber = n;
            if (l.LocationId is null || !locs.Contains(l.LocationId.Value))
                throw new InvalidOperationException($"รายการ {n} ({p.Code}): เลือกตำแหน่งรับเข้าในคลังนี้");
            if (l.ManufactureDate is { } md && l.ExpiryDate is { } ed && ed.Date < md.Date)
                throw new InvalidOperationException($"รายการ {n} ({p.Code}): วันหมดอายุต้องไม่ก่อนวันผลิต");
            if (d.Mode != "Blind")
            {
                if (l.PurchaseOrderLineId is not { } pl || !poLines.TryGetValue(pl, out var pol) || (po is not null && pol.PurchaseOrderId != po.Id))
                    throw new InvalidOperationException($"รายการ {n} ({p.Code}): ไม่อยู่ใน PO นี้");
                if (pol.ProductId != l.ProductId) throw new InvalidOperationException($"รายการ {n}: สินค้าไม่ตรงกับบรรทัด PO");
                if (pol.PoStatus is not ("Open" or "Receiving")) throw new InvalidOperationException($"รายการ {n} ({p.Code}): {pol.PoNumber} ไม่ได้อยู่ในสถานะรอรับ");
                if (d.Mode == "ASN" && asnLines[l.AsnLineId!.Value].ProductId != l.ProductId) throw new InvalidOperationException($"รายการ {n}: สินค้าไม่ตรงกับ ASN");
            }
            else { l.PurchaseOrderLineId = null; l.AsnLineId = null; }
            // kit component: PO / ASN lines take the kit from the PO line (group = PO group, or the ASN's group);
            // blind lines keep what the screen exploded (checked below)
            if (d.Mode != "Blind")
            {
                var pol = poLines[l.PurchaseOrderLineId!.Value];
                l.KitProductId = pol.KitProductId; l.QtyPerKit = pol.QtyPerKit;
                l.KitGroupNo = pol.KitProductId is null ? null : d.Mode == "ASN" ? asnLines[l.AsnLineId!.Value].KitGroupNo ?? pol.KitGroupNo : pol.KitGroupNo;
            }
            else if (l.KitProductId is null || l.KitGroupNo is not (> 0) || l.QtyPerKit is not (> 0)) { l.KitProductId = null; l.KitGroupNo = null; l.QtyPerKit = null; }
            l.LotNumber = Trim(l.LotNumber, 50);
            l.PalletNumber = Trim(l.PalletNumber, 50);
        }

        if (d.Mode != "Blind")
        {
            // over-receive: everything received so far + this receipt, per PO line, within that PO's tolerance
            foreach (var g in d.Lines.GroupBy(l => l.PurchaseOrderLineId!.Value))
            {
                var pol = poLines[g.Key];
                var limit = Math.Round(pol.Ordered * (1 + pol.OverReceivePct / 100m), 4);
                var after = pol.Received + g.Sum(x => x.ReceivedQuantity);
                if (after > limit)
                    throw new InvalidOperationException(
                        $"{pol.ProductCode}: รับเกิน {pol.PoNumber} · ค้างรับ {Math.Max(0, pol.Ordered - pol.Received):0.####} {pol.BaseUomCode}" +
                        (pol.OverReceivePct > 0 ? $" · ยอมรับเกินได้ {pol.OverReceivePct:0.##}%" : " · PO นี้ไม่อนุญาตให้รับเกิน"));
            }
        }
        // kit groups: one kit per group; kits received in this receipt = whole kits over the parts (parts are counted
        // as they arrive, so a short part just lowers the kit count)
        foreach (var g in d.Lines.Where(l => l.KitGroupNo is not null).GroupBy(l => l.KitGroupNo))
        {
            if (g.Select(l => l.KitProductId).Distinct().Count() != 1) throw new InvalidOperationException($"ชุดที่ {g.Key}: ชิ้นส่วนต้องเป็นชุดเดียวกัน");
            var kits = Math.Floor(g.Min(l => l.ReceivedQuantity / l.QtyPerKit!.Value) + 0.000001m);
            foreach (var l in g) l.KitQuantity = kits;
        }
        if (d.Mode == "Blind")
        {
            var kitIds = d.Lines.Where(l => l.KitProductId is not null).Select(l => l.KitProductId!.Value).Distinct().ToArray();
            if (kitIds.Length > 0 && await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM master.Products WHERE Id IN @kitIds AND OwnerId = @o AND KitType = 'Virtual'",
                    new { kitIds, o = d.OwnerId }, cancellationToken: ct)) != kitIds.Length)
                throw new InvalidOperationException("ชุดสินค้าในรายการไม่ใช่ชุดเสมือนของเจ้าของสินค้านี้");
        }
        d.AsnCloseReason = Trim(d.AsnCloseReason, 500);
        d.BlindReason = Trim(d.BlindReason, 200);
        d.VehicleRef = Trim(d.VehicleRef, 100);
        d.Notes = Trim(d.Notes, 1000);
    }

    public async Task<Guid> SaveDraftAsync(ReceiptEdit d, Guid userId, CancellationToken ct = default)
    {
        await NormalizeAsync(d, ct);
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);
        Guid id;
        var hdr = new
        {
            d.PurchaseOrderId, d.WarehouseId, ReceivedAt = d.ReceivedAt ?? DateTime.UtcNow, d.Notes, d.Mode, d.BlindReason, d.OwnerId,
            d.VehicleRef, d.AsnId, userId,
        };
        if (d.Id is { } upd)
        {
            id = upd;
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingHeaders SET PurchaseOrderId = @PurchaseOrderId, WarehouseId = @WarehouseId, ReceivedAt = @ReceivedAt,
                    Notes = @Notes, Mode = @Mode, BlindReason = @BlindReason, OwnerId = @OwnerId, VehicleRef = @VehicleRef, AsnId = @AsnId,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id AND Status = 'Draft';
                IF @@ROWCOUNT > 0 DELETE FROM inbound.ReceivingLines WHERE ReceivingHeaderId = @id;",
                new { hdr.PurchaseOrderId, hdr.WarehouseId, hdr.ReceivedAt, hdr.Notes, hdr.Mode, hdr.BlindReason, hdr.OwnerId, hdr.VehicleRef, hdr.AsnId, userId, id },
                cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ใบรับนี้ไม่ใช่ร่างแล้ว แก้ไขไม่ได้");
        }
        else
        {
            id = Guid.NewGuid();
            var no = await NextNumberAsync(ct);
            d.ReceivingNumber = no;
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.ReceivingHeaders (Id, ReceivingNumber, PurchaseOrderId, WarehouseId, ReceivedAt, Status, Notes, Mode,
                    BlindReason, OwnerId, VehicleRef, AsnId, CreatedAt, CreatedBy)
                VALUES (@id, @no, @PurchaseOrderId, @WarehouseId, @ReceivedAt, 'Draft', @Notes, @Mode, @BlindReason, @OwnerId, @VehicleRef,
                    @AsnId, SYSUTCDATETIME(), @userId)",
                new { id, no, hdr.PurchaseOrderId, hdr.WarehouseId, hdr.ReceivedAt, hdr.Notes, hdr.Mode, hdr.BlindReason, hdr.OwnerId, hdr.VehicleRef, hdr.AsnId, userId },
                cancellationToken: ct));
        }
        foreach (var l in d.Lines)
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.ReceivingLines (Id, ReceivingHeaderId, LineNumber, PurchaseOrderLineId, ProductId, UomId, OwnerId, LocationId,
                    ReceivedQuantity, LotNumber, PalletNumber, EntryUomId, EntryQuantity, ManufactureDate, ExpiryDate, AsnLineId, LotAttrs, LineKey,
                    KitProductId, KitGroupNo, KitQuantity, QtyPerKit, CreatedAt, CreatedBy)
                VALUES (NEWID(), @id, @LineNumber, @PurchaseOrderLineId, @ProductId, @UomId, @OwnerId, @LocationId,
                    @ReceivedQuantity, @LotNumber, @PalletNumber, @EntryUomId, @EntryQuantity, @ManufactureDate, @ExpiryDate, @AsnLineId, @LotAttrs, @LineKey,
                    @KitProductId, @KitGroupNo, @KitQuantity, @QtyPerKit, SYSUTCDATETIME(), @userId)",
                new
                {
                    id, l.LineNumber, l.PurchaseOrderLineId, l.ProductId, l.UomId, OwnerId = d.OwnerId!.Value, l.LocationId, l.ReceivedQuantity,
                    l.LotNumber, l.PalletNumber, l.EntryUomId, l.EntryQuantity, ManufactureDate = l.ManufactureDate?.Date,
                    ExpiryDate = l.ExpiryDate?.Date, l.AsnLineId, l.LotAttrs, LineKey = l.LineKey ?? Guid.NewGuid(),
                    l.KitProductId, l.KitGroupNo, KitQuantity = l.KitGroupNo is null ? null : l.KitQuantity, l.QtyPerKit, userId,
                }, cancellationToken: ct));
        if (d.AsnId is { } draftAsn)
            await _db.ExecuteAsync(new CommandDefinition(
                "UPDATE inbound.Asns SET Status = 'Receiving', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @draftAsn AND Status = 'Expected'",
                new { draftAsn, userId }, cancellationToken: ct));
        scope.Complete();
        return id;
    }

    public async Task DeleteDraftAsync(Guid id, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            IF EXISTS (SELECT 1 FROM inbound.ReceivingHeaders WHERE Id = @id AND Status = 'Draft')
            BEGIN
                DECLARE @asn UNIQUEIDENTIFIER = (SELECT AsnId FROM inbound.ReceivingHeaders WHERE Id = @id);
                DELETE FROM inbound.ReceivingLines WHERE ReceivingHeaderId = @id;
                DELETE FROM inbound.ReceivingHeaders WHERE Id = @id AND Status = 'Draft';
                IF @asn IS NOT NULL AND NOT EXISTS (SELECT 1 FROM inbound.ReceivingHeaders WHERE AsnId = @asn AND Status <> 'Cancelled')
                    UPDATE inbound.Asns SET Status = 'Expected' WHERE Id = @asn AND Status = 'Receiving';
            END", new { id }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ลบได้เฉพาะใบรับที่เป็นร่าง");
    }

    public async Task AfterPostAsync(Guid headerId, ReceiptEdit d, Guid userId, CancellationToken ct = default)
    {
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.ReceivingHeaders SET Mode = @Mode, BlindReason = @BlindReason, OwnerId = @OwnerId, VehicleRef = @VehicleRef, AsnId = @AsnId
            WHERE Id = @headerId",
            new { headerId, d.Mode, d.BlindReason, d.OwnerId, d.VehicleRef, d.AsnId }, cancellationToken: ct));
        foreach (var l in d.Lines)
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingLines SET EntryUomId = @EntryUomId, EntryQuantity = @EntryQuantity,
                    ManufactureDate = @ManufactureDate, ExpiryDate = @ExpiryDate, AsnLineId = @AsnLineId, LotAttrs = @LotAttrs,
                    KitProductId = @KitProductId, KitGroupNo = @KitGroupNo, KitQuantity = @KitQuantity, QtyPerKit = @QtyPerKit
                WHERE ReceivingHeaderId = @headerId AND LineNumber = @LineNumber",
                new { headerId, l.EntryUomId, l.EntryQuantity, ManufactureDate = l.ManufactureDate?.Date, ExpiryDate = l.ExpiryDate?.Date, l.AsnLineId, l.LotAttrs, l.LineNumber,
                      l.KitProductId, l.KitGroupNo, KitQuantity = l.KitGroupNo is null ? null : l.KitQuantity, l.QtyPerKit },
                cancellationToken: ct));
        if (d.AsnId is { } asnId)
        {
            // one receipt closes the ASN: whatever did not arrive stays open on the PO lines
            await SyncAsnAsync(asnId, ct);
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.Asns SET
                    Status = CASE WHEN EXISTS (SELECT 1 FROM inbound.AsnLines WHERE AsnId = @asnId AND ReceivedQuantity < Quantity) THEN 'ShortReceived' ELSE 'Received' END,
                    CloseReason = CASE WHEN EXISTS (SELECT 1 FROM inbound.AsnLines WHERE AsnId = @asnId AND ReceivedQuantity < Quantity) THEN @reason END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @asnId", new { asnId, reason = d.AsnCloseReason, userId }, cancellationToken: ct));
        }
        await SyncPoStatusAsync(headerId, userId, ct);
    }

    public async Task AfterCancelAsync(Guid headerId, Guid userId, CancellationToken ct = default)
    {
        var asnId = await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT AsnId FROM inbound.ReceivingHeaders WHERE Id = @headerId", new { headerId }, cancellationToken: ct));
        if (asnId is { } a)
        {
            await SyncAsnAsync(a, ct);
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.Asns SET Status = 'Expected', CloseReason = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @a AND Status IN ('Received','ShortReceived','Receiving')
                  AND NOT EXISTS (SELECT 1 FROM inbound.ReceivingHeaders WHERE AsnId = @a AND Status <> 'Cancelled')",
                new { a, userId }, cancellationToken: ct));
        }
        await SyncPoStatusAsync(headerId, userId, ct);
    }

    // ASN line received = sum of posted receipt lines made from it
    private Task SyncAsnAsync(Guid asnId, CancellationToken ct) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE al SET ReceivedQuantity = ISNULL((SELECT SUM(rl.ReceivedQuantity) FROM inbound.ReceivingLines rl
                                                      JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId
                                                      WHERE rl.AsnLineId = al.Id AND h.Status = 'Posted'), 0)
            FROM inbound.AsnLines al WHERE al.AsnId = @asnId", new { asnId }, cancellationToken: ct));

    // PO header status for every PO a receipt's lines point at (a receipt by ASN or a linked blind receipt can touch
    // several POs; the service only handles the header PO). ShortClosed / Cancelled / Draft POs are left alone.
    private Task SyncPoStatusAsync(Guid headerId, Guid userId, CancellationToken ct) =>
        _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE po SET Status = x.NewStatus, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = po.Version + 1
            FROM inbound.PurchaseOrders po
            CROSS APPLY (SELECT CASE
                WHEN NOT EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id AND l.Status <> 'Cancelled' AND l.ReceivedQuantity < l.ExpectedQuantity) THEN 'Closed'
                WHEN EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id AND l.ReceivedQuantity > 0) THEN 'Receiving'
                ELSE 'Open' END AS NewStatus) x
            WHERE po.Status IN ('Open','Receiving','Closed') AND po.Status <> x.NewStatus
              AND po.Id IN (SELECT pl.PurchaseOrderId FROM inbound.ReceivingLines rl JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
                            WHERE rl.ReceivingHeaderId = @headerId
                            UNION SELECT PurchaseOrderId FROM inbound.ReceivingHeaders WHERE Id = @headerId AND PurchaseOrderId IS NOT NULL)",
            new { headerId, userId }, cancellationToken: ct));

    private const string PoLineStatusCase = @"CASE WHEN pl.Status = 'Cancelled' THEN pl.Status
                     WHEN pl.ReceivedQuantity + @delta <= 0 THEN 'Open'
                     WHEN pl.ReceivedQuantity + @delta < pl.ExpectedQuantity THEN 'PartiallyReceived' ELSE 'Closed' END";

    public async Task<int> LinkAsync(Guid headerId, LinkBody body, Guid userId, CancellationToken ct = default)
    {
        var items = body.Items.Where(i => i.Quantity > 0).ToList();
        if (items.Count == 0) throw new InvalidOperationException("ไม่มีรายการที่ผูกได้");
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);
        var h = await _db.QuerySingleOrDefaultAsync<(string ReceivingNumber, string Status, Guid? OwnerId, Guid WarehouseId)>(new CommandDefinition(
            "SELECT ReceivingNumber, Status, OwnerId, WarehouseId FROM inbound.ReceivingHeaders WITH (UPDLOCK) WHERE Id = @headerId",
            new { headerId }, cancellationToken: ct));
        if (h.ReceivingNumber is null) throw new InvalidOperationException("ไม่พบใบรับ");
        if (h.Status != "Posted") throw new InvalidOperationException("ผูก PO ได้เฉพาะใบรับที่รับเข้าแล้ว");
        var po = await GetOpenPoAsync(body.PurchaseOrderId, ct) ?? throw new InvalidOperationException("ไม่พบ PO");
        if (po.Status is not ("Open" or "Receiving")) throw new InvalidOperationException($"PO {po.PoNumber} ไม่ได้อยู่ในสถานะรอรับ");
        if (po.OwnerId != h.OwnerId || po.WarehouseId != h.WarehouseId) throw new InvalidOperationException("PO ต้องเป็นของ Storer และคลังเดียวกับใบรับ");

        var lines = (await _db.QueryAsync<(Guid Id, Guid ProductId, decimal ReceivedQuantity, Guid? PurchaseOrderLineId, int LineNumber)>(new CommandDefinition(
            "SELECT Id, ProductId, ReceivedQuantity, PurchaseOrderLineId, LineNumber FROM inbound.ReceivingLines WITH (UPDLOCK) WHERE ReceivingHeaderId = @headerId",
            new { headerId }, cancellationToken: ct))).ToDictionary(x => x.Id);
        var pls = (await PoLineInfosAsync(items.Select(i => i.PurchaseOrderLineId), ct)).ToDictionary(x => x.Id);
        foreach (var i in items)
        {
            if (!lines.TryGetValue(i.ReceivingLineId, out var rl)) throw new InvalidOperationException("ไม่พบรายการในใบรับ");
            if (rl.PurchaseOrderLineId is not null) throw new InvalidOperationException($"รายการ {rl.LineNumber} ผูก PO แล้ว");
            if (!pls.TryGetValue(i.PurchaseOrderLineId, out var pl) || pl.PurchaseOrderId != po.Id) throw new InvalidOperationException("บรรทัด PO ไม่อยู่ใน PO นี้");
            if (pl.ProductId != rl.ProductId) throw new InvalidOperationException($"รายการ {rl.LineNumber}: สินค้าไม่ตรงกับบรรทัด PO");
            if (i.Quantity > rl.ReceivedQuantity) throw new InvalidOperationException($"รายการ {rl.LineNumber}: ผูกได้ไม่เกินจำนวนที่รับ");
        }
        if (items.GroupBy(i => i.ReceivingLineId).Any(g => g.Count() > 1)) throw new InvalidOperationException("รายการซ้ำ");
        foreach (var g in items.GroupBy(i => i.PurchaseOrderLineId))
        {
            var pl = pls[g.Key];
            var limit = Math.Round(pl.Ordered * (1 + pl.OverReceivePct / 100m), 4);
            if (pl.Received + g.Sum(x => x.Quantity) > limit)
                throw new InvalidOperationException($"{pl.ProductCode}: ผูกเกินยอดค้างรับของ {pl.PoNumber} ({Math.Max(0, pl.Ordered - pl.Received):0.####} {pl.BaseUomCode})");
        }

        var nextNo = lines.Values.Max(x => x.LineNumber);
        foreach (var i in items)
        {
            var rl = lines[i.ReceivingLineId];
            var rest = rl.ReceivedQuantity - i.Quantity;
            if (rest > 0)
            {
                // part of the line only: the remainder stays unlinked on a new line (same stock refs)
                nextNo++;
                await _db.ExecuteAsync(new CommandDefinition(@"
                    INSERT INTO inbound.ReceivingLines (Id, ReceivingHeaderId, LineNumber, PurchaseOrderLineId, ProductId, UomId, OwnerId, LocationId,
                        ReceivedQuantity, LotNumber, PalletNumber, LotId, PalletId, EntryUomId, EntryQuantity, ManufactureDate, ExpiryDate, LotAttrs,
                        KitProductId, KitGroupNo, KitQuantity, QtyPerKit, CreatedAt, CreatedBy)
                    SELECT NEWID(), ReceivingHeaderId, @nextNo, NULL, ProductId, UomId, OwnerId, LocationId,
                        @rest, LotNumber, PalletNumber, LotId, PalletId, UomId, @rest, ManufactureDate, ExpiryDate, LotAttrs,
                        KitProductId, KitGroupNo, KitQuantity, QtyPerKit, SYSUTCDATETIME(), @userId
                    FROM inbound.ReceivingLines WHERE Id = @id",
                    new { nextNo, rest, userId, id = rl.Id }, cancellationToken: ct));
            }
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingLines SET PurchaseOrderLineId = @pol, LinkedAt = SYSUTCDATETIME(), LinkedBy = @userId,
                    ReceivedQuantity = @qty, EntryUomId = CASE WHEN @split = 1 THEN UomId ELSE EntryUomId END,
                    EntryQuantity = CASE WHEN @split = 1 THEN @qty ELSE EntryQuantity END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE Id = @id",
                new { pol = i.PurchaseOrderLineId, userId, qty = i.Quantity, split = rest > 0 ? 1 : 0, id = rl.Id }, cancellationToken: ct));
            await _db.ExecuteAsync(new CommandDefinition($@"
                UPDATE pl SET Status = {PoLineStatusCase}, ReceivedQuantity = pl.ReceivedQuantity + @delta,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = pl.Version + 1
                FROM inbound.PurchaseOrderLines pl WHERE pl.Id = @pol",
                new { delta = i.Quantity, pol = i.PurchaseOrderLineId, userId }, cancellationToken: ct));
        }
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.ReceivingHeaders SET PurchaseOrderId = ISNULL(PurchaseOrderId, @poId), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
            WHERE Id = @headerId", new { poId = po.Id, headerId, userId }, cancellationToken: ct));
        await SyncPoStatusAsync(headerId, userId, ct);
        scope.Complete();
        return items.Count;
    }

    public async Task<int> UnlinkAsync(Guid headerId, Guid userId, CancellationToken ct = default)
    {
        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);
        var linked = (await _db.QueryAsync<(Guid Id, Guid PurchaseOrderLineId, decimal ReceivedQuantity, string PoStatus, string PoNumber)>(new CommandDefinition(@"
            SELECT rl.Id, rl.PurchaseOrderLineId, rl.ReceivedQuantity, po.Status AS PoStatus, po.PoNumber
            FROM inbound.ReceivingLines rl WITH (UPDLOCK)
            JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId
            JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
            JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId
            WHERE rl.ReceivingHeaderId = @headerId AND rl.LinkedAt IS NOT NULL AND h.Status = 'Posted'",
            new { headerId }, cancellationToken: ct))).AsList();
        if (linked.Count == 0) throw new InvalidOperationException("ใบรับนี้ไม่มีรายการที่ผูกภายหลัง");
        var closed = linked.FirstOrDefault(x => x.PoStatus is not ("Open" or "Receiving" or "Closed"));
        if (closed.PoNumber is not null) throw new InvalidOperationException($"{closed.PoNumber} ปิดแบบขาด / ยกเลิกแล้ว ยกเลิกการผูกไม่ได้");
        // PO statuses are recomputed below, so collect the POs before the links are removed
        var poIds = (await PoLineInfosAsync(linked.Select(x => x.PurchaseOrderLineId), ct)).Select(x => x.PurchaseOrderId).Distinct().ToArray();
        foreach (var x in linked)
        {
            await _db.ExecuteAsync(new CommandDefinition($@"
                UPDATE pl SET Status = {PoLineStatusCase}, ReceivedQuantity = pl.ReceivedQuantity + @delta,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = pl.Version + 1
                FROM inbound.PurchaseOrderLines pl WHERE pl.Id = @pol",
                new { delta = -x.ReceivedQuantity, pol = x.PurchaseOrderLineId, userId }, cancellationToken: ct));
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingLines SET PurchaseOrderLineId = NULL, LinkedAt = NULL, LinkedBy = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE Id = @id", new { id = x.Id, userId }, cancellationToken: ct));
        }
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.ReceivingHeaders SET PurchaseOrderId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
            WHERE Id = @headerId AND Mode = 'Blind'
              AND NOT EXISTS (SELECT 1 FROM inbound.ReceivingLines WHERE ReceivingHeaderId = @headerId AND PurchaseOrderLineId IS NOT NULL);
            UPDATE po SET Status = CASE WHEN EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id AND l.ReceivedQuantity > 0)
                                        THEN 'Receiving' ELSE 'Open' END,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = po.Version + 1
            FROM inbound.PurchaseOrders po WHERE po.Id IN @poIds AND po.Status IN ('Receiving','Closed')
              AND EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id AND l.Status <> 'Cancelled' AND l.ReceivedQuantity < l.ExpectedQuantity);",
            new { headerId, userId, poIds }, cancellationToken: ct));
        scope.Complete();
        return linked.Count;
    }

    public async Task<IReadOnlyList<UnlinkedReceiptRow>> UnlinkedForPoAsync(Guid poId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<UnlinkedReceiptRow>(new CommandDefinition(@"
            SELECT h.Id, h.ReceivingNumber, h.ReceivedAt, h.BlindReason, a.Summary, a.Total AS TotalBase
            FROM inbound.PurchaseOrders po
            JOIN inbound.ReceivingHeaders h ON h.OwnerId = po.OwnerId AND h.WarehouseId = po.WarehouseId AND h.Status = 'Posted' AND h.Mode = 'Blind'
            CROSS APPLY (SELECT SUM(rl.ReceivedQuantity) AS Total,
                                STRING_AGG(CONCAT(p.Code, ' ', FORMAT(rl.ReceivedQuantity, '0.####'), ' ', u.Code), ' · ') AS Summary
                         FROM inbound.ReceivingLines rl
                         JOIN master.Products p ON p.Id = rl.ProductId
                         JOIN master.UnitsOfMeasure u ON u.Id = rl.UomId
                         WHERE rl.ReceivingHeaderId = h.Id AND rl.PurchaseOrderLineId IS NULL
                           AND EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines pl WHERE pl.PurchaseOrderId = po.Id
                                       AND pl.ProductId = rl.ProductId AND pl.Status IN ('Open','PartiallyReceived'))) a
            WHERE po.Id = @poId AND po.Status IN ('Open','Receiving') AND a.Total IS NOT NULL
            ORDER BY h.ReceivedAt DESC", new { poId }, cancellationToken: ct));
        return rows.AsList();
    }

    private async Task<IReadOnlyList<PoLineInfo>> PoLineInfosAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var arr = ids.Distinct().ToArray();
        if (arr.Length == 0) return Array.Empty<PoLineInfo>();
        var rows = await _db.QueryAsync<PoLineInfo>(new CommandDefinition(@"
            SELECT pl.Id, pl.PurchaseOrderId, po.PoNumber, po.Status AS PoStatus, pl.ProductId, p.Code AS ProductCode, bu.Code AS BaseUomCode,
                   pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS Received, po.OverReceivePct, pl.KitProductId, pl.KitGroupNo, pl.QtyPerKit
            FROM inbound.PurchaseOrderLines pl
            JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId
            JOIN master.Products p ON p.Id = pl.ProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = pl.UomId
            WHERE pl.Id IN @arr", new { arr }, cancellationToken: ct));
        return rows.AsList();
    }

    private sealed class PoLineInfo
    {
        public Guid Id { get; set; }
        public Guid PurchaseOrderId { get; set; }
        public string PoNumber { get; set; } = "";
        public string PoStatus { get; set; } = "";
        public Guid ProductId { get; set; }
        public string ProductCode { get; set; } = "";
        public string BaseUomCode { get; set; } = "";
        public decimal Ordered { get; set; }
        public decimal Received { get; set; }
        public decimal OverReceivePct { get; set; }
        public Guid? KitProductId { get; set; }
        public int? KitGroupNo { get; set; }
        public decimal? QtyPerKit { get; set; }
    }

    private sealed class AsnLineInfo
    {
        public Guid Id { get; set; }
        public Guid PurchaseOrderLineId { get; set; }
        public Guid ProductId { get; set; }
        public string? LpnNumber { get; set; }
        public int? KitGroupNo { get; set; }
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
