using Dapper;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Inventory.Flow;

// Stock ledger (ความเคลื่อนไหว): inventory.StockMovements of the warehouse, one row per movement.
// Internal moves (putaway / move) write a -source and a +destination row; the list shows only the + leg
// (it carries both bins). Balance after = product balance in this warehouse now minus everything after the row,
// computed only for the rows of the page.
internal sealed partial class InventoryFlowRepository
{
    private const string LedgerSelect = @"
SELECT m.Id, m.PerformedAt At,
       CASE m.MovementType WHEN 'Cycle' THEN 'Count' WHEN 'LotSplit' THEN 'Split'
            WHEN 'Move' THEN CASE WHEN md.MoveType = 'replen' THEN 'Replen' ELSE 'Move' END ELSE m.MovementType END Type,
       CASE WHEN m.MovementType IN ('Receive', 'Return', 'KitProduce') THEN 'in' WHEN m.MovementType IN ('Pick', 'KitConsume') THEN 'out'
            WHEN m.MovementType = 'Transfer' THEN CASE WHEN m.QuantityDelta > 0 THEN 'in' ELSE 'out' END
            WHEN m.MovementType IN ('Adjust', 'Cycle') THEN 'adj' ELSE 'int' END Grp,
       m.ReferenceType DocType, m.ReferenceId DocId,
       CASE m.ReferenceType
            WHEN 'ReceivingLine' THEN (SELECT h.ReceivingNumber FROM inbound.ReceivingLines rl JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId WHERE rl.Id = m.ReferenceId)
            WHEN 'ReceivingLineCancellation' THEN (SELECT h.ReceivingNumber FROM inbound.ReceivingLines rl JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId WHERE rl.Id = m.ReferenceId)
            WHEN 'Adjustment' THEN (SELECT a.AdjustmentNumber FROM inventory.Adjustments a WHERE a.Id = m.ReferenceId)
            WHEN 'CycleCountLine' THEN (SELECT c.CountNumber FROM counts.CycleCountLines cl JOIN counts.CycleCounts c ON c.Id = cl.CycleCountId WHERE cl.Id = m.ReferenceId)
            WHEN 'PickTaskLine' THEN (SELECT t.PickNumber FROM outbound.PickTaskLines tl JOIN outbound.PickTasks t ON t.Id = tl.PickTaskId WHERE tl.Id = m.ReferenceId)
            WHEN 'MoveDocLine' THEN md.MoveNumber
            WHEN 'SalesOrderCancel' THEN (SELECT so.SoNumber FROM outbound.SalesOrders so WHERE so.Id = m.ReferenceId)
            WHEN 'KitWorkOrderLine' THEN (SELECT w.WoNumber FROM inventory.KitWorkOrderLines kl JOIN inventory.KitWorkOrders w ON w.Id = kl.WorkOrderId WHERE kl.Id = m.ReferenceId)
            WHEN 'KitWorkOrderOutput' THEN (SELECT w.WoNumber FROM inventory.KitWorkOrderOutputs ko JOIN inventory.KitWorkOrders w ON w.Id = ko.WorkOrderId WHERE ko.Id = m.ReferenceId)
            WHEN 'ReturnReceiptLine' THEN (SELECT rc.ReceiptNumber FROM returns.ReturnReceiptLines rl JOIN returns.ReturnReceipts rc ON rc.Id = rl.ReturnReceiptId WHERE rl.Id = m.ReferenceId)
            ELSE COALESCE((SELECT t.TransferNumber FROM inventory.TransferOrderLines tl JOIN inventory.TransferOrders t ON t.Id = tl.TransferId WHERE tl.Id = m.ReferenceId),
                          (SELECT t.TransferNumber FROM inventory.TransferOrders t WHERE t.Id = m.ReferenceId))
       END Doc,
       s.ProductId, p.Code Sku, p.Name, u.Code Uom, o.Code Owner, lt.LotNumber Lot, pl.PalletNumber Lpn,
       fl.Code [From], tl2.Code [To], m.QuantityDelta Qty, COALESCE(us.FullName, us.Email) [By], m.Notes Note";

