using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Flow;

namespace WMS.DAL.Repositories.Inventory.AdjustDocs;

// /Inventory/Adjust (real): multi-line adjustment documents on inventory.AdjustDocs + Lines (migration 108).
// List + tab counts read IX_AdjustDocs_Wh_Status (WarehouseId, CreatedAt DESC) + per-doc line aggregates via UX_AdjustDocLines_Doc.
// Stock picker reads inventory.Stock through IX_Stock_Location (Locations UQ WarehouseId, Code); the "already on an open
// adjustment" flag seeks IX_AdjustDocLines_Stock. Value = |delta| x Products.CostPrice.
public class AdjListRow
{
    public Guid Id { get; set; } public string No { get; set; } = ""; public string Status { get; set; } = ""; public string Reason { get; set; } = "";
    public string? Owner { get; set; } public string? RefDoc { get; set; } public int Lines { get; set; } public decimal Plus { get; set; } public decimal Minus { get; set; }
    public decimal Value { get; set; } public string? NeedLevel { get; set; } public string? By { get; set; } public DateTime At { get; set; }
    public string? Approver { get; set; } public DateTime? DecidedAt { get; set; }
}

public sealed class AdjHead
{
    public Guid Id { get; set; } public string No { get; set; } = ""; public string Status { get; set; } = "Draft"; public string Reason { get; set; } = "Damaged";
    public Guid OwnerId { get; set; } public string? Owner { get; set; } public string? OwnerName { get; set; }
    public string? RefDoc { get; set; } public string? Notes { get; set; } public decimal TotalValue { get; set; } public string? NeedLevel { get; set; }
    public DateTime At { get; set; } public Guid? CreatedBy { get; set; } public string? By { get; set; }
    public DateTime? SubmittedAt { get; set; } public Guid? SubmittedBy { get; set; } public string? SubmittedByName { get; set; }
    public DateTime? DecidedAt { get; set; } public string? Approver { get; set; } public string? RejectReason { get; set; } public int Files { get; set; }
}

public sealed class AdjLineView
{
    public Guid Id { get; set; } public int LineNo { get; set; } public Guid? StockId { get; set; }
    public Guid LocationId { get; set; } public Guid ProductId { get; set; } public Guid? LotId { get; set; } public Guid? PalletId { get; set; }
    public Guid OwnerId { get; set; } public Guid UomId { get; set; }
    public string Loc { get; set; } = ""; public string Sku { get; set; } = ""; public string Name { get; set; } = ""; public string Uom { get; set; } = "";
    public string? Lot { get; set; } public DateTime? Exp { get; set; } public string? Lpn { get; set; }
    public decimal SystemQty { get; set; } public decimal OnHand { get; set; } public decimal Alloc { get; set; } public decimal Delta { get; set; }
    public string? Notes { get; set; } public decimal Cost { get; set; }
}

public sealed class AdjStockRow
{
    public Guid Id { get; set; } public string Loc { get; set; } = ""; public string? Zone { get; set; } public string Sku { get; set; } = ""; public string Name { get; set; } = "";
    public string Uom { get; set; } = ""; public string? Lot { get; set; } public DateTime? Exp { get; set; } public string? Lpn { get; set; }
    public decimal OnHand { get; set; } public decimal Alloc { get; set; } public string Owner { get; set; } = ""; public decimal Cost { get; set; } public string? OpenDoc { get; set; }
}

public sealed class AdjOwner { public Guid Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; }

public sealed record AdjLineIn(Guid StockId, decimal Delta, string? Notes);

public interface IAdjustDocRepository
{
    Task<FlowPage<AdjListRow>> ListAsync(Guid warehouseId, string tab, string? q, int page, int size, CancellationToken ct = default);
    Task<AdjHead?> GetHeadAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<AdjLineView>> GetLinesAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<AdjStockRow>> StockAsync(Guid warehouseId, Guid ownerId, string? q, Guid? exceptDoc, CancellationToken ct = default);
    Task<IReadOnlyList<AdjOwner>> OwnersAsync(Guid warehouseId, CancellationToken ct = default);
    Task<string> NextNumberAsync(CancellationToken ct = default);
    /// <summary>Insert (when new) or rewrite a Draft/Rejected doc + its lines. Returns the number of lines kept (stock rows of this warehouse + Storer).</summary>
    Task<int> SaveAsync(Guid id, string? no, Guid warehouseId, AdjHead h, IReadOnlyList<AdjLineIn> lines, Guid userId, bool isNew, CancellationToken ct = default);
    Task<bool> SubmitAsync(Guid id, decimal value, string level, Guid userId, CancellationToken ct = default);
    Task<bool> DecideAsync(Guid id, string status, string? reason, Guid userId, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid id, Guid userId, CancellationToken ct = default);
}

