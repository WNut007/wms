using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Inventory.TransferDocs;

namespace WMS.DAL.Repositories.Inbound.Docs;

// ASN document (advance shipping notice). One ASN = one supplier delivery to one Storer + warehouse; every line
// points at a PO line, so one ASN can cover many POs. Quantities are stored in BASE units (entry unit kept).
// Draft -> Expected (confirmed, can be received) -> Received / ShortReceived when a receipt is posted
// (see ReceiptDocRepository.AfterPostAsync); Cancelled from Draft / Expected.
public interface IAsnDocRepository
{
    Task<PagedResult<AsnListRow>> GetPagedAsync(AsnFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(AsnFilter filter, CancellationToken ct = default);
    Task<AsnEdit?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<AsnPoLineHit>> PoLinesAsync(Guid ownerId, Guid warehouseId, Guid? supplierId, Guid? exceptAsnId, string? search, int take, CancellationToken ct = default);
    Task<IReadOnlyList<OpenAsnRow>> OpenAsnsAsync(Guid? ownerId, Guid? warehouseId, string? search, int take, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct = default);
    Task<Guid> SaveAsync(AsnEdit doc, Guid userId, CancellationToken ct = default);
    Task ConfirmAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task CancelAsync(Guid id, string? reason, Guid userId, CancellationToken ct = default);
}

public interface IAsnDocRepositoryFactory
{
    IAsnDocRepository For(Guid tenantId);
}

public sealed class AsnDocRepositoryFactory : IAsnDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public AsnDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IAsnDocRepository For(Guid tenantId) => new AsnDocRepository(_cf.CreateConnection(tenantId));
}

// Index use: list -> IX_Asns_Status_Expected / IX_Asns_Owner_Status; lines -> UX_AsnLines_Asn_Line;
// "on other open ASNs" per PO line -> IX_AsnLines_PoLine; LPN search -> IX_AsnLines_Lpn;
// PO line picker -> IX_PurchaseOrders_Owner_Status + IX_PurchaseOrderLines_Open.
internal sealed class AsnDocRepository : IAsnDocRepository
{
    public static readonly string[] OpenStatuses = { "Draft", "Expected", "Receiving" };
    private readonly IDbConnection _db;
    public AsnDocRepository(IDbConnection db) => _db = db;

    // base quantity still expected on OTHER open ASNs for a PO line
    private const string OtherAsnsSql = @"
        ISNULL((SELECT SUM(CASE WHEN al.Quantity > al.ReceivedQuantity THEN al.Quantity - al.ReceivedQuantity ELSE 0 END)
                FROM inbound.AsnLines al JOIN inbound.Asns oa ON oa.Id = al.AsnId
                WHERE al.PurchaseOrderLineId = pl.Id AND oa.Status IN ('Draft','Expected','Receiving')
                  AND (@exceptAsnId IS NULL OR oa.Id <> @exceptAsnId)), 0)";

    private const string ListWhere = @"
        WHERE (@status IS NULL OR a.Status = @status OR (@status = 'Open' AND a.Status IN ('Draft','Expected','Receiving')))
          AND (@ownerId IS NULL OR a.OwnerId = @ownerId)
          AND (@supplierId IS NULL OR a.SupplierId = @supplierId)
          AND (@warehouseId IS NULL OR a.WarehouseId = @warehouseId)
          AND (@search IS NULL OR a.AsnNumber LIKE @likeA OR a.SupplierRef LIKE @like OR a.VehicleRef LIKE @like
               OR a.Id IN (SELECT Id FROM #hit))";

    // Line-level search matches collected first (see SoDocRepository): an OR of correlated EXISTS made SQL walk
    // every document's lines (30k POs: 1.3 s per search).
    private const string HitSql = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT al.AsnId FROM inbound.AsnLines al WHERE al.LpnNumber = @search
UNION SELECT al.AsnId FROM master.Products p JOIN inbound.AsnLines al ON al.ProductId = p.Id WHERE p.Code LIKE @likeA
UNION SELECT al.AsnId FROM inbound.PurchaseOrders po JOIN inbound.PurchaseOrderLines pl ON pl.PurchaseOrderId = po.Id
      JOIN inbound.AsnLines al ON al.PurchaseOrderLineId = pl.Id WHERE po.PoNumber LIKE @likeA OR po.ExternalRef LIKE @like;";

    private static string Pre(object args) => args.GetType().GetProperty("search")!.GetValue(args) is null ? "" : HitSql;


    private static object ListArgs(AsnFilter f, int skip = 0, int take = 50)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return new
        {
            status = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, 20),
            ownerId = f.OwnerId, supplierId = f.SupplierId, warehouseId = f.WarehouseId, search, like = $"%{search}%", searchA = SqlParam.Ansi(search, 100), likeA = SqlParam.Ansi(search is null ? null : $"%{search}%", 200), skip, take,
        };
    }