    private const string LedgerFrom = @"
FROM inventory.StockMovements m
JOIN master.Locations wl ON wl.Id = COALESCE(m.ToLocationId, m.FromLocationId)
JOIN inventory.Stock s ON s.Id = m.StockId
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
LEFT JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId
LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
LEFT JOIN master.Locations fl ON fl.Id = m.FromLocationId
LEFT JOIN master.Locations tl2 ON tl2.Id = m.ToLocationId
LEFT JOIN security.Users us ON us.Id = m.PerformedBy
LEFT JOIN inventory.MoveDocLines mdl ON m.ReferenceType = 'MoveDocLine' AND mdl.Id = m.ReferenceId
LEFT JOIN inventory.MoveDocs md ON md.Id = mdl.MoveDocId
WHERE wl.WarehouseId = @wh
  AND NOT (m.MovementType IN ('Putaway', 'Move') AND m.QuantityDelta < 0 AND m.FromLocationId IS NOT NULL AND m.ToLocationId IS NOT NULL)";

    // balance of the product in this warehouse right after the movement
    private const string BalanceApply = @"
OUTER APPLY (SELECT (SELECT ISNULL(SUM(st.QuantityOnHand), 0) FROM inventory.Stock st JOIN master.Locations l2 ON l2.Id = st.LocationId
                     WHERE st.ProductId = r.ProductId AND l2.WarehouseId = @wh)
                  - (SELECT ISNULL(SUM(m2.QuantityDelta), 0) FROM inventory.Stock s2
                     JOIN inventory.StockMovements m2 ON m2.StockId = s2.Id AND m2.PerformedAt > r.At
                     JOIN master.Locations l3 ON l3.Id = COALESCE(m2.ToLocationId, m2.FromLocationId)
                     WHERE s2.ProductId = r.ProductId AND l3.WarehouseId = @wh) Bal) b";

    // lean Grp / Type of a movement (no joins except the move doc for Replen)
    private const string LeanGrp = @"CASE WHEN m.MovementType IN ('Receive', 'Return', 'KitProduce') THEN 'in' WHEN m.MovementType IN ('Pick', 'KitConsume') THEN 'out'
            WHEN m.MovementType = 'Transfer' THEN CASE WHEN m.QuantityDelta > 0 THEN 'in' ELSE 'out' END
            WHEN m.MovementType IN ('Adjust', 'Cycle') THEN 'adj' ELSE 'int' END";
    private const string LeanType = @"CASE m.MovementType WHEN 'Cycle' THEN 'Count' WHEN 'LotSplit' THEN 'Split'
            WHEN 'Move' THEN CASE WHEN md.MoveType = 'replen' THEN 'Replen' ELSE 'Move' END ELSE m.MovementType END";

    // movements whose document number matches the search (ReferenceId of each reference type)
    private const string DocHitSql = @"
SELECT x.Id INTO #hd FROM (
  SELECT rl.Id FROM inbound.ReceivingLines rl JOIN inbound.ReceivingHeaders h ON h.Id = rl.ReceivingHeaderId WHERE h.ReceivingNumber LIKE @likeA
  UNION ALL SELECT a.Id FROM inventory.Adjustments a WHERE a.AdjustmentNumber LIKE @likeA
  UNION ALL SELECT cl.Id FROM counts.CycleCountLines cl JOIN counts.CycleCounts c ON c.Id = cl.CycleCountId WHERE c.CountNumber LIKE @likeA
  UNION ALL SELECT tl.Id FROM outbound.PickTaskLines tl JOIN outbound.PickTasks t ON t.Id = tl.PickTaskId WHERE t.PickNumber LIKE @likeA
  UNION ALL SELECT mdl.Id FROM inventory.MoveDocLines mdl JOIN inventory.MoveDocs md ON md.Id = mdl.MoveDocId WHERE md.MoveNumber LIKE @likeA
  UNION ALL SELECT so.Id FROM outbound.SalesOrders so WHERE so.SoNumber LIKE @likeA
  UNION ALL SELECT kl.Id FROM inventory.KitWorkOrderLines kl JOIN inventory.KitWorkOrders w ON w.Id = kl.WorkOrderId WHERE w.WoNumber LIKE @likeA
  UNION ALL SELECT ko.Id FROM inventory.KitWorkOrderOutputs ko JOIN inventory.KitWorkOrders w ON w.Id = ko.WorkOrderId WHERE w.WoNumber LIKE @likeA
  UNION ALL SELECT rl.Id FROM returns.ReturnReceiptLines rl JOIN returns.ReturnReceipts rc ON rc.Id = rl.ReturnReceiptId WHERE rc.ReceiptNumber LIKE @likeA
  UNION ALL SELECT tl.Id FROM inventory.TransferOrderLines tl JOIN inventory.TransferOrders t ON t.Id = tl.TransferId WHERE t.TransferNumber LIKE @likeA
  UNION ALL SELECT t.Id FROM inventory.TransferOrders t WHERE t.TransferNumber LIKE @likeA) x;