public interface IAdjustDocRepositoryFactory { IAdjustDocRepository For(Guid tenantId); }

public sealed class AdjustDocRepositoryFactory : IAdjustDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public AdjustDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IAdjustDocRepository For(Guid tenantId) => new AdjustDocRepository(_cf.CreateConnection(tenantId));
}

internal sealed class AdjustDocRepository : IAdjustDocRepository
{
    private readonly IDbConnection _db;
    public AdjustDocRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct) => new(sql, p, cancellationToken: ct);
    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    // Draft value is live (lines x current cost); submitted docs keep the frozen TotalValue the approval level was based on.
    private const string ListBase = @"
WITH d AS (
    SELECT d.Id, d.AdjustNumber No, d.Status, d.Reason, o.Code Owner, d.RefDoc, d.NeedLevel, d.CreatedAt At,
           COALESCE(cu.FullName, cu.Email) [By], COALESCE(du.FullName, du.Email) Approver, d.DecidedAt,
           ISNULL(a.Lines, 0) Lines, ISNULL(a.Plus, 0) Plus, ISNULL(a.Minus, 0) Minus,
           CASE WHEN d.Status IN ('Draft', 'Rejected') THEN ISNULL(a.Value, 0) ELSE d.TotalValue END Value
    FROM inventory.AdjustDocs d
    JOIN master.Owners o ON o.Id = d.OwnerId
    LEFT JOIN security.Users cu ON cu.Id = d.CreatedBy
    LEFT JOIN security.Users du ON du.Id = d.DecidedBy
    OUTER APPLY (
        SELECT COUNT(*) Lines, SUM(CASE WHEN l.Delta > 0 THEN l.Delta ELSE 0 END) Plus, SUM(CASE WHEN l.Delta < 0 THEN l.Delta ELSE 0 END) Minus,
               SUM(ABS(l.Delta) * ISNULL(p.CostPrice, 0)) Value
        FROM inventory.AdjustDocLines l JOIN master.Products p ON p.Id = l.ProductId WHERE l.AdjustDocId = d.Id) a
    WHERE d.WarehouseId = @wh
      AND (@q IS NULL OR d.AdjustNumber LIKE @like OR d.RefDoc LIKE @like OR o.Code LIKE @like
           OR EXISTS (SELECT 1 FROM inventory.AdjustDocLines l2 JOIN master.Products p2 ON p2.Id = l2.ProductId JOIN master.Locations lo ON lo.Id = l2.LocationId
                      WHERE l2.AdjustDocId = d.Id AND (p2.Code LIKE @like OR lo.Code LIKE @like))))";

    public async Task<FlowPage<AdjListRow>> ListAsync(Guid warehouseId, string tab, string? q, int page, int size, CancellationToken ct = default)
    {
        page = Math.Max(1, page); size = Math.Clamp(size, 1, WMS.DAL.Common.ExportLimit.Max);
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var p = new { wh = warehouseId, q, like = $"%{q}%", tab, skip = (page - 1) * size, size };
        using var m = await _db.QueryMultipleAsync(Cmd(ListBase + @"
SELECT 'all' Status, SUM(CASE WHEN Status <> 'Cancelled' THEN 1 ELSE 0 END) Count FROM d UNION ALL
SELECT 'draft', SUM(CASE WHEN Status = 'Draft' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'wait', SUM(CASE WHEN Status = 'Pending' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'done', SUM(CASE WHEN Status = 'Applied' THEN 1 ELSE 0 END) FROM d UNION ALL
SELECT 'rej', SUM(CASE WHEN Status = 'Rejected' THEN 1 ELSE 0 END) FROM d;
" + ListBase + @"
SELECT d.*, COUNT(*) OVER () TotalRows FROM d
WHERE (@tab = 'all' AND Status <> 'Cancelled') OR (@tab = 'draft' AND Status = 'Draft') OR (@tab = 'wait' AND Status = 'Pending')
   OR (@tab = 'done' AND Status = 'Applied') OR (@tab = 'rej' AND Status = 'Rejected') OR (@tab = 'cancel' AND Status = 'Cancelled')
ORDER BY CASE Status WHEN 'Pending' THEN 0 WHEN 'Rejected' THEN 1 WHEN 'Draft' THEN 2 ELSE 3 END, At DESC
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<ListT>()).ToList();
        var total = rows.FirstOrDefault()?.TotalRows ?? 0;
        foreach (var r in rows) { r.At = Utc(r.At); if (r.DecidedAt is { } x) r.DecidedAt = Utc(x); }
        return new FlowPage<AdjListRow>
        {
            Items = rows.Cast<AdjListRow>().ToList(), Total = total, Page = page, PageSize = size,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)), Counts = counts,
        };
    }
    private sealed class ListT : AdjListRow { public int TotalRows { get; set; } }

    public async Task<AdjHead?> GetHeadAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var h = await _db.QueryFirstOrDefaultAsync<AdjHead>(Cmd(@"
SELECT d.Id, d.AdjustNumber No, d.Status, d.Reason, d.OwnerId, o.Code Owner, o.Name OwnerName, d.RefDoc, d.Notes, d.TotalValue, d.NeedLevel,
       d.CreatedAt At, d.CreatedBy, COALESCE(cu.FullName, cu.Email) [By], d.SubmittedAt, d.SubmittedBy, COALESCE(su.FullName, su.Email) SubmittedByName,
       d.DecidedAt, COALESCE(du.FullName, du.Email) Approver, d.RejectReason,
       (SELECT COUNT(*) FROM documents.Files f WHERE f.EntityType = 'AdjustDoc' AND f.EntityId = CONVERT(NVARCHAR(36), d.Id) AND f.IsArchived = 0) Files
FROM inventory.AdjustDocs d
JOIN master.Owners o ON o.Id = d.OwnerId
LEFT JOIN security.Users cu ON cu.Id = d.CreatedBy
LEFT JOIN security.Users su ON su.Id = d.SubmittedBy
LEFT JOIN security.Users du ON du.Id = d.DecidedBy
WHERE d.Id = @id AND d.WarehouseId = @wh", new { id, wh = warehouseId }, ct));
        if (h is not null)
        {
            h.At = Utc(h.At);
            if (h.SubmittedAt is { } a) h.SubmittedAt = Utc(a);
            if (h.DecidedAt is { } b) h.DecidedAt = Utc(b);
        }
        return h;
    }

    public async Task<IReadOnlyList<AdjLineView>> GetLinesAsync(Guid id, CancellationToken ct = default) =>
        (await _db.QueryAsync<AdjLineView>(Cmd(@"
SELECT l.Id, l.[LineNo], l.StockId, l.LocationId, l.ProductId, l.LotId, l.PalletId, l.OwnerId, l.UomId,
       loc.Code Loc, p.Code Sku, p.Name, u.Code Uom, lot.LotNumber Lot, CAST(lot.ExpiryDate AS DATETIME2) Exp, pal.PalletNumber Lpn,
       l.SystemQty, ISNULL(s.QuantityOnHand, 0) OnHand, ISNULL(s.QuantityAllocated, 0) Alloc, l.Delta, l.Notes, ISNULL(p.CostPrice, 0) Cost
FROM inventory.AdjustDocLines l
JOIN master.Locations loc ON loc.Id = l.LocationId
JOIN master.Products p ON p.Id = l.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
LEFT JOIN inventory.Stock s ON s.Id = l.StockId
LEFT JOIN inventory.Lots lot ON lot.Id = l.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = l.PalletId
WHERE l.AdjustDocId = @id
ORDER BY l.[LineNo]", new { id }, ct))).AsList();

    public async Task<IReadOnlyList<AdjStockRow>> StockAsync(Guid warehouseId, Guid ownerId, string? q, Guid? exceptDoc, CancellationToken ct = default)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        return (await _db.QueryAsync<AdjStockRow>(Cmd(@"
SELECT TOP (80) s.Id, l.Code Loc, z.Code Zone, p.Code Sku, p.Name, u.Code Uom, lot.LotNumber Lot, CAST(lot.ExpiryDate AS DATETIME2) Exp, pal.PalletNumber Lpn,
       s.QuantityOnHand OnHand, s.QuantityAllocated Alloc, o.Code Owner, ISNULL(p.CostPrice, 0) Cost,
       (SELECT TOP (1) d.AdjustNumber FROM inventory.AdjustDocLines al JOIN inventory.AdjustDocs d ON d.Id = al.AdjustDocId
        WHERE al.StockId = s.Id AND d.Status IN ('Draft', 'Pending') AND (@ex IS NULL OR d.Id <> @ex)) OpenDoc
FROM inventory.Stock s
JOIN master.Locations l ON l.Id = s.LocationId
LEFT JOIN master.Zones z ON z.Id = l.ZoneId
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = s.UomId
JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = s.PalletId
WHERE l.WarehouseId = @wh AND s.OwnerId = @owner AND (s.QuantityOnHand > 0 OR @q IS NOT NULL)
  AND (@q IS NULL OR l.Code LIKE @like OR p.Code LIKE @like OR p.Name LIKE @like OR lot.LotNumber LIKE @like OR pal.PalletNumber LIKE @like)
ORDER BY l.Code, p.Code, lot.LotNumber",
            new { wh = warehouseId, owner = ownerId, q, like = $"%{q}%", ex = exceptDoc }, ct))).AsList();
    }

    public async Task<IReadOnlyList<AdjOwner>> OwnersAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<AdjOwner>(Cmd(@"
SELECT o.Id, o.Code, o.Name FROM master.Owners o
WHERE o.IsActive = 1 AND EXISTS (SELECT 1 FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId WHERE s.OwnerId = o.Id AND l.WarehouseId = @wh)
ORDER BY o.Code", new { wh = warehouseId }, ct))).AsList();

    public async Task<string> NextNumberAsync(CancellationToken ct = default)
    {
        var seq = await _db.ExecuteScalarAsync<int>(Cmd("SELECT NEXT VALUE FOR inventory.AdjustDocSeq", null, ct));
        return $"ADJ-{DateTime.UtcNow.AddHours(7):yyMMdd}-{seq % 1000:000}";
    }

    public async Task<int> SaveAsync(Guid id, string? no, Guid warehouseId, AdjHead h, IReadOnlyList<AdjLineIn> lines, Guid userId, bool isNew, CancellationToken ct = default)
    {
        if (_db.State != ConnectionState.Open) (_db as SqlConnection)?.Open();
        using var tx = _db.BeginTransaction();
        var p = new { id, no, wh = warehouseId, h.OwnerId, h.Reason, h.RefDoc, h.Notes, u = userId };
        if (isNew)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO inventory.AdjustDocs (Id, AdjustNumber, WarehouseId, OwnerId, Reason, Status, RefDoc, Notes, CreatedBy, UpdatedBy)
VALUES (@id, @no, @wh, @OwnerId, @Reason, 'Draft', @RefDoc, @Notes, @u, @u)", p, tx, cancellationToken: ct));
        else
        {
            // Rejected docs go back to Draft when the requester edits them; nothing else can be edited.
            var ok = await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE inventory.AdjustDocs SET OwnerId = @OwnerId, Reason = @Reason, RefDoc = @RefDoc, Notes = @Notes, Status = 'Draft',
    NeedLevel = NULL, TotalValue = 0, SubmittedAt = NULL, SubmittedBy = NULL, DecidedAt = NULL, DecidedBy = NULL,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @id AND WarehouseId = @wh AND Status IN ('Draft', 'Rejected')", p, tx, cancellationToken: ct));
            if (ok != 1) { tx.Rollback(); return -1; }
            await _db.ExecuteAsync(new CommandDefinition("DELETE FROM inventory.AdjustDocLines WHERE AdjustDocId = @id", new { id }, tx, cancellationToken: ct));
        }
        var n = 0;
        foreach (var l in lines)
        {
            n += await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO inventory.AdjustDocLines (Id, AdjustDocId, [LineNo], StockId, LocationId, ProductId, LotId, PalletId, OwnerId, UomId, SystemQty, Delta, Notes)
SELECT NEWID(), @id, @no, s.Id, s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId, s.QuantityOnHand, @Delta, @Notes
FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
WHERE s.Id = @StockId AND l.WarehouseId = @wh AND s.OwnerId = @owner",
                new { id, no = n + 1, l.StockId, l.Delta, l.Notes, wh = warehouseId, owner = h.OwnerId }, tx, cancellationToken: ct));
        }
        tx.Commit();
        return n;
    }

    public async Task<bool> SubmitAsync(Guid id, decimal value, string level, Guid userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE inventory.AdjustDocs SET Status = 'Pending', TotalValue = @value, NeedLevel = @level, SubmittedAt = SYSUTCDATETIME(), SubmittedBy = @u,
    RejectReason = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @id AND Status IN ('Draft', 'Rejected')", new { id, value, level, u = userId }, ct)) == 1;

    public async Task<bool> DecideAsync(Guid id, string status, string? reason, Guid userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE inventory.AdjustDocs SET Status = @status, DecidedAt = SYSUTCDATETIME(), DecidedBy = @u, RejectReason = @reason,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @id AND Status = 'Pending'", new { id, status, reason, u = userId }, ct)) == 1;

    public async Task<bool> CancelAsync(Guid id, Guid userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE inventory.AdjustDocs SET Status = 'Cancelled', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @id AND Status IN ('Draft', 'Pending', 'Rejected')", new { id, u = userId }, ct)) == 1;
}
