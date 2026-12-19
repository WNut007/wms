using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Inventory.TransferDocs;

// Transfer document screen (list -> pane, header + OMS-style grid + F2 stock picker).
// Workflow transitions (submit / approve / dispatch / receive / cancel / lost) stay in
// TransferOrderService; this repository owns the list, the editor read model, the stock
// picker and saving a Draft (header + lines replace).
public interface ITransferDocRepository
{
    Task<PagedResult<TransferDocListRow>> GetPagedAsync(TransferDocFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<TransferStatusCount>> GetStatusCountsAsync(TransferDocFilter filter, CancellationToken ct = default);
    Task<TransferDocEdit?> GetAsync(Guid id, CancellationToken ct = default);
    Task<(IReadOnlyList<StockPickRow> Rows, IReadOnlyList<ProductUnit> Units)> PickStockAsync(StockPickFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<ProductUnit>> GetUnitsAsync(IEnumerable<Guid> productIds, CancellationToken ct = default);
    Task<IReadOnlyList<TransferLocationItem>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default);
    Task<(IReadOnlyList<TransferLookupItem> Warehouses, IReadOnlyList<TransferLookupItem> Owners)> GetLookupsAsync(CancellationToken ct = default);
    // Insert or update a Draft. InvalidOperationException carries a Thai message.
    Task<Guid> SaveDraftAsync(TransferDocEdit doc, Guid userId, CancellationToken ct = default);
}

public interface ITransferDocRepositoryFactory
{
    ITransferDocRepository For(Guid tenantId);
}

public sealed class TransferDocRepositoryFactory : ITransferDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public TransferDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ITransferDocRepository For(Guid tenantId) => new TransferDocRepository(_cf.CreateConnection(tenantId));
}

// Index use: list by status -> IX_TransferOrders_Status (existing); by Storer ->
// IX_TransferOrders_Owner_Status; per warehouse pair -> IX_TransferOrders_Warehouses (existing).
// Picker: stock by location -> IX_Stock_Location (existing) via Locations.WarehouseId;
// "on other transfers" -> IX_TransferOrderLines_Stock (filtered, covers QtyRequested/TransferId).
internal sealed class TransferDocRepository : ITransferDocRepository
{
    public static readonly string[] Reasons = { "Replenish", "Rebalance", "CustomerOrder", "Other" };
    private static readonly string[] OpenStatuses = { "Draft", "Submitted", "Approved" };

    private readonly IDbConnection _db;
    public TransferDocRepository(IDbConnection db) => _db = db;

