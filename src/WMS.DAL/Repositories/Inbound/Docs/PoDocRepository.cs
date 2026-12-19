using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Inventory.TransferDocs;

namespace WMS.DAL.Repositories.Inbound.Docs;

// PO document screen (list -> pane, header + OMS-style grid). Quantities on PO lines are BASE
// units; OrderUomId / OrderQuantity keep the Pack Key unit the user typed.
//
// Lifecycle owned here: Draft (editable, not receivable) -> Open (confirm) -> Receiving / Closed
// (driven by receipts via PurchaseOrderService) ; ShortClosed (close with remaining, reason) ;
// Cancelled (no receipts yet). Draft discard = hard delete (nothing references it).
public interface IPoDocRepository
{
    Task<PagedResult<PoDocListRow>> GetPagedAsync(PoDocFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(PoDocFilter filter, CancellationToken ct = default);
    Task<PoDocEdit?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<PoReceiptRow>> GetReceiptsAsync(Guid poId, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct = default);
    Task<IReadOnlyList<ProductHit>> FindProductsAsync(Guid ownerId, string? search, int take, CancellationToken ct = default);
    // Active BOM of a virtual kit of this Storer: the components to explode into (empty = not a virtual kit).
    Task<IReadOnlyList<KitPartHit>> GetKitPartsAsync(Guid ownerId, Guid kitProductId, CancellationToken ct = default);
    Task<(IReadOnlyList<InboundLookupItem> Owners, IReadOnlyList<InboundLookupItem> Suppliers, IReadOnlyList<InboundLookupItem> Warehouses)> GetLookupsAsync(CancellationToken ct = default);
    // Insert / update. InvalidOperationException carries a Thai message.
    Task<Guid> SaveAsync(PoDocEdit doc, Guid userId, CancellationToken ct = default);
    // Excel import: everything needed to resolve the file's codes in one round trip.
    Task<PoImportRefs> ImportRefsAsync(IEnumerable<string> skus, IEnumerable<string> externalRefs, CancellationToken ct = default);
    Task ConfirmAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task CancelAsync(Guid id, string? reason, Guid userId, CancellationToken ct = default);
    Task ShortCloseAsync(Guid id, string reason, Guid userId, CancellationToken ct = default);
}

public interface IPoDocRepositoryFactory
{
    IPoDocRepository For(Guid tenantId);
}

public sealed class PoDocRepositoryFactory : IPoDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public PoDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IPoDocRepository For(Guid tenantId) => new PoDocRepository(_cf.CreateConnection(tenantId));
}

// Index use: list by Storer/status -> IX_PurchaseOrders_Owner_Status; status only ->
// IX_PurchaseOrders_Status; supplier -> IX_PurchaseOrders_Supplier; search by PO no ->
// IX_PurchaseOrders_PoNumber, by supplier PO no -> IX_PurchaseOrders_ExternalRef; lines per PO ->
// UX_PurchaseOrderLines_Po_LineNumber; receipts per PO -> IX_ReceivingHeaders_PurchaseOrder.
internal sealed class PoDocRepository : IPoDocRepository
{
    public static readonly string[] Sources = { "Manual", "EDI", "Excel", "API" };
    private readonly IDbConnection _db;
    public PoDocRepository(IDbConnection db) => _db = db;

