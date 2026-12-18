using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Inventory.Flow;

// Move documents (ใบย้ายสต็อก, migration 082). Writes only the document; the stock itself moves when a
// line is confirmed (IStockMoveService, ReferenceType 'MoveDocLine').
internal sealed partial class InventoryFlowRepository
{
    private static readonly string[] OpenTransfer = { "Draft", "Submitted", "Approved" };

    // available of a balance record = OnHand - Allocated - open move lines (other docs) - open transfer lines
    private const string AvailExpr = @"s.QuantityOnHand - s.QuantityAllocated
        - ISNULL((SELECT SUM(x.Quantity) FROM inventory.MoveDocLines x WHERE x.FromStockId = s.Id AND x.Status = 'Open' AND (@ex IS NULL OR x.MoveDocId <> @ex)), 0)
        - ISNULL((SELECT SUM(tl.QtyRequested) FROM inventory.TransferOrderLines tl JOIN inventory.TransferOrders t ON t.Id = tl.TransferId
                  WHERE tl.StockId = s.Id AND t.Status IN ('Draft', 'Submitted', 'Approved')), 0)";

    private static TransactionScope Tx() => new(TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);

    public async Task<FlowPage<MoveListRow>> GetMovesAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default)
    {
        var (page, size) = Paging(f);
        var q = Blank(f.Search);
        var p = new { wh = warehouseId, q, like = $"%{q}%", type = Blank(f.Type), tab = f.Tab ?? "all", today = Today.AddHours(-7), skip = (page - 1) * size, size };
        const string baseSql = @"
WITH d AS (
    SELECT d.Id, d.MoveNumber No, d.MoveType Type, d.Status, d.Reason, d.Priority Prio, d.CreatedAt Created, d.DoneAt Done,
           COALESCE(u.FullName, u.Email) Who, ln.Lines, ln.Qty, ln.FromLoc [From], ln.ToLoc [To]
    FROM inventory.MoveDocs d
    LEFT JOIN security.Users u ON u.Id = d.AssignedTo
    OUTER APPLY (SELECT COUNT(*) Lines, SUM(l.Quantity) Qty,
                        CASE WHEN COUNT(DISTINCT l.FromLocationId) = 1 THEN MIN(fl.Code) ELSE CONVERT(NVARCHAR(10), COUNT(DISTINCT l.FromLocationId)) + N' ช่อง' END FromLoc,
                        CASE WHEN COUNT(DISTINCT l.ToLocationId) = 1 THEN MIN(tl.Code) ELSE CONVERT(NVARCHAR(10), COUNT(DISTINCT l.ToLocationId)) + N' ช่อง' END ToLoc
                 FROM inventory.MoveDocLines l JOIN master.Locations fl ON fl.Id = l.FromLocationId JOIN master.Locations tl ON tl.Id = l.ToLocationId
                 WHERE l.MoveDocId = d.Id) ln
    WHERE d.WarehouseId = @wh AND (@type IS NULL OR d.MoveType = @type)
      AND (@q IS NULL OR d.MoveNumber LIKE @like OR u.FullName LIKE @like OR d.Reason LIKE @like
           OR EXISTS (SELECT 1 FROM inventory.MoveDocLines l JOIN master.Locations a ON a.Id = l.FromLocationId JOIN master.Locations b ON b.Id = l.ToLocationId
                      LEFT JOIN master.Products pr ON pr.Id = l.ProductId
                      WHERE l.MoveDocId = d.Id AND (a.Code = @q OR b.Code = @q OR pr.Code LIKE @like))))";
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(baseSql + @"
SELECT 'all' Status, COUNT(*) Count FROM d UNION ALL
SELECT 'open', SUM(CASE WHEN Status = 'Open' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'doing', SUM(CASE WHEN Status = 'Doing' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'replen', SUM(CASE WHEN Type = 'replen' AND Status IN ('Open', 'Doing') THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'done', SUM(CASE WHEN Status = 'Done' AND Done >= @today THEN 1 ELSE 0 END) FROM d;
" + baseSql + @"
SELECT d.*, COUNT(*) OVER () Total FROM d
WHERE @tab = 'all' OR (@tab = 'open' AND Status = 'Open') OR (@tab = 'doing' AND Status = 'Doing')
   OR (@tab = 'replen' AND Type = 'replen' AND Status IN ('Open', 'Doing')) OR (@tab = 'done' AND Status = 'Done' AND Done >= @today)
ORDER BY CASE WHEN Status IN ('Open', 'Doing') THEN 0 ELSE 1 END, Prio, Created DESC
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, cancellationToken: ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<MoveListRowT>()).ToList();
        return Page(rows.Select(r => r.Row()).ToList(), rows.FirstOrDefault()?.Total ?? 0, page, size, counts);
    }

    private sealed class MoveListRowT
    {
        public Guid Id { get; set; } public string No { get; set; } = ""; public string Type { get; set; } = ""; public string Status { get; set; } = "";
        public string? Reason { get; set; } public int Prio { get; set; } public DateTime Created { get; set; } public DateTime? Done { get; set; }
        public string? Who { get; set; } public int? Lines { get; set; } public decimal? Qty { get; set; } public string? From { get; set; } public string? To { get; set; } public int Total { get; set; }
        public MoveListRow Row() => new()
        {
            Id = Id, No = No, Type = Type, Status = Status, Reason = Reason, Prio = Prio, Created = DateTime.SpecifyKind(Created, DateTimeKind.Utc),
            Done = Done is { } d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null, Who = Who, Lines = Lines ?? 0, Qty = Qty ?? 0, From = From, To = To,
        };
    }

    public async Task<MoveDetail?> GetMoveAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT d.MoveNumber Code, d.MoveType Type, d.Status, d.Reason, d.AssignedTo WhoId, COALESCE(u.FullName, u.Email) Who, d.Priority Prio,
       d.CreatedAt Created, d.DoneAt Done, COALESCE(c.FullName, c.Email) [By], COALESCE(db.FullName, db.Email) DoneBy, d.Notes Note,
       d.ScanRequired Scan, d.CancelReason
FROM inventory.MoveDocs d
LEFT JOIN security.Users u ON u.Id = d.AssignedTo
LEFT JOIN security.Users c ON c.Id = d.CreatedBy
LEFT JOIN security.Users db ON db.Id = d.DoneBy
WHERE d.Id = @ex AND d.WarehouseId = @wh;

SELECT l.Id, l.[LineNo] No, l.FromStockId StockId, l.PalletId, s.StockNo, fl.Code [From], p.Code Sku, p.Name, u.Code Uom,
       lt.LotNumber Lot, COALESCE(pl.PalletNumber, spl.PalletNumber) Lpn, l.Quantity Qty, tl.Code [To], l.DoneQty Done, l.Status,
       CASE WHEN l.PalletId IS NOT NULL THEN ISNULL((SELECT SUM(x.QuantityOnHand) FROM inventory.Stock x WHERE x.PalletId = l.PalletId), 0)
            WHEN s.Id IS NULL THEN 0 ELSE " + AvailExpr + @" END Avail
FROM inventory.MoveDocLines l
JOIN master.Locations fl ON fl.Id = l.FromLocationId
JOIN master.Locations tl ON tl.Id = l.ToLocationId
LEFT JOIN inventory.Stock s ON s.Id = l.FromStockId
LEFT JOIN master.Products p ON p.Id = l.ProductId
LEFT JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
LEFT JOIN inventory.Pallets pl ON pl.Id = l.PalletId
LEFT JOIN inventory.Pallets spl ON spl.Id = s.PalletId
WHERE l.MoveDocId = @ex
ORDER BY l.[LineNo];", new { ex = id, wh = warehouseId }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<MoveHead>();
        if (head is null) return null;
        head.Created = DateTime.SpecifyKind(head.Created, DateTimeKind.Utc);
        if (head.Done is { } dd) head.Done = DateTime.SpecifyKind(dd, DateTimeKind.Utc);
        var lines = (await m.ReadAsync<MoveLineRow>()).ToList();
        foreach (var l in lines.Where(l => l.PalletId is not null)) { l.Sku ??= "ทั้ง LPN"; l.Name ??= ""; }
        return new MoveDetail { Id = id, Head = head, Lines = lines };
    }

    public async Task<IReadOnlyList<MovePickRow>> PickAsync(Guid warehouseId, string? search, bool lpn, Guid? excludeMoveId, CancellationToken ct = default)
    {
        var q = Blank(search);
        long? stockNo = q is not null && q.StartsWith("STK-", StringComparison.OrdinalIgnoreCase) && long.TryParse(q[4..], out var n) ? n : null;
        var p = new { wh = warehouseId, q, like = $"%{q}%", stockNo, ex = excludeMoveId };
        if (lpn)
            return (await _db.QueryAsync<MovePickRow>(new CommandDefinition(@"
SELECT TOP 200 pl.Id PalletId, pl.PalletNumber Lpn, l.Code [From], z.Code Zone, o.Code Owner, s.Skus, s.Qty Avail,
       CASE WHEN pl.Status IN ('Hold', 'Damaged') THEN pl.Status
            WHEN EXISTS (SELECT 1 FROM inventory.MoveDocLines x WHERE x.PalletId = pl.Id AND x.Status = 'Open' AND (@ex IS NULL OR x.MoveDocId <> @ex)) THEN 'OnMove'
            WHEN s.Alloc > 0 THEN 'Allocated' END Blocked,
       CASE WHEN s.Skus = 1 THEN s.Sku END Sku, CASE WHEN s.Skus = 1 THEN s.Name END Name
FROM inventory.Pallets pl
JOIN master.Locations l ON l.Id = pl.LocationId
LEFT JOIN master.Zones z ON z.Id = l.ZoneId
LEFT JOIN master.Owners o ON o.Id = pl.OwnerId
CROSS APPLY (SELECT SUM(st.QuantityOnHand) Qty, SUM(st.QuantityAllocated) Alloc, COUNT(DISTINCT st.ProductId) Skus, MIN(pr.Code) Sku, MIN(pr.Name) Name
             FROM inventory.Stock st JOIN master.Products pr ON pr.Id = st.ProductId WHERE st.PalletId = pl.Id AND st.QuantityOnHand > 0) s
WHERE pl.WarehouseId = @wh AND s.Qty > 0
  AND (@q IS NULL OR pl.PalletNumber LIKE @like OR l.Code LIKE @like OR s.Sku LIKE @like)
ORDER BY l.Code, pl.PalletNumber", p, cancellationToken: ct))).AsList();
        return (await _db.QueryAsync<MovePickRow>(new CommandDefinition(@"
SELECT TOP 200 * FROM (
SELECT s.Id StockId, s.StockNo, l.Code [From], z.Code Zone, p.Code Sku, p.Name, u.Code Uom, lt.LotNumber Lot, CAST(lt.ExpiryDate AS DATETIME2) Exp,
       pl.PalletNumber Lpn, o.Code Owner, 1 Skus, " + AvailExpr + @" Avail,
       CASE WHEN pl.Status IN ('Hold', 'Damaged') THEN 'LpnHold' WHEN l.IsActive = 0 OR l.Status <> 'Active' THEN 'BlockedBin' END Blocked
FROM master.Locations l
JOIN inventory.Stock s ON s.LocationId = l.Id
LEFT JOIN master.Zones z ON z.Id = l.ZoneId
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0
  AND (@q IS NULL OR s.StockNo = @stockNo OR p.Code LIKE @like OR p.Name LIKE @like OR l.Code LIKE @like OR lt.LotNumber LIKE @like OR pl.PalletNumber = @q
       OR EXISTS (SELECT 1 FROM master.ProductBarcodes b WHERE b.ProductId = p.Id AND b.Barcode = @q))) x
ORDER BY x.Sku, CASE WHEN x.Exp IS NULL THEN 1 ELSE 0 END, x.Exp, x.[From]", p, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<MoveUserPick>> GetUsersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<MoveUserPick>(new CommandDefinition(
            "SELECT Id, COALESCE(FullName, Email) Name FROM security.Users WHERE IsActive = 1 ORDER BY COALESCE(FullName, Email)", cancellationToken: ct))).AsList();

    public Task<Guid?> FindLocationAsync(Guid warehouseId, string code, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT Id FROM master.Locations WHERE WarehouseId = @wh AND Code = @code", new { wh = warehouseId, code = code.Trim() }, cancellationToken: ct));

    public async Task<Guid> SaveMoveAsync(Guid warehouseId, Guid? id, MoveHead head, IReadOnlyList<MoveLineRow> lines, Guid? userId, CancellationToken ct = default)
    {
        if (head.Type is not ("item" or "lpn" or "replen" or "consol")) throw new ArgumentException("ชนิดใบย้ายไม่ถูกต้อง");
        if (lines.Count == 0) throw new ArgumentException("ใส่รายการที่จะย้ายอย่างน้อย 1 รายการ");
        if (id is { } existing)
        {
            var st = await _db.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT Status FROM inventory.MoveDocs WHERE Id = @id AND WarehouseId = @wh", new { id = existing, wh = warehouseId }, cancellationToken: ct))
                ?? throw new ArgumentException("ไม่พบใบย้าย");
            if (st != "Open") throw new InvalidOperationException("แก้ได้เฉพาะใบย้ายที่ยังไม่เริ่มย้าย");
        }

        // resolve every line: source (balance record or LPN), destination bin, available
        var resolved = new List<(Guid? Stock, Guid? Pallet, Guid? Product, Guid From, Guid To, decimal Qty)>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var no = i + 1;
            if (string.IsNullOrWhiteSpace(l.To)) throw new ArgumentException($"แถว {no}: ใส่ตำแหน่งปลายทาง");
            var to = await FindLocationAsync(warehouseId, l.To, ct) ?? throw new ArgumentException($"แถว {no}: ไม่พบตำแหน่ง {l.To} ในคลังนี้");
            if (l.PalletId is { } pid)
            {
                var src = await _db.QueryFirstOrDefaultAsync<(Guid? Loc, decimal Qty, string Status)>(new CommandDefinition(@"
SELECT pl.LocationId Loc, ISNULL((SELECT SUM(x.QuantityOnHand) FROM inventory.Stock x WHERE x.PalletId = pl.Id), 0) Qty, pl.Status
FROM inventory.Pallets pl WHERE pl.Id = @pid AND pl.WarehouseId = @wh", new { pid, wh = warehouseId }, cancellationToken: ct));
                if (src.Loc is null) throw new ArgumentException($"แถว {no}: ไม่พบ LPN ในคลังนี้");
                if (src.Loc == to) throw new ArgumentException($"แถว {no}: ปลายทางเป็นช่องเดิม");
                var busy = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM inventory.MoveDocLines WHERE PalletId = @pid AND Status = 'Open' AND (@ex IS NULL OR MoveDocId <> @ex)",
                    new { pid, ex = id }, cancellationToken: ct));
                if (busy > 0) throw new ArgumentException($"แถว {no}: LPN นี้อยู่ในใบย้ายอื่นที่ยังไม่เสร็จ");
                resolved.Add((null, pid, null, src.Loc.Value, to, Math.Max(src.Qty, 1)));
            }
            else if (l.StockId is { } sid)
            {
                var src = await _db.QueryFirstOrDefaultAsync<(Guid Loc, Guid Product, decimal Avail)>(new CommandDefinition(@"
SELECT s.LocationId Loc, s.ProductId Product, " + AvailExpr + @" Avail
FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId WHERE s.Id = @sid AND l.WarehouseId = @wh",
                    new { sid, wh = warehouseId, ex = id }, cancellationToken: ct));
                if (src.Loc == Guid.Empty) throw new ArgumentException($"แถว {no}: ไม่พบสต็อกต้นทาง");
                if (src.Loc == to) throw new ArgumentException($"แถว {no}: ปลายทางเป็นช่องเดิม");
                if (l.Qty <= 0) throw new ArgumentException($"แถว {no}: จำนวนต้องมากกว่า 0");
                if (l.Qty > src.Avail) throw new ArgumentException($"แถว {no}: ย้ายได้ไม่เกิน {src.Avail:#,0.##} (หักที่จองและใบย้าย / ใบโอนอื่นแล้ว)");
                resolved.Add((sid, null, src.Product, src.Loc, to, l.Qty));
            }
            else throw new ArgumentException($"แถว {no}: เลือกสต็อกหรือ LPN ที่จะย้าย (F2)");
        }

        using var tx = Tx();
        var docId = id ?? Guid.NewGuid();
        if (id is null)
        {
            var seq = await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT NEXT VALUE FOR inventory.MoveDocSeq", cancellationToken: ct));
            var number = $"MV-{Today:yyMMdd}-{seq % 1000:000}";
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM inventory.MoveDocs WHERE MoveNumber = @number", new { number }, cancellationToken: ct)) > 0)
                number = $"MV-{Today:yyMMdd}-{seq:0000}";
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.MoveDocs (Id, MoveNumber, WarehouseId, MoveType, Status, Reason, Priority, AssignedTo, ScanRequired, Notes, CreatedBy)
VALUES (@docId, @number, @wh, @Type, 'Open', @Reason, @Prio, @WhoId, @Scan, @Note, @userId)",
                new { docId, number, wh = warehouseId, head.Type, Reason = Blank(head.Reason), Prio = Math.Clamp(head.Prio, 1, 3), head.WhoId, head.Scan, Note = Blank(head.Note), userId }, cancellationToken: ct));
        }
        else
        {
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.MoveDocs SET MoveType = @Type, Reason = @Reason, Priority = @Prio, AssignedTo = @WhoId, ScanRequired = @Scan, Notes = @Note,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @docId AND (MoveType <> @Type OR ISNULL(Reason, N'') <> ISNULL(@Reason, N'') OR Priority <> @Prio OR ISNULL(AssignedTo, '00000000-0000-0000-0000-000000000000') <> ISNULL(@WhoId, '00000000-0000-0000-0000-000000000000')
       OR ScanRequired <> @Scan OR ISNULL(Notes, N'') <> ISNULL(@Note, N''))",
                new { docId, head.Type, Reason = Blank(head.Reason), Prio = Math.Clamp(head.Prio, 1, 3), head.WhoId, head.Scan, Note = Blank(head.Note), userId }, cancellationToken: ct));
            await _db.ExecuteAsync(new CommandDefinition("DELETE FROM inventory.MoveDocLines WHERE MoveDocId = @docId", new { docId }, cancellationToken: ct));
        }
        var k = 0;
        foreach (var r in resolved)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT inventory.MoveDocLines (Id, MoveDocId, [LineNo], FromStockId, PalletId, ProductId, FromLocationId, ToLocationId, Quantity)
VALUES (@lid, @docId, @no, @Stock, @Pallet, @Product, @From, @To, @Qty)",
                new { lid = Guid.NewGuid(), docId, no = ++k, r.Stock, r.Pallet, r.Product, r.From, r.To, r.Qty }, cancellationToken: ct));
        tx.Complete();
        return docId;
    }

    public async Task<IReadOnlyList<MoveLineWork>> GetOpenLinesAsync(Guid warehouseId, Guid id, CancellationToken ct = default) =>
        (await _db.QueryAsync<MoveLineWork>(new CommandDefinition(@"
SELECT l.Id, l.FromStockId, l.PalletId, l.ToLocationId, l.Quantity, d.MoveType, d.MoveNumber
FROM inventory.MoveDocLines l JOIN inventory.MoveDocs d ON d.Id = l.MoveDocId
WHERE d.Id = @id AND d.WarehouseId = @wh AND d.Status IN ('Open', 'Doing') AND l.Status = 'Open'
ORDER BY l.[LineNo]", new { id, wh = warehouseId }, cancellationToken: ct))).AsList();

    public Task MarkLineDoneAsync(Guid lineId, decimal qty, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.MoveDocLines SET Status = 'Done', DoneQty = @qty, DoneAt = SYSUTCDATETIME(), DoneBy = @userId WHERE Id = @lineId AND Status = 'Open';
UPDATE d SET Status = 'Doing', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
FROM inventory.MoveDocs d JOIN inventory.MoveDocLines l ON l.MoveDocId = d.Id WHERE l.Id = @lineId AND d.Status = 'Open';",
            new { lineId, qty, userId }, cancellationToken: ct));

    public async Task<string> FinishMoveAsync(Guid id, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<string>(new CommandDefinition(@"
UPDATE inventory.MoveDocs SET Status = 'Done', DoneAt = SYSUTCDATETIME(), DoneBy = @userId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND Status IN ('Open', 'Doing') AND NOT EXISTS (SELECT 1 FROM inventory.MoveDocLines WHERE MoveDocId = @id AND Status = 'Open');
SELECT Status FROM inventory.MoveDocs WHERE Id = @id;", new { id, userId }, cancellationToken: ct)) ?? "";

    public async Task<bool> CancelMoveAsync(Guid warehouseId, Guid id, string reason, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.MoveDocLines SET Status = 'Cancelled' WHERE MoveDocId = @id AND Status = 'Open'
    AND EXISTS (SELECT 1 FROM inventory.MoveDocs WHERE Id = @id AND WarehouseId = @wh AND Status IN ('Open', 'Doing'));
UPDATE inventory.MoveDocs SET Status = CASE WHEN EXISTS (SELECT 1 FROM inventory.MoveDocLines WHERE MoveDocId = @id AND Status = 'Done') THEN 'Done' ELSE 'Cancelled' END,
       CancelReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE Id = @id AND WarehouseId = @wh AND Status IN ('Open', 'Doing');", new { id, wh = warehouseId, reason, userId }, cancellationToken: ct)) > 0;

    public async Task<bool> SetMoveStatusAsync(Guid warehouseId, Guid id, string from, string to, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            "UPDATE inventory.MoveDocs SET Status = @to, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId WHERE Id = @id AND WarehouseId = @wh AND Status = @from",
            new { id, wh = warehouseId, from, to, userId }, cancellationToken: ct)) > 0;
}