    private const string ListWhere = @"
        WHERE (@status IS NULL OR t.Status = @status)
          AND (@ownerId IS NULL OR t.OwnerId = @ownerId)
          AND (@fromId IS NULL OR t.FromWarehouseId = @fromId)
          AND (@toId IS NULL OR t.ToWarehouseId = @toId)
          AND (@search IS NULL OR t.TransferNumber LIKE @likeA OR t.ExternalRef LIKE @like OR t.VehicleRef LIKE @like
               OR t.Id IN (SELECT Id FROM #hit))";

    // Line-level search matches collected first (see SoDocRepository): an OR of correlated EXISTS made SQL walk
    // every document's lines (30k POs: 1.3 s per search).
    private const string HitSql = @"CREATE TABLE #hit (Id UNIQUEIDENTIFIER PRIMARY KEY);
INSERT #hit SELECT DISTINCT l.TransferId FROM master.Products p JOIN inventory.TransferOrderLines l ON l.ProductId = p.Id WHERE p.Code LIKE @likeA;";

    private static string Pre(object args) => args.GetType().GetProperty("search")!.GetValue(args) is null ? "" : HitSql;


    private static object ListArgs(TransferDocFilter f, int skip = 0, int take = 50)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        return new
        {
            status = SqlParam.Ansi(string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, 20),
            ownerId = f.OwnerId, fromId = f.FromWarehouseId, toId = f.ToWarehouseId,
            search, like = $"%{search}%", searchA = SqlParam.Ansi(search, 100), likeA = SqlParam.Ansi(search is null ? null : $"%{search}%", 200), skip, take,
        };
    }

    public async Task<PagedResult<TransferDocListRow>> GetPagedAsync(TransferDocFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = ListArgs(f, (page - 1) * size, size);
        var where = CatchAll.Prune(ListWhere, args); // only the filters in use reach SQL
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"{Pre(args)}
            SELECT COUNT(*) FROM inventory.TransferOrders t {where};
            SELECT t.Id, t.TransferNumber, t.Status, t.Reason, fw.Code AS FromWarehouseCode, tw.Code AS ToWarehouseCode,
                   o.Code AS OwnerCode, t.ShipDate, t.ExpectedDate, t.RequestedAt,
                   COALESCE(u.FullName, u.Email) AS RequestedByName,
                   ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.TotalBase, 0) AS TotalBase
            FROM inventory.TransferOrders t
            JOIN master.Warehouses fw ON fw.Id = t.FromWarehouseId
            JOIN master.Warehouses tw ON tw.Id = t.ToWarehouseId
            LEFT JOIN master.Owners o ON o.Id = t.OwnerId
            LEFT JOIN security.Users u ON u.Id = t.RequestedBy
            OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(l.QtyRequested) AS TotalBase
                         FROM inventory.TransferOrderLines l WHERE l.TransferId = t.Id) a
            {where}
            ORDER BY t.RequestedAt DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<TransferDocListRow>()).AsList();
        return new PagedResult<TransferDocListRow>
        {
            Items = items, Total = total, Page = page, PageSize = size,
            TotalPages = (int)Math.Ceiling(total / (double)size),
        };
    }

    public async Task<IReadOnlyList<TransferStatusCount>> GetStatusCountsAsync(TransferDocFilter f, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<TransferStatusCount>(new CommandDefinition(
            $"{Pre(ListArgs(f))} SELECT t.Status, COUNT(*) AS Count FROM inventory.TransferOrders t {CatchAll.Prune(ListWhere.Replace("(@status IS NULL OR t.Status = @status)", "1 = 1"), ListArgs(f))} GROUP BY t.Status",
            ListArgs(f), cancellationToken: ct));
        return rows.AsList();
    }

    private const string LineSelect = @"
        SELECT l.Id, l.LineNumber, l.StockId, s.StockNo, l.ProductId, p.Code AS ProductCode, p.Name AS ProductName,
               l.OwnerId, l.LotId, lot.LotNumber, lot.ExpiryDate, l.PalletId, pl.PalletNumber,
               l.FromLocationId, fl.Code AS FromLocationCode, l.ToLocationId, tl.Code AS ToLocationCode,
               l.UomId, bu.Code AS BaseUomCode, l.OrderUomId, ou.Code AS OrderUomCode,
               ISNULL(f.Factor, 1) AS OrderFactor, l.OrderQuantity,
               l.QtyRequested, l.QtyDispatched, l.QtyReceived, l.Status, l.Notes
        FROM inventory.TransferOrderLines l
        JOIN master.Products p ON p.Id = l.ProductId
        JOIN master.Locations fl ON fl.Id = l.FromLocationId
        JOIN master.Locations tl ON tl.Id = l.ToLocationId
        JOIN master.UnitsOfMeasure bu ON bu.Id = l.UomId
        LEFT JOIN master.UnitsOfMeasure ou ON ou.Id = l.OrderUomId
        LEFT JOIN inventory.Stock s ON s.Id = l.StockId
        LEFT JOIN inventory.Lots lot ON lot.Id = l.LotId
        LEFT JOIN inventory.Pallets pl ON pl.Id = l.PalletId
        OUTER APPLY master.tvf_UomFactor(l.ProductId, l.OrderUomId) f";

    public async Task<TransferDocEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT t.Id, t.TransferNumber, t.Status, t.FromWarehouseId, t.ToWarehouseId, t.OwnerId, t.Reason,
                   t.ShipDate, t.ExpectedDate, t.VehicleRef, t.ExternalRef, t.Notes, t.RequestedBy, t.RequestedAt,
                   COALESCE(u.FullName, u.Email) AS RequestedByName, t.UpdatedAt, t.CancelReason, t.LossReason
            FROM inventory.TransferOrders t LEFT JOIN security.Users u ON u.Id = t.RequestedBy
            WHERE t.Id = @id;
            {LineSelect}
            WHERE l.TransferId = @id ORDER BY l.LineNumber;", new { id }, cancellationToken: ct));
        var doc = await multi.ReadSingleOrDefaultAsync<TransferDocEdit>();
        if (doc is null) return null;
        doc.Lines = (await multi.ReadAsync<TransferDocLine>()).AsList();
        if (doc.Status == "Draft" && doc.Lines.Count > 0)
        {
            var avail = await AvailableAsync(doc.Lines.Where(l => l.StockId.HasValue).Select(l => l.StockId!.Value), id, ct);
            foreach (var l in doc.Lines)
                if (l.StockId is { } sid && avail.TryGetValue(sid, out var a)) l.Available = a;
        }
        return doc;
    }

    // OnHand - Allocated - qty on other open transfers (Draft/Submitted/Approved), per stock row.
    private async Task<Dictionary<Guid, decimal>> AvailableAsync(IEnumerable<Guid> stockIds, Guid? excludeTransferId, CancellationToken ct, bool lockRows = false)
    {
        var ids = stockIds.Distinct().ToArray();
        if (ids.Length == 0) return new();
        var rows = await _db.QueryAsync<(Guid Id, decimal Avail)>(new CommandDefinition($@"
            SELECT s.Id, s.QuantityOnHand - s.QuantityAllocated
                   - ISNULL((SELECT SUM(l.QtyRequested) FROM inventory.TransferOrderLines l
                             JOIN inventory.TransferOrders t ON t.Id = l.TransferId
                             WHERE l.StockId = s.Id AND t.Status IN @open
                               AND (@ex IS NULL OR t.Id <> @ex)), 0)
            FROM inventory.Stock s {(lockRows ? "WITH (UPDLOCK, HOLDLOCK)" : "")}
            WHERE s.Id IN @ids", new { ids, ex = excludeTransferId, open = OpenStatuses }, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.Avail);
    }

    public async Task<(IReadOnlyList<StockPickRow> Rows, IReadOnlyList<ProductUnit> Units)> PickStockAsync(StockPickFilter f, CancellationToken ct = default)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        long? stockNo = null;
        if (search is not null)
        {
            var digits = search.StartsWith("STK-", StringComparison.OrdinalIgnoreCase) ? search[4..] : search;
            if (long.TryParse(digits, out var n) && search.StartsWith("STK-", StringComparison.OrdinalIgnoreCase)) stockNo = n;
        }
        var loc = string.IsNullOrWhiteSpace(f.Location) ? null : f.Location.Trim();
        var rows = (await _db.QueryAsync<StockPickRow>(new CommandDefinition(@"
            SELECT TOP (@take) * FROM (
            SELECT s.Id AS StockId, s.StockNo, s.ProductId, p.Code AS ProductCode, p.Name AS ProductName, s.OwnerId,
                   s.LocationId, l.Code AS LocationCode, z.Code AS ZoneCode, z.Type AS ZoneType,
                   s.LotId, lot.LotNumber, lot.ExpiryDate, lot.Status AS LotStatus,
                   s.PalletId, pl.PalletNumber, s.UomId, u.Code AS BaseUomCode, k.Code AS PackKeyCode,
                   s.QuantityOnHand AS OnHand, s.QuantityAllocated AS Allocated, ISNULL(tr.Qty, 0) AS OnTransfers,
                   s.QuantityOnHand - s.QuantityAllocated - ISNULL(tr.Qty, 0) AS Available,
                   CASE WHEN lot.Status IS NOT NULL AND lot.Status <> 'Active' THEN lot.Status
                        WHEN lot.ExpiryDate IS NOT NULL AND lot.ExpiryDate < CAST(SYSUTCDATETIME() AS DATE) THEN 'Expired'
                        WHEN l.IsActive = 0 OR l.Status <> 'Active' THEN 'BlockedBin'
                        WHEN z.Type IN ('Quarantine', 'Transit') THEN z.Type
                        ELSE NULL END AS Blocked
            FROM inventory.Stock s
            JOIN master.Locations l ON l.Id = s.LocationId
            LEFT JOIN master.Zones z ON z.Id = l.ZoneId
            JOIN master.Products p ON p.Id = s.ProductId
            JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
            LEFT JOIN master.PackKeys k ON k.Id = p.PackKeyId
            LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
            LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
            OUTER APPLY (SELECT SUM(tl.QtyRequested) AS Qty FROM inventory.TransferOrderLines tl
                         JOIN inventory.TransferOrders t ON t.Id = tl.TransferId
                         WHERE tl.StockId = s.Id AND t.Status IN ('Draft', 'Submitted', 'Approved')
                           AND (@ex IS NULL OR t.Id <> @ex)) tr
            WHERE l.WarehouseId = @wh AND s.OwnerId = @owner AND s.QuantityOnHand > 0
              AND (@zone IS NULL OR l.ZoneId = @zone)
              AND (@loc IS NULL OR l.Code LIKE @locLike)
              AND (@lpnOnly = 0 OR s.PalletId IS NOT NULL)
              AND (@search IS NULL OR s.StockNo = @stockNo OR p.Code LIKE @like OR p.Name LIKE @like OR p.NameEn LIKE @like
                   OR l.Code = @search OR pl.PalletNumber = @search OR lot.LotNumber LIKE @like
                   OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @search))
            ) x
            WHERE (@inclBlocked = 1 OR x.Blocked IS NULL)
            ORDER BY x.ProductCode, CASE WHEN x.ExpiryDate IS NULL THEN 1 ELSE 0 END, x.ExpiryDate, x.LocationCode",
            new
            {
                take = Math.Clamp(f.Take, 1, 500), wh = f.WarehouseId, owner = f.OwnerId, zone = f.ZoneId,
                loc, locLike = $"{loc}%", lpnOnly = f.LpnOnly ? 1 : 0, inclBlocked = f.IncludeBlocked ? 1 : 0,
                search, like = $"%{search}%", stockNo, ex = f.ExcludeTransferId,
            }, cancellationToken: ct))).AsList();
        var units = await GetUnitsAsync(rows.Select(r => r.ProductId), ct);
        return (rows, units);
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

    public async Task<IReadOnlyList<TransferLocationItem>> GetLocationsAsync(Guid warehouseId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<TransferLocationItem>(new CommandDefinition(@"
            SELECT l.Id, l.Code, z.Type AS ZoneType
            FROM master.Locations l LEFT JOIN master.Zones z ON z.Id = l.ZoneId
            WHERE l.WarehouseId = @warehouseId AND l.IsActive = 1 AND l.Status = 'Active'
              AND ISNULL(z.Type, '') NOT IN ('Transit')
            ORDER BY CASE z.Type WHEN 'Receiving' THEN 0 WHEN 'Staging' THEN 1 ELSE 2 END, l.Code",
            new { warehouseId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<(IReadOnlyList<TransferLookupItem> Warehouses, IReadOnlyList<TransferLookupItem> Owners)> GetLookupsAsync(CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT Id, Code, Name FROM master.Warehouses WHERE IsActive = 1 ORDER BY Code;
            SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct));
        var wh = (await multi.ReadAsync<TransferLookupItem>()).AsList();
        var ow = (await multi.ReadAsync<TransferLookupItem>()).AsList();
        return (wh, ow);
    }

    public async Task<Guid> SaveDraftAsync(TransferDocEdit d, Guid userId, CancellationToken ct = default)
    {
        if (d.FromWarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังต้นทาง");
        if (d.ToWarehouseId == Guid.Empty) throw new InvalidOperationException("เลือกคลังปลายทาง");
        if (d.FromWarehouseId == d.ToWarehouseId) throw new InvalidOperationException("คลังต้นทางกับปลายทางต้องไม่ใช่คลังเดียวกัน");
        if (d.OwnerId is null || d.OwnerId == Guid.Empty) throw new InvalidOperationException("เลือกเจ้าของสินค้า (Storer)");
        if (!Reasons.Contains(d.Reason)) throw new InvalidOperationException("เลือกเหตุผลการโอน");
        if (d.ShipDate is { } sd && d.ExpectedDate is { } ed && ed < sd)
            throw new InvalidOperationException("วันคาดว่าถึงต้องไม่ก่อนวันส่ง");
        if (d.Lines.Count == 0) throw new InvalidOperationException("เพิ่มรายการโอนอย่างน้อย 1 รายการ");
        if (d.Lines.Any(l => l.StockId is null)) throw new InvalidOperationException("ทุกรายการต้องเลือกจากแถวสต็อก");

        using var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
            TransactionScopeAsyncFlowOption.Enabled);

        if (d.Id is { } existingId)
        {
            var st = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT Status FROM inventory.TransferOrders WITH (UPDLOCK) WHERE Id = @existingId", new { existingId }, cancellationToken: ct));
            if (st is null) throw new InvalidOperationException("ไม่พบใบโอน");
            if (st != "Draft") throw new InvalidOperationException("แก้ไขได้เฉพาะใบโอนสถานะร่าง");
        }

        // Stock rows picked: must be in the source warehouse, of this Storer, usable.
        var stockIds = d.Lines.Select(l => l.StockId!.Value).Distinct().ToArray();
        var stock = (await _db.QueryAsync<SrcStock>(new CommandDefinition(@"
            SELECT s.Id AS StockId, s.StockNo, s.ProductId, s.OwnerId, s.LocationId, s.LotId, s.PalletId, s.UomId,
                   l.WarehouseId
            FROM inventory.Stock s WITH (UPDLOCK, HOLDLOCK) JOIN master.Locations l ON l.Id = s.LocationId
            WHERE s.Id IN @stockIds", new { stockIds }, cancellationToken: ct))).ToDictionary(r => r.StockId);
        var avail = await AvailableAsync(stockIds, d.Id, ct);
        var units = (await GetUnitsAsync(stock.Values.Select(s => s.ProductId), ct)).ToLookup(u => u.ProductId);
        var toLocs = (await GetLocationsAsync(d.ToWarehouseId, ct)).Select(l => l.Id).ToHashSet();

        var perStock = new Dictionary<Guid, decimal>();
        var n = 0;
        foreach (var l in d.Lines)
        {
            n++;
            if (!stock.TryGetValue(l.StockId!.Value, out var s)) throw new InvalidOperationException($"รายการ {n}: ไม่พบแถวสต็อกนี้แล้ว (อาจถูกย้ายหรือหมด)");
            if (s.WarehouseId != d.FromWarehouseId)
                throw new InvalidOperationException($"รายการ {n}: สต็อกไม่ได้อยู่ในคลังต้นทาง");
            if (s.OwnerId != d.OwnerId) throw new InvalidOperationException($"รายการ {n}: สต็อกเป็นของเจ้าของอื่น");
            if (!toLocs.Contains(l.ToLocationId)) throw new InvalidOperationException($"รายการ {n}: เลือกตำแหน่งรับเข้าที่คลังปลายทาง");
            var orderQty = l.OrderQuantity ?? 0m;
            if (orderQty <= 0) throw new InvalidOperationException($"รายการ {n}: ใส่จำนวนมากกว่า 0");
            var unit = units[s.ProductId].FirstOrDefault(u => u.UomId == (l.OrderUomId ?? s.UomId));
            if (unit is null) throw new InvalidOperationException($"รายการ {n}: หน่วยนี้ไม่อยู่ใน Pack Key ของสินค้า");
            var baseQty = orderQty * unit.QtyPerBase;
            if (baseQty != Math.Round(baseQty, 4)) throw new InvalidOperationException($"รายการ {n}: จำนวนไม่ถูกต้อง");
            l.ProductId = s.ProductId; l.OwnerId = s.OwnerId; l.LotId = s.LotId; l.PalletId = s.PalletId;
            l.FromLocationId = s.LocationId; l.UomId = s.UomId; l.OrderUomId = unit.UomId; l.QtyRequested = baseQty;
            l.LineNumber = n;
            perStock[s.StockId] = perStock.GetValueOrDefault(s.StockId) + baseQty;
        }
        foreach (var (sid, qty) in perStock)
        {
            var a = avail.GetValueOrDefault(sid);
            if (qty > a)
                throw new InvalidOperationException($"STK-{stock[sid].StockNo:000000}: โอนได้สูงสุด {a:0.####} แต่ใส่ {qty:0.####} (หน่วยฐาน)");
        }

        Guid id;
        var hdr = new
        {
            d.FromWarehouseId, d.ToWarehouseId, d.OwnerId, d.Reason, ShipDate = d.ShipDate?.Date, ExpectedDate = d.ExpectedDate?.Date,
            VehicleRef = Trim(d.VehicleRef, 100), ExternalRef = Trim(d.ExternalRef, 50), Notes = Trim(d.Notes, 500), userId,
        };
        if (d.Id is { } upd)
        {
            id = upd;
            await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE inventory.TransferOrders SET FromWarehouseId = @FromWarehouseId, ToWarehouseId = @ToWarehouseId,
                    OwnerId = @OwnerId, Reason = @Reason, ShipDate = @ShipDate, ExpectedDate = @ExpectedDate,
                    VehicleRef = @VehicleRef, ExternalRef = @ExternalRef, Notes = @Notes,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id AND Status = 'Draft';
                DELETE FROM inventory.TransferOrderLines WHERE TransferId = @id;",
                new { hdr.FromWarehouseId, hdr.ToWarehouseId, hdr.OwnerId, hdr.Reason, hdr.ShipDate, hdr.ExpectedDate,
                      hdr.VehicleRef, hdr.ExternalRef, hdr.Notes, userId, id }, cancellationToken: ct));
        }
        else
        {
            id = Guid.NewGuid();
            var prefix = $"TRN-{DateTime.UtcNow:yyyyMMdd}-";
            var count = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM inventory.TransferOrders WITH (UPDLOCK, HOLDLOCK) WHERE TransferNumber LIKE @p",
                new { p = prefix + "%" }, cancellationToken: ct));
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inventory.TransferOrders (Id, TransferNumber, FromWarehouseId, ToWarehouseId, Status, Reason, Notes,
                    RequestedBy, RequestedAt, OwnerId, ShipDate, ExpectedDate, VehicleRef, ExternalRef, CreatedAt, CreatedBy)
                VALUES (@id, @no, @FromWarehouseId, @ToWarehouseId, 'Draft', @Reason, @Notes,
                    @userId, SYSUTCDATETIME(), @OwnerId, @ShipDate, @ExpectedDate, @VehicleRef, @ExternalRef, SYSUTCDATETIME(), @userId)",
                new { id, no = $"{prefix}{count + 1:0000}", hdr.FromWarehouseId, hdr.ToWarehouseId, hdr.Reason, hdr.Notes, userId,
                      hdr.OwnerId, hdr.ShipDate, hdr.ExpectedDate, hdr.VehicleRef, hdr.ExternalRef }, cancellationToken: ct));
        }

        foreach (var l in d.Lines)
        {
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO inventory.TransferOrderLines (Id, TransferId, LineNumber, ProductId, OwnerId, UomId, LotId, PalletId,
                    FromLocationId, ToLocationId, QtyRequested, Status, Notes, StockId, OrderUomId, OrderQuantity, CreatedAt, CreatedBy)
                VALUES (NEWID(), @id, @LineNumber, @ProductId, @OwnerId, @UomId, @LotId, @PalletId,
                    @FromLocationId, @ToLocationId, @QtyRequested, 'Pending', @Notes, @StockId, @OrderUomId, @OrderQuantity, SYSUTCDATETIME(), @userId)",
                new { id, l.LineNumber, l.ProductId, l.OwnerId, l.UomId, l.LotId, l.PalletId, l.FromLocationId, l.ToLocationId,
                      l.QtyRequested, Notes = Trim(l.Notes, 500), l.StockId, l.OrderUomId, l.OrderQuantity, userId }, cancellationToken: ct));
        }
        scope.Complete();
        return id;
    }

    private sealed class SrcStock
    {
        public Guid StockId { get; set; }
        public long? StockNo { get; set; }
        public Guid ProductId { get; set; }
        public Guid OwnerId { get; set; }
        public Guid LocationId { get; set; }
        public Guid? LotId { get; set; }
        public Guid? PalletId { get; set; }
        public Guid UomId { get; set; }
        public Guid WarehouseId { get; set; }
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