    private const string ListWhere = @"
        WHERE {STATUS}
          AND (@ownerId IS NULL OR po.OwnerId = @ownerId)
          AND (@supplierId IS NULL OR po.SupplierId = @supplierId)
          AND (@warehouseId IS NULL OR po.WarehouseId = @warehouseId)
          AND (@source IS NULL OR po.Source = @source)
          AND (@search IS NULL OR po.PoNumber LIKE @likeA OR po.ExternalRef LIKE @like OR sp.Name LIKE @like OR sp.Code LIKE @likeA
               OR po.Id IN (SELECT Id FROM #hit))";

    // Line-level search matches collected first: an OR of correlated EXISTS made SQL walk every PO's lines
    // (30k POs: 1.3 s per search).
    private const string HitSql = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT DISTINCT l.PurchaseOrderId FROM master.Products p JOIN inbound.PurchaseOrderLines l ON l.ProductId = p.Id WHERE p.Code LIKE @likeA;
";

    private static string Pre(object args) => args.GetType().GetProperty("search")!.GetValue(args) is null ? "" : HitSql;


    private static object ListArgs(PoDocFilter f, int skip = 0, int take = 50)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return new
        {
            status = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, 20),
            ownerId = f.OwnerId, supplierId = f.SupplierId, warehouseId = f.WarehouseId,
            source = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Source) ? null : f.Source, 20),
            search, like = $"%{search}%", likeA = SqlParam.Ansi(search is null ? null : $"%{search}%", 200), skip, take,
        };
    }

    // Only the filters in use reach SQL (see CatchAll); "Pending" is the open-PO tab.
    private static string Where(PoDocFilter f, object args, bool withStatus = true)
    {
        var status = !withStatus || string.IsNullOrWhiteSpace(f.Status) ? "1 = 1"
            : f.Status == "Pending" ? "po.Status IN ('Draft','Open','Receiving')" : "po.Status = @status";
        return CatchAll.Prune(ListWhere.Replace("{STATUS}", status), args);
    }

    public async Task<PagedResult<PoDocListRow>> GetPagedAsync(PoDocFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = ListArgs(f, (page - 1) * size, size);
        var where = Where(f, args);
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"{Pre(args)}
            SELECT COUNT(*) FROM inbound.PurchaseOrders po LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId {where};
            SELECT po.Id, po.PoNumber, po.Status, o.Code AS OwnerCode, sp.Code AS SupplierCode, sp.Name AS SupplierName,
                   w.Code AS WarehouseCode, po.OrderDate, po.ExpectedDate, po.Source, po.ExternalRef, po.CreatedAt,
                   ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.Ordered, 0) AS OrderedBase, ISNULL(a.Received, 0) AS ReceivedBase
            FROM inbound.PurchaseOrders po
            JOIN master.Warehouses w ON w.Id = po.WarehouseId
            LEFT JOIN master.Owners o ON o.Id = po.OwnerId
            LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId
            OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(l.ExpectedQuantity) AS Ordered, SUM(l.ReceivedQuantity) AS Received
                         FROM inbound.PurchaseOrderLines l WHERE l.PurchaseOrderId = po.Id) a
            {where}
            ORDER BY po.CreatedAt DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<PoDocListRow>()).AsList();
        return new PagedResult<PoDocListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size,
            TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<IReadOnlyList<InboundStatusCount>> GetStatusCountsAsync(PoDocFilter f, CancellationToken ct = default)
    {
        var args = ListArgs(f);
        var where = Where(f, args, withStatus: false);
        var rows = await _db.QueryAsync<InboundStatusCount>(new CommandDefinition(
            $"{Pre(args)} SELECT po.Status, COUNT(*) AS Count FROM inbound.PurchaseOrders po LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId {where} GROUP BY po.Status",
            args, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<PoDocEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT po.Id, po.PoNumber, po.Status, po.OwnerId, po.SupplierId, po.WarehouseId, po.OrderDate, po.ExpectedDate,
                   po.ExternalRef, po.Source, po.SourceRef, po.OverReceivePct, po.Notes, po.CloseReason, po.CreatedAt,
                   COALESCE(u.FullName, u.Email) AS CreatedByName, po.UpdatedAt
            FROM inbound.PurchaseOrders po LEFT JOIN security.Users u ON u.Id = po.CreatedBy
            WHERE po.Id = @id;
            SELECT l.Id, l.LineNumber, l.ProductId, p.Code AS ProductCode, p.Name AS ProductName, k.Code AS PackKeyCode,
                   l.UomId, bu.Code AS BaseUomCode, l.OrderUomId, ou.Code AS OrderUomCode, ISNULL(f.Factor, 1) AS OrderFactor,
                   l.OrderQuantity, l.ExpectedQuantity, l.ReceivedQuantity, l.Status, l.ExpectedLot, l.ExpectedExpiry,
                   l.KitProductId, kp.Code AS KitCode, kp.Name AS KitName, l.KitGroupNo, l.KitQuantity, l.QtyPerKit
            FROM inbound.PurchaseOrderLines l
            JOIN master.Products p ON p.Id = l.ProductId
            LEFT JOIN master.Products kp ON kp.Id = l.KitProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = l.UomId
            LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId
            LEFT JOIN master.UnitsOfMeasure ou ON ou.Id = l.OrderUomId
            OUTER APPLY master.tvf_UomFactor(l.ProductId, l.OrderUomId) f
            WHERE l.PurchaseOrderId = @id ORDER BY l.LineNumber;", new { id }, cancellationToken: ct));
        var doc = await multi.ReadSingleOrDefaultAsync<PoDocEdit>();
        if (doc is null) return null;
        doc.Lines = (await multi.ReadAsync<PoDocLine>()).AsList();
        return doc;
    }

    public async Task<IReadOnlyList<PoReceiptRow>> GetReceiptsAsync(Guid poId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<PoReceiptRow>(new CommandDefinition(@"
            SELECT h.Id, h.ReceivingNumber, h.Status, h.ReceivedAt, COALESCE(u.FullName, u.Email) AS ReceivedByName,
                   ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.Total, 0) AS TotalBase, a.Summary
            FROM inbound.ReceivingHeaders h
            LEFT JOIN security.Users u ON u.Id = h.CreatedBy
            OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(rl.ReceivedQuantity) AS Total,
                                STRING_AGG(CONCAT(p.Code, ' ', FORMAT(ISNULL(rl.EntryQuantity, rl.ReceivedQuantity), '0.####'), ' ',
                                                  ISNULL(eu.Code, bu.Code)), ' · ') WITHIN GROUP (ORDER BY rl.LineNumber) AS Summary
                         FROM inbound.ReceivingLines rl
                         JOIN master.Products p ON p.Id = rl.ProductId
                         JOIN master.UnitsOfMeasure bu ON bu.Id = rl.UomId
                         LEFT JOIN master.UnitsOfMeasure eu ON eu.Id = rl.EntryUomId
                         WHERE rl.ReceivingHeaderId = h.Id) a
            WHERE h.PurchaseOrderId = @poId
               OR EXISTS (SELECT 1 FROM inbound.ReceivingLines rl JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
                          WHERE rl.ReceivingHeaderId = h.Id AND pl.PurchaseOrderId = @poId)
            ORDER BY h.ReceivedAt DESC", new { poId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<KitPartHit>> GetKitPartsAsync(Guid ownerId, Guid kitProductId, CancellationToken ct = default) =>
        (await _db.QueryAsync<KitPartHit>(new CommandDefinition(@"
            SELECT c.Id AS ProductId, c.Code, c.Name, k.Code AS PackKeyCode, c.BaseUomId, u.Code AS BaseUomCode, c.TrackingMethod,
                   bl.QtyBase AS QtyPerKit
            FROM master.Products kp
            JOIN master.ProductBoms b ON b.KitProductId = kp.Id AND b.Status = 'Active'
            JOIN master.ProductBomLines bl ON bl.BomId = b.Id
            JOIN master.Products c ON c.Id = bl.ComponentProductId
            JOIN master.UnitsOfMeasure u ON u.Id = c.BaseUomId
            LEFT JOIN master.PackKeys k ON k.Id = c.PackKeyId
            WHERE kp.Id = @kitProductId AND kp.OwnerId = @ownerId AND kp.KitType = 'Virtual'
            ORDER BY bl.LineNumber", new { ownerId, kitProductId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<ProductHit>> FindProductsAsync(Guid ownerId, string? search, int take, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var rows = await _db.QueryAsync<ProductHit>(new CommandDefinition(@"
            SELECT TOP (@take) p.Id AS ProductId, p.Code, p.Name, k.Code AS PackKeyCode, p.BaseUomId, u.Code AS BaseUomCode, p.TrackingMethod, p.KitType,
                   (SELECT TOP 1 b.Barcode FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s) AS MatchedBarcode,
                   (SELECT TOP 1 b.Barcode FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.IsActive = 1 ORDER BY b.IsPrimary DESC, b.Barcode) AS Barcode
            FROM master.Products p
            JOIN master.UnitsOfMeasure u ON u.Id = p.BaseUomId
            LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId
            WHERE p.OwnerId = @ownerId AND p.Status = 'Active'
              AND (@s IS NULL OR p.Code = @s OR p.Code LIKE @like OR p.Name LIKE @like OR p.NameEn LIKE @like
                   OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s))
            ORDER BY CASE WHEN p.Code = @s THEN 0 WHEN EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @s) THEN 0 ELSE 1 END, p.Code",
            new { take = Math.Clamp(take, 1, 200), ownerId, s, like = $"%{s}%" }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<(IReadOnlyList<InboundLookupItem> Owners, IReadOnlyList<InboundLookupItem> Suppliers, IReadOnlyList<InboundLookupItem> Warehouses)> GetLookupsAsync(CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 AND OwnerType IN ('Customer3PL','Self','VMI') ORDER BY Code;
            SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 AND OwnerType IN ('Supplier','VMI') ORDER BY Code;
            SELECT Id, Code, Name FROM master.Warehouses WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct));
        var o = (await multi.ReadAsync<InboundLookupItem>()).AsList();
        var s = (await multi.ReadAsync<InboundLookupItem>()).AsList();
        var w = (await multi.ReadAsync<InboundLookupItem>()).AsList();
        return (o, s, w);
    }

    public async Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct)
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

    public async Task<Guid> SaveAsync(PoDocEdit d, Guid userId, CancellationToken ct = default)
    {
        if (d.OwnerId is null || d.OwnerId == Guid.Empty) throw new InvalidOperationException("เลือกเจ้าของสินค้า (Storer)");
        if (d.SupplierId is null || d.SupplierId == Guid.Empty) throw new InvalidOperationException("เลือกผู้ขาย");
        if (d.WarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังที่รับ");
        if (d.OrderDate is { } od && d.ExpectedDate is { } ed && ed.Date < od.Date)
            throw new InvalidOperationException("วันนัดส่งต้องไม่ก่อนวันที่สั่ง");
        if (d.OverReceivePct < 0 || d.OverReceivePct > 100) throw new InvalidOperationException("ยอมรับเกินต้องอยู่ระหว่าง 0-100%");
        if (!Sources.Contains(d.Source)) d.Source = "Manual";
        if (d.Lines.Count == 0) throw new InvalidOperationException("เพิ่มรายการสั่งซื้ออย่างน้อย 1 รายการ");

        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        Dictionary<Guid, (Guid ProductId, decimal Received)> existing = new();
        if (d.Id is { } existingId)
        {
            var st = await _db.QuerySingleOrDefaultAsync<(string Status, Guid? OwnerId)>(new CommandDefinition(
                "SELECT Status, OwnerId FROM inbound.PurchaseOrders WITH (UPDLOCK) WHERE Id = @existingId", new { existingId }, cancellationToken: ct));
            if (st.Status is null) throw new InvalidOperationException("ไม่พบ PO");
            if (st.Status is not ("Draft" or "Open" or "Receiving")) throw new InvalidOperationException("PO นี้ปิดแล้ว แก้ไขไม่ได้");
            existing = (await _db.QueryAsync<(Guid Id, Guid ProductId, decimal Received)>(new CommandDefinition(
                "SELECT Id, ProductId, ReceivedQuantity FROM inbound.PurchaseOrderLines WITH (UPDLOCK) WHERE PurchaseOrderId = @existingId",
                new { existingId }, cancellationToken: ct))).ToDictionary(x => x.Id, x => (x.ProductId, x.Received));
            if (existing.Values.Any(x => x.Received > 0) && st.OwnerId != d.OwnerId)
                throw new InvalidOperationException("PO มีการรับสินค้าแล้ว เปลี่ยนเจ้าของสินค้าไม่ได้");
        }

        var products = (await _db.QueryAsync<(Guid Id, Guid? OwnerId, Guid BaseUomId, string KitType)>(new CommandDefinition(
            "SELECT Id, OwnerId, BaseUomId, KitType FROM master.Products WHERE Id IN @ids",
            new { ids = d.Lines.Select(l => l.ProductId).Distinct().ToArray() }, cancellationToken: ct))).ToDictionary(x => x.Id);
        var units = (await GetUnitsAsync(d.Lines.Select(l => l.ProductId), ct)).ToLookup(u => u.ProductId);
        var n = 0;
        foreach (var l in d.Lines)
        {
            n++;
            if (!products.TryGetValue(l.ProductId, out var p)) throw new InvalidOperationException($"รายการ {n}: ไม่พบสินค้า");
            if (p.OwnerId != d.OwnerId) throw new InvalidOperationException($"รายการ {n}: สินค้าเป็นของเจ้าของอื่น");
            if (p.KitType == "Virtual") throw new InvalidOperationException($"รายการ {n}: ชุดเสมือนไม่มีสต็อกของตัวเอง ต้องแตกเป็นชิ้นส่วน (เพิ่มรหัสชุดใหม่จากช่องเพิ่มสินค้า)");
            var q = l.OrderQuantity ?? 0m;
            if (q <= 0) throw new InvalidOperationException($"รายการ {n}: ใส่จำนวนมากกว่า 0");
            var unit = units[l.ProductId].FirstOrDefault(u => u.UomId == (l.OrderUomId ?? p.BaseUomId));
            var factor = unit?.QtyPerBase ?? (l.OrderUomId is null || l.OrderUomId == p.BaseUomId ? 1m : 0m);
            if (factor <= 0) throw new InvalidOperationException($"รายการ {n}: หน่วยนี้ไม่อยู่ใน Pack Key ของสินค้า");
            l.ExpectedQuantity = Math.Round(q * factor, 4);
            l.UomId = p.BaseUomId;
            l.OrderUomId ??= p.BaseUomId;
            l.LineNumber = n;
            if (l.Id is { } lid)
            {
                if (!existing.TryGetValue(lid, out var ex)) throw new InvalidOperationException($"รายการ {n}: ไม่พบบรรทัดเดิม");
                if (ex.Received > 0 && ex.ProductId != l.ProductId) throw new InvalidOperationException($"รายการ {n}: รับสินค้าแล้ว เปลี่ยนสินค้าไม่ได้");
                if (l.ExpectedQuantity < ex.Received)
                    throw new InvalidOperationException($"รายการ {n}: จำนวนสั่งต้องไม่น้อยกว่าที่รับแล้ว ({ex.Received:0.####} หน่วยฐาน)");
                l.ReceivedQuantity = ex.Received;
            }
        }
        await KitLines.CheckAsync(_db, d.OwnerId!.Value, d.Lines.Select(l => (l.KitProductId, l.KitGroupNo, l.KitQuantity, l.QtyPerKit, l.ProductId, l.ExpectedQuantity)).ToList(), ct);
        var keep = d.Lines.Where(l => l.Id.HasValue).Select(l => l.Id!.Value).ToHashSet();
        foreach (var (lid, ex) in existing)
            if (!keep.Contains(lid) && ex.Received > 0)
                throw new InvalidOperationException("ลบบรรทัดที่รับสินค้าแล้วไม่ได้");

        var hdr = new
        {
            d.OwnerId, d.SupplierId, d.WarehouseId, OrderDate = d.OrderDate?.Date, ExpectedDate = d.ExpectedDate?.Date,
            ExternalRef = Trim(d.ExternalRef, 50), d.Source, SourceRef = Trim(d.SourceRef, 100), d.OverReceivePct,
            Notes = Trim(d.Notes, 1000), userId,
        };
        Guid id;
        if (d.Id is { } upd)
        {
            id = upd;
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.PurchaseOrders SET OwnerId = @OwnerId, SupplierId = @SupplierId, WarehouseId = @WarehouseId,
                    OrderDate = @OrderDate, ExpectedDate = @ExpectedDate, ExternalRef = @ExternalRef, OverReceivePct = @OverReceivePct,
                    Notes = @Notes, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id",
                new { hdr.OwnerId, hdr.SupplierId, hdr.WarehouseId, hdr.OrderDate, hdr.ExpectedDate, hdr.ExternalRef,
                      hdr.OverReceivePct, hdr.Notes, userId, id }, cancellationToken: ct));
            var drop = existing.Keys.Where(k => !keep.Contains(k)).ToArray();
            if (drop.Length > 0)
                await _db.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM inbound.PurchaseOrderLines WHERE Id IN @drop AND ReceivedQuantity = 0", new { drop }, cancellationToken: ct));
            // free the line numbers before renumbering (UX on PurchaseOrderId + LineNumber)
            await _db.ExecuteAsync(new CommandDefinition(
                "UPDATE inbound.PurchaseOrderLines SET LineNumber = LineNumber + 100000 WHERE PurchaseOrderId = @id", new { id }, cancellationToken: ct));
        }
        else
        {
            id = Guid.NewGuid();
            var prefix = $"PO-{DateTime.UtcNow:yyyy}-";
            var max = await _db.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT MAX(TRY_CAST(SUBSTRING(PoNumber, LEN(@p) + 1, 10) AS INT)) FROM inbound.PurchaseOrders WITH (UPDLOCK, HOLDLOCK) WHERE PoNumber LIKE @like",
                new { p = prefix, like = prefix + "%" }, cancellationToken: ct)) ?? 0;
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.PurchaseOrders (Id, PoNumber, OwnerId, WarehouseId, ExpectedDate, Status, Notes, SupplierId, OrderDate,
                    ExternalRef, Source, SourceRef, OverReceivePct, CreatedAt, CreatedBy)
                VALUES (@id, @no, @OwnerId, @WarehouseId, @ExpectedDate, 'Draft', @Notes, @SupplierId, @OrderDate,
                    @ExternalRef, @Source, @SourceRef, @OverReceivePct, SYSUTCDATETIME(), @userId)",
                new { id, no = $"{prefix}{max + 1:0000}", hdr.OwnerId, hdr.WarehouseId, hdr.ExpectedDate, hdr.Notes, hdr.SupplierId,
                      hdr.OrderDate, hdr.ExternalRef, hdr.Source, hdr.SourceRef, hdr.OverReceivePct, userId }, cancellationToken: ct));
        }

        foreach (var l in d.Lines)
        {
            var status = l.ReceivedQuantity <= 0 ? "Open" : l.ReceivedQuantity >= l.ExpectedQuantity ? "Closed" : "PartiallyReceived";
            var args = new
            {
                id, lid = l.Id, l.LineNumber, l.ProductId, l.UomId, l.ExpectedQuantity, status, l.OrderUomId, l.OrderQuantity,
                ExpectedLot = Trim(l.ExpectedLot, 50), ExpectedExpiry = l.ExpectedExpiry?.Date, userId,
                l.KitProductId, l.KitGroupNo, l.KitQuantity, l.QtyPerKit,
            };
            if (l.Id is not null)
                await _db.ExecuteAsync(new CommandDefinition(@"
                    UPDATE inbound.PurchaseOrderLines SET LineNumber = @LineNumber, ProductId = @ProductId, UomId = @UomId,
                        ExpectedQuantity = @ExpectedQuantity, Status = @status, OrderUomId = @OrderUomId, OrderQuantity = @OrderQuantity,
                        ExpectedLot = @ExpectedLot, ExpectedExpiry = @ExpectedExpiry,
                        KitProductId = @KitProductId, KitGroupNo = @KitGroupNo, KitQuantity = @KitQuantity, QtyPerKit = @QtyPerKit,
                        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                    WHERE Id = @lid AND PurchaseOrderId = @id", args, cancellationToken: ct));
            else
                await _db.ExecuteAsync(new CommandDefinition(@"
                    INSERT INTO inbound.PurchaseOrderLines (Id, PurchaseOrderId, LineNumber, ProductId, UomId, ExpectedQuantity,
                        ReceivedQuantity, Status, OrderUomId, OrderQuantity, ExpectedLot, ExpectedExpiry, CreatedAt, CreatedBy,
                        KitProductId, KitGroupNo, KitQuantity, QtyPerKit)
                    VALUES (NEWID(), @id, @LineNumber, @ProductId, @UomId, @ExpectedQuantity, 0, 'Open', @OrderUomId, @OrderQuantity,
                        @ExpectedLot, @ExpectedExpiry, SYSUTCDATETIME(), @userId, @KitProductId, @KitGroupNo, @KitQuantity, @QtyPerKit)", args, cancellationToken: ct));
        }
        // a quantity edit can complete / reopen a PO that already has receipts
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.PurchaseOrders SET Status =
                CASE WHEN NOT EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines WHERE PurchaseOrderId = @id AND ReceivedQuantity < ExpectedQuantity) THEN 'Closed'
                     ELSE 'Receiving' END
            WHERE Id = @id AND Status IN ('Receiving','Closed')
              AND EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines WHERE PurchaseOrderId = @id AND ReceivedQuantity > 0)",
            new { id }, cancellationToken: ct));
        scope.Complete();
        return id;
    }

    public async Task<PoImportRefs> ImportRefsAsync(IEnumerable<string> skus, IEnumerable<string> externalRefs, CancellationToken ct = default)
    {
        var sk = skus.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var refs = externalRefs.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var r = new PoImportRefs();
        r.Owners = (await _db.QueryAsync<ImportOwner>(new CommandDefinition(
            "SELECT Id, Code, Name, OwnerType FROM master.Owners WHERE IsActive = 1", cancellationToken: ct))).AsList();
        r.Warehouses = (await _db.QueryAsync<InboundLookupItem>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Warehouses WHERE IsActive = 1", cancellationToken: ct))).AsList();
        // chunks of 1,000 codes (SQL Server parameter limit)
        foreach (var chunk in sk.Chunk(1000))
            r.Products.AddRange(await _db.QueryAsync<ImportProduct>(new CommandDefinition(
                "SELECT Id, OwnerId, Code, Name, BaseUomId FROM master.Products WHERE Code IN @chunk", new { chunk }, cancellationToken: ct)));
        r.Units = (await GetUnitsAsync(r.Products.Select(p => p.Id), ct)).ToList();
        foreach (var chunk in refs.Chunk(1000))
            r.Existing.AddRange(await _db.QueryAsync<ImportExistingPo>(new CommandDefinition(
                "SELECT Id, PoNumber, Status, ExternalRef, SupplierId FROM inbound.PurchaseOrders WHERE ExternalRef IN @chunk AND Status <> 'Cancelled'",
                new { chunk }, cancellationToken: ct)));
        return r;
    }

    public async Task ConfirmAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.PurchaseOrders SET Status = 'Open', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND Status = 'Draft'
              AND EXISTS (SELECT 1 FROM inbound.PurchaseOrderLines WHERE PurchaseOrderId = @id)", new { id, userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ยืนยันได้เฉพาะ PO ร่างที่มีรายการแล้ว");
    }

    public async Task CancelAsync(Guid id, string? reason, Guid userId, CancellationToken ct = default)
    {
        var st = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT Status FROM inbound.PurchaseOrders WHERE Id = @id", new { id }, cancellationToken: ct));
        if (st is null) throw new InvalidOperationException("ไม่พบ PO");
        var hasReceipts = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"SELECT COUNT(*) FROM inbound.ReceivingHeaders h WHERE h.Status <> 'Cancelled' AND (h.PurchaseOrderId = @id
                OR EXISTS (SELECT 1 FROM inbound.ReceivingLines rl JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
                           WHERE rl.ReceivingHeaderId = h.Id AND pl.PurchaseOrderId = @id))
              + (SELECT COUNT(*) FROM inbound.AsnLines al JOIN inbound.Asns a ON a.Id = al.AsnId JOIN inbound.PurchaseOrderLines pl ON pl.Id = al.PurchaseOrderLineId
                 WHERE pl.PurchaseOrderId = @id AND a.Status IN ('Draft','Expected','Receiving'))", new { id }, cancellationToken: ct));
        if (hasReceipts > 0) throw new InvalidOperationException("PO มีใบรับหรือ ASN ที่ยังเปิดอยู่ ใช้ \"ปิดแบบขาด\" แทน");
        if (st == "Draft")
        {
            await _db.ExecuteAsync(new CommandDefinition(@"
                DELETE FROM inbound.PurchaseOrderLines WHERE PurchaseOrderId = @id;
                DELETE FROM inbound.PurchaseOrders WHERE Id = @id AND Status = 'Draft';", new { id }, cancellationToken: ct));
            return;
        }
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new InvalidOperationException("ใส่เหตุผลการยกเลิก (อย่างน้อย 3 ตัวอักษร)");
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.PurchaseOrders SET Status = 'Cancelled', CloseReason = @reason,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND Status = 'Open';
            IF @@ROWCOUNT > 0
                UPDATE inbound.PurchaseOrderLines SET Status = 'Cancelled', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE PurchaseOrderId = @id;", new { id, reason = Trim(reason, 500), userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ยกเลิกได้เฉพาะ PO ที่ยังไม่มีการรับ");
    }

    public async Task ShortCloseAsync(Guid id, string reason, Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new InvalidOperationException("ใส่เหตุผลที่ปิดแบบขาด (อย่างน้อย 3 ตัวอักษร)");
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.PurchaseOrders SET Status = 'ShortClosed', CloseReason = @reason,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
            WHERE Id = @id AND Status = 'Receiving';
            IF @@ROWCOUNT > 0
                UPDATE inbound.PurchaseOrderLines SET Status = 'Closed', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
                WHERE PurchaseOrderId = @id AND Status IN ('Open','PartiallyReceived');",
            new { id, reason = Trim(reason, 500), userId }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ปิดแบบขาดได้เฉพาะ PO ที่รับไปบางส่วนแล้ว");
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