SELECT s.Id INTO #hs FROM inventory.Stock s JOIN master.Products p ON p.Id = s.ProductId
LEFT JOIN inventory.Lots lt ON lt.Id = s.LotId LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
WHERE p.Code LIKE @likeA OR p.Name LIKE @like OR lt.LotNumber LIKE @likeA OR pl.PalletNumber = @qa;
SELECT l.Id INTO #hl FROM master.Locations l WHERE l.Code = @qa AND l.WarehouseId = @wh;";

    // Filter, count and page on a lean movement query; documents, names and balances only for the page rows.
    public async Task<FlowPage<LedgerRow>> GetLedgerAsync(Guid warehouseId, FlowFilter f, CancellationToken ct = default)
    {
        var (page, size) = Paging(f);
        var q = Blank(f.Search);
        var owner = Blank(f.Owner);
        var type = Blank(f.Type);
        var tab = f.Tab ?? "all";
        var from = f.RangeDays <= 0 ? Today.AddHours(-7) : Today.AddHours(-7).AddDays(-f.RangeDays);
        var p = new
        {
            wh = warehouseId, from, ownerA = SqlParam.Ansi(owner, 20), q, qa = SqlParam.Ansi(q), like = $"%{q}%", likeA = SqlParam.AnsiLike(q ?? ""),
            type = SqlParam.Ansi(type, 20), tab = SqlParam.Ansi(tab, 10), skip = (page - 1) * size, size,
        };
        var needMd = type is "Move" or "Replen";
        var lean = $@"
FROM inventory.StockMovements m
JOIN master.Locations wl ON wl.Id = COALESCE(m.ToLocationId, m.FromLocationId)
{(owner is null ? "" : "JOIN inventory.Stock s ON s.Id = m.StockId")}
{(needMd ? "LEFT JOIN inventory.MoveDocLines mdl ON m.ReferenceType = 'MoveDocLine' AND mdl.Id = m.ReferenceId LEFT JOIN inventory.MoveDocs md ON md.Id = mdl.MoveDocId" : "")}
WHERE wl.WarehouseId = @wh AND m.PerformedAt >= @from
  AND NOT (m.MovementType IN ('Putaway', 'Move') AND m.QuantityDelta < 0 AND m.FromLocationId IS NOT NULL AND m.ToLocationId IS NOT NULL)
{(owner is null ? "" : "  AND s.OwnerId IN (SELECT Id FROM master.Owners WHERE Code = @ownerA)")}
{(type is null ? "" : needMd ? $"  AND {LeanType} = @type" : $"  AND {LeanType.Replace("CASE WHEN md.MoveType = 'replen' THEN 'Replen' ELSE 'Move' END", "'Move'")} = @type")}
{(q is null ? "" : "  AND (m.StockId IN (SELECT Id FROM #hs) OR m.FromLocationId IN (SELECT Id FROM #hl) OR m.ToLocationId IN (SELECT Id FROM #hl) OR m.ReferenceId IN (SELECT Id FROM #hd))")}";
        var sql = $@"{(q is null ? "" : DocHitSql)}
SELECT g.Grp Status, COUNT(*) Count FROM (SELECT {LeanGrp} Grp {lean}) g GROUP BY g.Grp;
SELECT m.Id, ROW_NUMBER() OVER (ORDER BY m.PerformedAt DESC, m.Id) rn INTO #pg {lean}
  {(tab == "all" ? "" : $"AND {LeanGrp} = @tab")}
ORDER BY m.PerformedAt DESC, m.Id OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;
WITH r AS ({LedgerSelect}, pg.rn {LedgerFrom.Replace("FROM inventory.StockMovements m", "FROM #pg pg JOIN inventory.StockMovements m ON m.Id = pg.Id")})
SELECT r.*, b.Bal FROM r {BalanceApply} ORDER BY r.rn;";
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(sql, p, cancellationToken: ct, commandTimeout: 60));
        var grp = (await m.ReadAsync<(string Status, int Count)>()).ToList();
        var counts = new List<FlowCount> { new("all", grp.Sum(g => g.Count)) };
        counts.AddRange(new[] { "in", "out", "int", "adj" }.Select(k => new FlowCount(k, grp.FirstOrDefault(g => g.Status == k).Count)));
        var rows = (await m.ReadAsync<LedgerRowT>()).ToList();
        var total = counts.FirstOrDefault(c => c.Status == tab)?.Count ?? 0;
        return Page(rows.Select(r => r.Row()).ToList(), total, page, size, counts);
    }

    private sealed class LedgerRowT
    {
        public Guid Id { get; set; } public DateTime At { get; set; } public string Type { get; set; } = ""; public string Grp { get; set; } = "";
        public string? DocType { get; set; } public Guid? DocId { get; set; } public string? Doc { get; set; } public Guid ProductId { get; set; }
        public string Sku { get; set; } = ""; public string Name { get; set; } = ""; public string Uom { get; set; } = ""; public string? Owner { get; set; }
        public string? Lot { get; set; } public string? Lpn { get; set; } public string? From { get; set; } public string? To { get; set; }
        public decimal Qty { get; set; } public string? By { get; set; } public string? Note { get; set; } public decimal? Bal { get; set; } public int Total { get; set; } public long Rn { get; set; }
        public LedgerRow Row() => new()
        {
            Id = Id, At = DateTime.SpecifyKind(At, DateTimeKind.Utc), Type = Type, Grp = Grp, DocType = DocType, DocId = DocId, Doc = Doc ?? DocLabel(DocType),
            ProductId = ProductId, Sku = Sku, Name = Name, Uom = Uom, Owner = Owner, Lot = Lot, Lpn = Lpn, From = From, To = To, Qty = Qty, By = By, Note = Note, Bal = Bal,
        };
    }

    private static string? DocLabel(string? t) => t switch { null => null, "LotSplit" => "แยกล็อต", "Move" => "ย้ายด่วน", "Putaway" => "จัดเก็บ", "LpnSplit" => "แยก LPN", "MoveDocLine" => "ใบย้าย", "Adjustment" => "ปรับสต็อก", _ => t };

    public async Task<LedgerDetail?> GetLedgerRowAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var sql = $@"