    private const string Aggregates = @"
        OUTER APPLY (SELECT COUNT(*) AS LineCount, COUNT(DISTINCT ISNULL(al.LpnNumber, CONVERT(NVARCHAR(50), al.Id))) AS LpnCount,
                            SUM(al.Quantity) AS QtyBase, SUM(al.ReceivedQuantity) AS ReceivedBase
                     FROM inbound.AsnLines al WHERE al.AsnId = a.Id) x
        OUTER APPLY (SELECT COUNT(*) AS PoCount, STRING_AGG(q.PoNumber, ', ') WITHIN GROUP (ORDER BY q.PoNumber) AS PoNumbers
                     FROM (SELECT DISTINCT po.PoNumber FROM inbound.AsnLines al
                           JOIN inbound.PurchaseOrderLines pl ON pl.Id = al.PurchaseOrderLineId
                           JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId WHERE al.AsnId = a.Id) q) y";

    public async Task<PagedResult<AsnListRow>> GetPagedAsync(AsnFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = ListArgs(f, (page - 1) * size, size);
        var where = CatchAll.Prune(ListWhere, args); // only the filters in use reach SQL
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"{Pre(args)}
            SELECT COUNT(*) FROM inbound.Asns a {where};
            SELECT a.Id, a.AsnNumber, a.Status, o.Code AS OwnerCode, sp.Code AS SupplierCode, sp.Name AS SupplierName, a.SupplierRef,
                   w.Code AS WarehouseCode, a.ExpectedAt, a.Source, ISNULL(x.LpnCount, 0) AS LpnCount, ISNULL(x.LineCount, 0) AS LineCount,
                   ISNULL(y.PoCount, 0) AS PoCount, y.PoNumbers, ISNULL(x.QtyBase, 0) AS QtyBase, ISNULL(x.ReceivedBase, 0) AS ReceivedBase
            FROM inbound.Asns a
            JOIN master.Warehouses w ON w.Id = a.WarehouseId
            JOIN master.Owners o ON o.Id = a.OwnerId
            LEFT JOIN master.Owners sp ON sp.Id = a.SupplierId
            {Aggregates}
            {where}
            ORDER BY CASE WHEN a.Status IN ('Draft','Expected','Receiving') THEN 0 ELSE 1 END, a.ExpectedAt DESC, a.AsnNumber DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<AsnListRow>()).AsList();
        return new PagedResult<AsnListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size, TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(AsnFilter f, CancellationToken ct = default)
    {
        var where = CatchAll.Prune(ListWhere.Replace("(@status IS NULL OR a.Status = @status OR (@status = 'Open' AND a.Status IN ('Draft','Expected','Receiving')))", "1 = 1"), ListArgs(f));
        var rows = await _db.QueryAsync<InboundStatusCount>(new CommandDefinition(
            $"{Pre(ListArgs(f))} SELECT a.Status, COUNT(*) AS Count FROM inbound.Asns a {where} GROUP BY a.Status", ListArgs(f), cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<AsnEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT a.Id, a.AsnNumber, a.Status, a.OwnerId, a.SupplierId, a.WarehouseId, a.SupplierRef, a.ExpectedAt, a.VehicleRef, a.Source,
                   a.SourceRef, a.Notes, a.CloseReason, a.CreatedAt, COALESCE(u.FullName, u.Email) AS CreatedByName,
                   sp.Code AS SupplierCode, sp.Name AS SupplierName
            FROM inbound.Asns a
            LEFT JOIN master.Owners sp ON sp.Id = a.SupplierId
            LEFT JOIN security.Users u ON u.Id = a.CreatedBy
            WHERE a.Id = @id;
            SELECT al.Id, al.LineNumber, al.LpnNumber, al.LpnType, al.PurchaseOrderLineId, po.Id AS PurchaseOrderId, po.PoNumber,
                   pl.LineNumber AS PoLineNumber, po.ExternalRef, al.ProductId, p.Code AS ProductCode, p.Name AS ProductName, p.TrackingMethod,
                   al.UomId, bu.Code AS BaseUomCode, al.EntryUomId, eu.Code AS EntryUomCode, al.EntryQuantity, al.Quantity, al.ReceivedQuantity,
                   al.LotNumber, al.ManufactureDate, al.ExpiryDate,
                   pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS PoReceived, po.OverReceivePct,
                   {OtherAsnsSql} AS OnOtherAsns,
                   al.KitProductId, kp.Code AS KitCode, kp.Name AS KitName, al.KitGroupNo, al.KitQuantity, al.QtyPerKit
            FROM inbound.AsnLines al
            LEFT JOIN master.Products kp ON kp.Id = al.KitProductId
            JOIN master.Products p ON p.Id = al.ProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = al.UomId
            LEFT JOIN master.UnitsOfMeasure eu ON eu.Id = al.EntryUomId
            JOIN inbound.PurchaseOrderLines pl ON pl.Id = al.PurchaseOrderLineId
            JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId
            WHERE al.AsnId = @id ORDER BY al.LineNumber;", new { id, exceptAsnId = (Guid?)id }, cancellationToken: ct));
        var doc = await multi.ReadSingleOrDefaultAsync<AsnEdit>();
        if (doc is null) return null;
        doc.Lines = (await multi.ReadAsync<AsnLine>()).AsList();
        return doc;
    }

    public async Task<IReadOnlyList<AsnPoLineHit>> PoLinesAsync(Guid ownerId, Guid warehouseId, Guid? supplierId, Guid? exceptAsnId,
        string? search, int take, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = await _db.QueryAsync<AsnPoLineHit>(new CommandDefinition($@"
            SELECT TOP (@take) pl.Id AS PurchaseOrderLineId, po.Id AS PurchaseOrderId, po.PoNumber, po.ExternalRef, pl.LineNumber, po.ExpectedDate,
                   pl.ProductId, p.Code AS ProductCode, p.Name AS ProductName, p.TrackingMethod, pl.UomId, bu.Code AS BaseUomCode, pl.OrderUomId,
                   pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS PoReceived, po.OverReceivePct, pl.ExpectedLot, pl.ExpectedExpiry,
                   sp.Code AS SupplierCode, {OtherAsnsSql} AS OnOtherAsns,
                   pl.KitProductId, kp.Code AS KitCode, kp.Name AS KitName, pl.KitGroupNo, pl.KitQuantity, pl.QtyPerKit,
                   CASE WHEN pl.KitGroupNo IS NULL THEN 0 ELSE (SELECT COUNT(*) FROM inbound.PurchaseOrderLines k
                        WHERE k.PurchaseOrderId = po.Id AND k.KitGroupNo = pl.KitGroupNo) END AS KitLineCount
            FROM inbound.PurchaseOrders po
            JOIN inbound.PurchaseOrderLines pl ON pl.PurchaseOrderId = po.Id
            JOIN master.Products p ON p.Id = pl.ProductId
            LEFT JOIN master.Products kp ON kp.Id = pl.KitProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = pl.UomId
            LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId
            WHERE po.OwnerId = @ownerId AND po.WarehouseId = @warehouseId AND po.Status IN ('Open','Receiving')
              AND pl.Status IN ('Open','PartiallyReceived') AND pl.ReceivedQuantity < pl.ExpectedQuantity
              AND (@supplierId IS NULL OR po.SupplierId = @supplierId)
              AND (@s IS NULL OR po.PoNumber = @s OR po.ExternalRef = @s OR po.PoNumber LIKE @like OR po.ExternalRef LIKE @like
                   OR p.Code LIKE @like OR p.Name LIKE @like OR p.NameEn LIKE @like OR kp.Code LIKE @like OR kp.Name LIKE @like)
            ORDER BY po.ExpectedDate, po.PoNumber, pl.LineNumber",
            new { take = Math.Clamp(take, 1, 500), ownerId, warehouseId, supplierId, exceptAsnId, s, like = $"%{s}%" }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<OpenAsnRow>> OpenAsnsAsync(Guid? ownerId, Guid? warehouseId, string? search, int take, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = await _db.QueryAsync<OpenAsnRow>(new CommandDefinition($@"
            SELECT TOP (@take) a.Id, a.AsnNumber, a.Status, a.OwnerId, o.Code AS OwnerCode, a.WarehouseId, w.Code AS WarehouseCode,
                   sp.Code AS SupplierCode, sp.Name AS SupplierName, a.SupplierRef, a.VehicleRef, a.ExpectedAt,
                   ISNULL(x.LpnCount, 0) AS LpnCount, ISNULL(x.LineCount, 0) AS LineCount, y.PoNumbers, ISNULL(x.QtyBase, 0) AS QtyBase
            FROM inbound.Asns a
            JOIN master.Warehouses w ON w.Id = a.WarehouseId
            JOIN master.Owners o ON o.Id = a.OwnerId
            LEFT JOIN master.Owners sp ON sp.Id = a.SupplierId
            {Aggregates}
            WHERE a.Status IN ('Expected','Receiving')
              AND (@ownerId IS NULL OR a.OwnerId = @ownerId)
              AND (@warehouseId IS NULL OR a.WarehouseId = @warehouseId)
              AND (@s IS NULL OR a.AsnNumber = @s OR a.SupplierRef = @s OR a.AsnNumber LIKE @like OR a.SupplierRef LIKE @like
                   OR a.VehicleRef LIKE @like OR sp.Code LIKE @like OR sp.Name LIKE @like
                   OR EXISTS (SELECT 1 FROM inbound.AsnLines al WHERE al.AsnId = a.Id AND al.LpnNumber = @s))
            ORDER BY CASE WHEN a.AsnNumber = @s OR a.SupplierRef = @s THEN 0 ELSE 1 END, a.ExpectedAt, a.AsnNumber",
            new { take = Math.Clamp(take, 1, 200), ownerId, warehouseId, s, like = $"%{s}%" }, cancellationToken: ct));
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

    public async Task<Guid> SaveAsync(AsnEdit d, Guid userId, CancellationToken ct = default)
    {
        if (d.OwnerId is null || d.OwnerId == Guid.Empty) throw new InvalidOperationException("เลือกเจ้าของสินค้า (Storer)");
        if (d.SupplierId is null || d.SupplierId == Guid.Empty) throw new InvalidOperationException("เลือกผู้ขาย");
        if (d.WarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังที่รับ");
        d.Lines = d.Lines.Where(l => (l.EntryQuantity ?? 0) != 0 || l.Id.HasValue).ToList();
        if (d.Lines.Count == 0) throw new InvalidOperationException("เพิ่มรายการอย่างน้อย 1 รายการ");
        if (!new[] { "Manual", "EDI", "Excel", "API" }.Contains(d.Source)) d.Source = "Manual";

        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        if (d.Id is { } existingId)
        {
            var st = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT Status FROM inbound.Asns WITH (UPDLOCK) WHERE Id = @existingId", new { existingId }, cancellationToken: ct));
            if (st is null) throw new InvalidOperationException("ไม่พบ ASN");
            if (st is not ("Draft" or "Expected")) throw new InvalidOperationException("ASN นี้เริ่มรับ / ปิดแล้ว แก้ไขไม่ได้");
        }

        // PO lines with what is still open on them (lock the PO lines so two ASNs cannot over-book at once)
        var plIds = d.Lines.Select(l => l.PurchaseOrderLineId).Distinct().ToArray();
        var pls = (await _db.QueryAsync<PlCheck>(new CommandDefinition($@"
            SELECT pl.Id AS PurchaseOrderLineId, po.PoNumber, po.Status AS PoStatus, pl.LineNumber, pl.ProductId, p.Code AS ProductCode,
                   pl.UomId, bu.Code AS BaseUomCode, pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS PoReceived, po.OverReceivePct,
                   {OtherAsnsSql} AS OnOtherAsns, pl.PurchaseOrderId, pl.KitProductId, pl.KitGroupNo AS PoKitGroupNo, pl.QtyPerKit,
                   CAST(CASE WHEN po.OwnerId = @ownerId AND po.WarehouseId = @warehouseId AND po.SupplierId = @supplierId THEN 1 ELSE 0 END AS BIT) AS InScope
            FROM inbound.PurchaseOrderLines pl WITH (UPDLOCK)
            JOIN inbound.PurchaseOrders po ON po.Id = pl.PurchaseOrderId
            JOIN master.Products p ON p.Id = pl.ProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = pl.UomId
            WHERE pl.Id IN @plIds",
            new { plIds, exceptAsnId = d.Id, ownerId = d.OwnerId, warehouseId = d.WarehouseId, supplierId = d.SupplierId }, cancellationToken: ct)))
            .ToDictionary(x => x.PurchaseOrderLineId);
        var units = (await GetUnitsAsync(pls.Values.Select(x => x.ProductId), ct)).ToLookup(u => u.ProductId);

        var lpns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        foreach (var l in d.Lines)
        {
            n++;
            if (!pls.TryGetValue(l.PurchaseOrderLineId, out var pl)) throw new InvalidOperationException($"รายการ {n}: ไม่พบบรรทัด PO");
            var who = $"รายการ {n} ({pl.ProductCode})";
            if (!pl.InScope) throw new InvalidOperationException($"{who}: {pl.PoNumber} เป็นของ Storer / คลัง / ผู้ขายอื่น");
            if (pl.PoStatus is not ("Open" or "Receiving")) throw new InvalidOperationException($"{who}: {pl.PoNumber} ไม่ได้อยู่ในสถานะรอรับ");
            l.ProductId = pl.ProductId;
            l.UomId = pl.UomId;
            var q = l.EntryQuantity ?? 0m;
            if (q <= 0) throw new InvalidOperationException($"{who}: ใส่จำนวนมากกว่า 0");
            var uom = l.EntryUomId ?? pl.UomId;
            var unit = units[pl.ProductId].FirstOrDefault(u => u.UomId == uom);
            var factor = unit?.QtyPerBase ?? (uom == pl.UomId ? 1m : 0m);
            if (factor <= 0) throw new InvalidOperationException($"{who}: หน่วยนี้ไม่อยู่ใน Pack Key ของสินค้า");
            l.EntryUomId = uom;
            l.Quantity = Math.Round(q * factor, 4);
            l.LineNumber = n;
            l.LpnNumber = Trim(l.LpnNumber, 50);
            l.LpnType = l.LpnNumber is null ? null : l.LpnType is "PLT" or "CTN" or "TOT" ? l.LpnType : "PLT";
            if (l.LpnNumber is not null)
            {
                if (lpns.TryGetValue(l.LpnNumber, out var t) && t != l.LpnType) throw new InvalidOperationException($"{who}: LPN {l.LpnNumber} ใช้ประเภทไม่ตรงกัน");
                lpns[l.LpnNumber] = l.LpnType!;
            }
            l.LotNumber = Trim(l.LotNumber, 50);
            if (l.ManufactureDate is { } md && l.ExpiryDate is { } ed && ed.Date < md.Date)
                throw new InvalidOperationException($"{who}: วันหมดอายุต้องไม่ก่อนวันผลิต");
            // kit component on the PO -> ships as whole kits (kit + parts per kit always from the PO line)
            if (pl.KitProductId is null) { l.KitProductId = null; l.KitGroupNo = null; l.KitQuantity = null; l.QtyPerKit = null; }
            else
            {
                if (l.KitGroupNo is not (> 0)) throw new InvalidOperationException($"{who}: เป็นชิ้นส่วนของชุดเสมือนใน {pl.PoNumber} · เลือกจาก PO ใหม่ (F2) เพื่อเพิ่มทั้งชุด");
                l.KitProductId = pl.KitProductId; l.QtyPerKit = pl.QtyPerKit;
            }
        }
        foreach (var g in d.Lines.Where(l => l.KitGroupNo is not null).GroupBy(l => l.KitGroupNo))
        {
            var src = g.Select(l => (pls[l.PurchaseOrderLineId].PurchaseOrderId, pls[l.PurchaseOrderLineId].PoKitGroupNo)).Distinct().ToList();
            if (src.Count != 1) throw new InvalidOperationException($"ชุดที่ {g.Key}: ชิ้นส่วนต้องมาจากชุดเดียวกันใน PO เดียวกัน");
            if (g.Select(l => l.LpnNumber ?? "").Distinct().Count() != 1) throw new InvalidOperationException($"ชุดที่ {g.Key}: ชิ้นส่วนของชุดต้องอยู่ใน LPN เดียวกัน");
            var parts = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM inbound.PurchaseOrderLines WHERE PurchaseOrderId = @po AND KitGroupNo = @kg",
                new { po = src[0].PurchaseOrderId, kg = src[0].PoKitGroupNo }, cancellationToken: ct));
            if (g.Select(l => l.PurchaseOrderLineId).Distinct().Count() != parts || g.Count() != parts)
                throw new InvalidOperationException($"ชุดที่ {g.Key}: ต้องมีชิ้นส่วนครบทุกตัว ตัวละ 1 บรรทัด");
        }
        await KitLines.CheckAsync(_db, d.OwnerId!.Value,
            d.Lines.Select(l => (l.KitProductId, l.KitGroupNo, l.KitQuantity, l.QtyPerKit, l.ProductId, l.Quantity)).ToList(), ct);
        foreach (var g in d.Lines.GroupBy(l => l.PurchaseOrderLineId))
        {
            var pl = pls[g.Key];
            var limit = Math.Round(pl.Ordered * (1 + pl.OverReceivePct / 100m), 4);
            var free = limit - pl.PoReceived - pl.OnOtherAsns;
            var mine = g.Sum(x => x.Quantity);
            if (mine > free)
                throw new InvalidOperationException(
                    $"{pl.ProductCode} ({pl.PoNumber} บรรทัด {pl.LineNumber}): เกินยอดที่ยังแจ้งส่งได้ {Math.Max(0, free):0.####} {pl.BaseUomCode}" +
                    (pl.OnOtherAsns > 0 ? $" · อยู่ใน ASN อื่นแล้ว {pl.OnOtherAsns:0.####}" : ""));
        }

        var hdr = new
        {
            d.OwnerId, d.SupplierId, d.WarehouseId, SupplierRef = Trim(d.SupplierRef, 50), d.ExpectedAt, VehicleRef = Trim(d.VehicleRef, 100),
            d.Source, SourceRef = Trim(d.SourceRef, 100), Notes = Trim(d.Notes, 1000), userId,
        };
        Guid id;
        if (d.Id is { } upd)
        {
            id = upd;
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.Asns SET OwnerId = @OwnerId, SupplierId = @SupplierId, WarehouseId = @WarehouseId, SupplierRef = @SupplierRef,
                    ExpectedAt = @ExpectedAt, VehicleRef = @VehicleRef, Notes = @Notes,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id;
                DELETE FROM inbound.AsnLines WHERE AsnId = @id;",
                new { hdr.OwnerId, hdr.SupplierId, hdr.WarehouseId, hdr.SupplierRef, hdr.ExpectedAt, hdr.VehicleRef, hdr.Notes, userId, id },
                cancellationToken: ct));
        }
        else
        {
            id = Guid.NewGuid();
            var prefix = $"ASN-{DateTime.UtcNow:yyyy}-";
            var max = await _db.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT MAX(TRY_CAST(SUBSTRING(AsnNumber, LEN(@p) + 1, 10) AS INT)) FROM inbound.Asns WITH (UPDLOCK, HOLDLOCK) WHERE AsnNumber LIKE @like",
                new { p = prefix, like = prefix + "%" }, cancellationToken: ct)) ?? 0;
            d.AsnNumber = $"{prefix}{max + 1:0000}";
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.Asns (Id, AsnNumber, OwnerId, SupplierId, WarehouseId, SupplierRef, ExpectedAt, VehicleRef, Source, SourceRef,
                    Status, Notes, CreatedAt, CreatedBy)
                VALUES (@id, @no, @OwnerId, @SupplierId, @WarehouseId, @SupplierRef, @ExpectedAt, @VehicleRef, @Source, @SourceRef,
                    'Draft', @Notes, SYSUTCDATETIME(), @userId)",
                new { id, no = d.AsnNumber, hdr.OwnerId, hdr.SupplierId, hdr.WarehouseId, hdr.SupplierRef, hdr.ExpectedAt, hdr.VehicleRef,
                      hdr.Source, hdr.SourceRef, hdr.Notes, userId }, cancellationToken: ct));
        }
        foreach (var l in d.Lines)
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.AsnLines (Id, AsnId, LineNumber, LpnNumber, LpnType, PurchaseOrderLineId, ProductId, UomId, EntryUomId,
                    EntryQuantity, Quantity, LotNumber, ManufactureDate, ExpiryDate, KitProductId, KitGroupNo, KitQuantity, QtyPerKit, CreatedAt, CreatedBy)
                VALUES (NEWID(), @id, @LineNumber, @LpnNumber, @LpnType, @PurchaseOrderLineId, @ProductId, @UomId, @EntryUomId,
                    @EntryQuantity, @Quantity, @LotNumber, @ManufactureDate, @ExpiryDate, @KitProductId, @KitGroupNo, @KitQuantity, @QtyPerKit, SYSUTCDATETIME(), @userId)",
                new
                {
                    id, l.LineNumber, l.LpnNumber, l.LpnType, l.PurchaseOrderLineId, l.ProductId, l.UomId, l.EntryUomId, l.EntryQuantity,
                    l.Quantity, l.LotNumber, ManufactureDate = l.ManufactureDate?.Date, ExpiryDate = l.ExpiryDate?.Date,
                    l.KitProductId, l.KitGroupNo, l.KitQuantity, l.QtyPerKit, userId,
                }, cancellationToken: ct));
        scope.Complete();
        return id;
    }

    public async Task ConfirmAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.Asns SET Status = 'Expected', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND Status = 'Draft' AND EXISTS (SELECT 1 FROM inbound.AsnLines WHERE AsnId = @id)",
            new { id, userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ยืนยันได้เฉพาะ ASN ร่างที่มีรายการแล้ว");
    }

    public async Task CancelAsync(Guid id, string? reason, Guid userId, CancellationToken ct = default)
    {
        var st = await _db.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT Status FROM inbound.Asns WHERE Id = @id", new { id }, cancellationToken: ct));
        if (st is null) throw new InvalidOperationException("ไม่พบ ASN");
        var receipts = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM inbound.ReceivingHeaders WHERE AsnId = @id AND Status <> 'Cancelled'", new { id }, cancellationToken: ct));
        if (receipts > 0) throw new InvalidOperationException("ASN นี้มีใบรับแล้ว ยกเลิกไม่ได้");
        if (st == "Draft")
        {
            await _db.ExecuteAsync(new CommandDefinition(
                "DELETE FROM inbound.Asns WHERE Id = @id AND Status = 'Draft'", new { id }, cancellationToken: ct));
            return;
        }
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new InvalidOperationException("ใส่เหตุผลการยกเลิก (อย่างน้อย 3 ตัวอักษร)");
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.Asns SET Status = 'Cancelled', CloseReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND Status IN ('Expected','Receiving')", new { id, reason = Trim(reason, 500), userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ยกเลิกได้เฉพาะ ASN ที่ยังไม่รับ");
    }

    private sealed class PlCheck
    {
        public Guid PurchaseOrderLineId { get; set; }
        public string PoNumber { get; set; } = "";
        public string PoStatus { get; set; } = "";
        public int LineNumber { get; set; }
        public Guid ProductId { get; set; }
        public string ProductCode { get; set; } = "";
        public Guid UomId { get; set; }
        public string BaseUomCode { get; set; } = "";
        public decimal Ordered { get; set; }
        public decimal PoReceived { get; set; }
        public decimal OverReceivePct { get; set; }
        public decimal OnOtherAsns { get; set; }
        public Guid PurchaseOrderId { get; set; }
        public Guid? KitProductId { get; set; }
        public int? PoKitGroupNo { get; set; }
        public decimal? QtyPerKit { get; set; }
        public bool InScope { get; set; }
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
