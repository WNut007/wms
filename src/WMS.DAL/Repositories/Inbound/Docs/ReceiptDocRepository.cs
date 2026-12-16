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
    Task StampAfterPostAsync(Guid headerId, ReceiptEdit doc, Guid userId, CancellationToken ct = default);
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
    public static readonly string[] Modes = { "PO", "Blind" };
    private readonly IDbConnection _db;
    public ReceiptDocRepository(IDbConnection db) => _db = db;

    private const string ListWhere = @"
        WHERE (@status IS NULL OR h.Status = @status)
          AND (@mode IS NULL OR h.Mode = @mode)
          AND (@ownerId IS NULL OR h.OwnerId = @ownerId)
          AND (@warehouseId IS NULL OR h.WarehouseId = @warehouseId)
          AND (@search IS NULL OR h.ReceivingNumber LIKE @like OR po.PoNumber LIKE @like OR h.VehicleRef LIKE @like
               OR EXISTS (SELECT 1 FROM inbound.ReceivingLines rl JOIN master.Products p ON p.Id = rl.ProductId
                          WHERE rl.ReceivingHeaderId = h.Id AND (p.Code LIKE @like OR rl.LotNumber = @search OR rl.PalletNumber = @search)))";

    private static object ListArgs(ReceiptFilter f, int skip = 0, int take = 50)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return new
        {
            status = string.IsNullOrWhiteSpace(f.Status) ? null : f.Status,
            mode = string.IsNullOrWhiteSpace(f.Mode) ? null : f.Mode,
            ownerId = f.OwnerId, warehouseId = f.WarehouseId, search, like = $"%{search}%", skip, take,
        };
    }

    public async Task<PagedResult<ReceiptListRow>> GetPagedAsync(ReceiptFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, 500);
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) FROM inbound.ReceivingHeaders h LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId {ListWhere};
            SELECT h.Id, h.ReceivingNumber, h.Status, h.Mode, po.PoNumber, o.Code AS OwnerCode, w.Code AS WarehouseCode, h.ReceivedAt,
                   COALESCE(u.FullName, u.Email) AS ReceivedByName, ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.Total, 0) AS TotalBase
            FROM inbound.ReceivingHeaders h
            JOIN master.Warehouses w ON w.Id = h.WarehouseId
            LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId
            LEFT JOIN master.Owners o ON o.Id = COALESCE(h.OwnerId, po.OwnerId)
            LEFT JOIN security.Users u ON u.Id = h.CreatedBy
            OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(rl.ReceivedQuantity) AS Total
                         FROM inbound.ReceivingLines rl WHERE rl.ReceivingHeaderId = h.Id) a
            {ListWhere}
            ORDER BY h.ReceivedAt DESC, h.ReceivingNumber DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", ListArgs(f, (page - 1) * size, size), cancellationToken: ct));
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
        var where = ListWhere.Replace("(@status IS NULL OR h.Status = @status)", "1 = 1");
        var rows = await _db.QueryAsync<InboundStatusCount>(new CommandDefinition(
            $"SELECT h.Status, COUNT(*) AS Count FROM inbound.ReceivingHeaders h LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId {where} GROUP BY h.Status",
            ListArgs(f), cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<ReceiptEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT h.Id, h.ReceivingNumber, h.Status, h.Mode, h.PurchaseOrderId, po.PoNumber, COALESCE(h.OwnerId, po.OwnerId) AS OwnerId,
                   h.WarehouseId, h.ReceivedAt, h.BlindReason, h.VehicleRef, h.Notes, h.CreatedAt, h.CancelReason,
                   COALESCE(u.FullName, u.Email) AS CreatedByName, sp.Code AS SupplierCode, sp.Name AS SupplierName, po.ExternalRef,
                   (SELECT TOP 1 rl.LocationId FROM inbound.ReceivingLines rl WHERE rl.ReceivingHeaderId = h.Id ORDER BY rl.LineNumber) AS DefaultLocationId
            FROM inbound.ReceivingHeaders h
            LEFT JOIN inbound.PurchaseOrders po ON po.Id = h.PurchaseOrderId
            LEFT JOIN master.Owners sp ON sp.Id = po.SupplierId
            LEFT JOIN security.Users u ON u.Id = h.CreatedBy
            WHERE h.Id = @id;
            SELECT rl.Id, rl.LineNumber, rl.PurchaseOrderLineId, pl.LineNumber AS PoLineNumber, rl.ProductId, p.Code AS ProductCode,
                   p.Name AS ProductName, p.TrackingMethod, rl.UomId, bu.Code AS BaseUomCode, rl.EntryUomId, eu.Code AS EntryUomCode,
                   rl.EntryQuantity, rl.ReceivedQuantity, rl.LocationId, l.Code AS LocationCode, rl.LotNumber, rl.ManufactureDate,
                   COALESCE(rl.ExpiryDate, lot.ExpiryDate) AS ExpiryDate, rl.PalletNumber,
                   pl.ExpectedQuantity AS Ordered, pl.ReceivedQuantity AS ReceivedBefore
            FROM inbound.ReceivingLines rl
            JOIN master.Products p ON p.Id = rl.ProductId
            JOIN master.UnitsOfMeasure bu ON bu.Id = rl.UomId
            JOIN master.Locations l ON l.Id = rl.LocationId
            LEFT JOIN master.UnitsOfMeasure eu ON eu.Id = rl.EntryUomId
            LEFT JOIN inbound.PurchaseOrderLines pl ON pl.Id = rl.PurchaseOrderLineId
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
                   l.Status, l.ExpectedLot, l.ExpectedExpiry
            FROM inbound.PurchaseOrderLines l
            JOIN master.Products p ON p.Id = l.ProductId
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
            SELECT p.Id AS ProductId, lv.UomId, u.Code, lv.QtyPerBase, lv.LevelNo, lv.LevelType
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
        Dictionary<Guid, PoReceiveLine> poLines = new();
        if (d.Mode == "PO")
        {
            if (d.PurchaseOrderId is not { } poId) throw new InvalidOperationException("เลือก PO ที่จะรับ");
            po = await GetOpenPoAsync(poId, ct) ?? throw new InvalidOperationException("ไม่พบ PO");
            if (po.Status is not ("Open" or "Receiving")) throw new InvalidOperationException($"PO {po.PoNumber} ไม่ได้อยู่ในสถานะรอรับ");
            d.OwnerId = po.OwnerId;
            d.WarehouseId = po.WarehouseId;
            d.BlindReason = null;
            poLines = (await PoLinesAsync(poId, ct)).ToDictionary(x => x.PurchaseOrderLineId);
        }
        else
        {
            d.PurchaseOrderId = null;
            if (string.IsNullOrWhiteSpace(d.BlindReason)) throw new InvalidOperationException("ใส่เหตุผลที่รับโดยไม่มี PO");
            if (d.OwnerId is null || d.OwnerId == Guid.Empty) throw new InvalidOperationException("เลือกเจ้าของสินค้า (Storer)");
        }
        if (d.WarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังที่รับ");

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
            if (d.Mode == "PO")
            {
                if (l.PurchaseOrderLineId is not { } pl || !poLines.TryGetValue(pl, out var pol))
                    throw new InvalidOperationException($"รายการ {n} ({p.Code}): ไม่อยู่ใน PO นี้");
                if (pol.ProductId != l.ProductId) throw new InvalidOperationException($"รายการ {n}: สินค้าไม่ตรงกับบรรทัด PO");
            }
            else l.PurchaseOrderLineId = null;
            l.LotNumber = Trim(l.LotNumber, 50);
            l.PalletNumber = Trim(l.PalletNumber, 50);
        }

        if (po is not null)
        {
            // over-receive: everything received so far + this receipt, per PO line, within the PO tolerance
            foreach (var g in d.Lines.GroupBy(l => l.PurchaseOrderLineId!.Value))
            {
                var pol = poLines[g.Key];
                var limit = Math.Round(pol.Ordered * (1 + po.OverReceivePct / 100m), 4);
                var after = pol.Received + g.Sum(x => x.ReceivedQuantity);
                if (after > limit)
                    throw new InvalidOperationException(
                        $"{pol.ProductCode}: รับเกิน PO · ค้างรับ {Math.Max(0, pol.Ordered - pol.Received):0.####} {pol.BaseUomCode}" +
                        (po.OverReceivePct > 0 ? $" · ยอมรับเกินได้ {po.OverReceivePct:0.##}%" : " · PO นี้ไม่อนุญาตให้รับเกิน"));
            }
        }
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
            d.VehicleRef, userId,
        };
        if (d.Id is { } upd)
        {
            id = upd;
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingHeaders SET PurchaseOrderId = @PurchaseOrderId, WarehouseId = @WarehouseId, ReceivedAt = @ReceivedAt,
                    Notes = @Notes, Mode = @Mode, BlindReason = @BlindReason, OwnerId = @OwnerId, VehicleRef = @VehicleRef,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id AND Status = 'Draft';
                IF @@ROWCOUNT > 0 DELETE FROM inbound.ReceivingLines WHERE ReceivingHeaderId = @id;",
                new { hdr.PurchaseOrderId, hdr.WarehouseId, hdr.ReceivedAt, hdr.Notes, hdr.Mode, hdr.BlindReason, hdr.OwnerId, hdr.VehicleRef, userId, id },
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
                    BlindReason, OwnerId, VehicleRef, CreatedAt, CreatedBy)
                VALUES (@id, @no, @PurchaseOrderId, @WarehouseId, @ReceivedAt, 'Draft', @Notes, @Mode, @BlindReason, @OwnerId, @VehicleRef,
                    SYSUTCDATETIME(), @userId)",
                new { id, no, hdr.PurchaseOrderId, hdr.WarehouseId, hdr.ReceivedAt, hdr.Notes, hdr.Mode, hdr.BlindReason, hdr.OwnerId, hdr.VehicleRef, userId },
                cancellationToken: ct));
        }
        foreach (var l in d.Lines)
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inbound.ReceivingLines (Id, ReceivingHeaderId, LineNumber, PurchaseOrderLineId, ProductId, UomId, OwnerId, LocationId,
                    ReceivedQuantity, LotNumber, PalletNumber, EntryUomId, EntryQuantity, ManufactureDate, ExpiryDate, CreatedAt, CreatedBy)
                VALUES (NEWID(), @id, @LineNumber, @PurchaseOrderLineId, @ProductId, @UomId, @OwnerId, @LocationId,
                    @ReceivedQuantity, @LotNumber, @PalletNumber, @EntryUomId, @EntryQuantity, @ManufactureDate, @ExpiryDate, SYSUTCDATETIME(), @userId)",
                new
                {
                    id, l.LineNumber, l.PurchaseOrderLineId, l.ProductId, l.UomId, OwnerId = d.OwnerId!.Value, l.LocationId, l.ReceivedQuantity,
                    l.LotNumber, l.PalletNumber, l.EntryUomId, l.EntryQuantity, ManufactureDate = l.ManufactureDate?.Date,
                    ExpiryDate = l.ExpiryDate?.Date, userId,
                }, cancellationToken: ct));
        scope.Complete();
        return id;
    }

    public async Task DeleteDraftAsync(Guid id, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
            IF EXISTS (SELECT 1 FROM inbound.ReceivingHeaders WHERE Id = @id AND Status = 'Draft')
            BEGIN
                DELETE FROM inbound.ReceivingLines WHERE ReceivingHeaderId = @id;
                DELETE FROM inbound.ReceivingHeaders WHERE Id = @id AND Status = 'Draft';
            END", new { id }, cancellationToken: ct));
        if (n == 0) throw new InvalidOperationException("ลบได้เฉพาะใบรับที่เป็นร่าง");
    }

    public async Task StampAfterPostAsync(Guid headerId, ReceiptEdit d, Guid userId, CancellationToken ct = default)
    {
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE inbound.ReceivingHeaders SET Mode = @Mode, BlindReason = @BlindReason, OwnerId = @OwnerId, VehicleRef = @VehicleRef
            WHERE Id = @headerId",
            new { headerId, d.Mode, d.BlindReason, d.OwnerId, d.VehicleRef }, cancellationToken: ct));
        foreach (var l in d.Lines)
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inbound.ReceivingLines SET EntryUomId = @EntryUomId, EntryQuantity = @EntryQuantity,
                    ManufactureDate = @ManufactureDate, ExpiryDate = @ExpiryDate
                WHERE ReceivingHeaderId = @headerId AND LineNumber = @LineNumber",
                new { headerId, l.EntryUomId, l.EntryQuantity, ManufactureDate = l.ManufactureDate?.Date, ExpiryDate = l.ExpiryDate?.Date, l.LineNumber },
                cancellationToken: ct));
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