WITH r AS ({LedgerSelect} {LedgerFrom} AND m.Id = @id)
SELECT r.*, b.Bal FROM r {BalanceApply};";
        var row = (await _db.QueryAsync<LedgerRowT>(new CommandDefinition(sql, new { wh = warehouseId, id }, cancellationToken: ct))).FirstOrDefault();
        if (row is null) return null;
        // the + leg of an internal move is what the list shows; open its pair too when the id is the - leg
        var near = await _db.QueryAsync<LedgerRowT>(new CommandDefinition($@"
WITH r AS (SELECT TOP 12 * FROM ({LedgerSelect} {LedgerFrom} AND s.ProductId = @pid) x ORDER BY ABS(DATEDIFF(SECOND, x.At, @at)), x.At DESC)
SELECT r.*, b.Bal FROM r {BalanceApply} ORDER BY r.At DESC;", new { wh = warehouseId, pid = row.ProductId, at = row.At }, cancellationToken: ct));
        return new LedgerDetail
        {
            Id = id, Head = row.Row(),
            Near = near.Select(n => new LedgerMini { Id = n.Id, At = DateTime.SpecifyKind(n.At, DateTimeKind.Utc), Type = n.Type, Doc = n.Doc ?? DocLabel(n.DocType), From = n.From, To = n.To, Qty = n.Qty, Bal = n.Bal, By = n.By, Me = n.Id == id }).ToList(),
        };
    }

    private async Task<IEnumerable<LedgerMini>> LpnMovesAsync(Guid warehouseId, Guid palletId, CancellationToken ct)
    {
        var rows = await _db.QueryAsync<LedgerRowT>(new CommandDefinition($@"
SELECT TOP 30 * FROM ({LedgerSelect} {LedgerFrom} AND s.PalletId = @pid) x ORDER BY x.At DESC", new { wh = warehouseId, pid = palletId }, cancellationToken: ct));
        return rows.Select(n => new LedgerMini { Id = n.Id, At = DateTime.SpecifyKind(n.At, DateTimeKind.Utc), Type = n.Type, Doc = n.Doc ?? DocLabel(n.DocType), From = n.From, To = n.To, Qty = n.Qty, By = n.By });
    }
}
