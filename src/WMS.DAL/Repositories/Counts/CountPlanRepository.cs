using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Flow;

namespace WMS.DAL.Repositories.Counts;

// /Inventory/Counts (real): plan -> count (desktop or scan app) -> recount -> approve, on counts.CycleCounts (+ migration 104).
// Reads: IX_CycleCounts_Warehouse (WarehouseId, StartedAt DESC) INCLUDE Status/DueDate/CountType for list + cards,
// IX_CycleCountLines_CycleCount for lines. Snapshot reads inventory.Stock via Locations (UQ WarehouseId, Code) / Products Code.
// Value = (final - system) x Products.CostPrice. Final qty = RecountQuantity ?? CountedQuantity.
public class CountListRow
{
    public Guid Id { get; set; } public string No { get; set; } = ""; public string Status { get; set; } = ""; public string Type { get; set; } = "";
    public string? Scope { get; set; } public bool Blind { get; set; } public int Round { get; set; } public DateTime? Due { get; set; }
    public DateTime Started { get; set; } public string? By { get; set; } public int Total { get; set; } public int Counted { get; set; }
    public int Recount { get; set; } public int Variance { get; set; } public decimal Net { get; set; } public decimal Value { get; set; } public string? Counters { get; set; }
}

public sealed class CountHead
{
    public Guid Id { get; set; } public string No { get; set; } = ""; public string Status { get; set; } = ""; public string Type { get; set; } = "loc";
    public string? Scope { get; set; } public bool Blind { get; set; } = true; public decimal RecountPct { get; set; } = 2; public decimal RecountMinQty { get; set; } = 1;
    public DateTime? Due { get; set; } public int Round { get; set; } = 1; public string? Notes { get; set; }
    public DateTime Started { get; set; } public string? By { get; set; } public Guid? StartedBy { get; set; }
    public DateTime? CountedAt { get; set; } public string? SubmittedBy { get; set; } public DateTime? AppliedAt { get; set; } public string? ApprovedBy { get; set; }
    public string? CancelReason { get; set; }
}

public sealed class CountLineView
{
    public Guid Id { get; set; } public int LineNo { get; set; } public string Loc { get; set; } = ""; public string Sku { get; set; } = ""; public string Name { get; set; } = "";
    public string Uom { get; set; } = ""; public string? Lot { get; set; } public string? Lpn { get; set; } public decimal Sys { get; set; }
    public decimal? C1 { get; set; } public decimal? C2 { get; set; } public string Status { get; set; } = ""; public bool NeedsRecount { get; set; }
    public string? By1 { get; set; } public string? By2 { get; set; } public Guid? By1Id { get; set; } public Guid? By2Id { get; set; } public decimal Cost { get; set; }
    public Guid ProductId { get; set; } public string? Owner { get; set; }
    public decimal? Final => C2 ?? (Status == "Counted" ? C1 : null);
    public decimal? Diff => Final is { } f ? f - Sys : null;
}

public sealed record CountSnapRow(Guid Id, Guid LocationId, Guid ProductId, Guid? LotId, Guid? PalletId, Guid OwnerId, Guid UomId, decimal QuantityOnHand);

public interface ICountPlanRepository
{
    Task<FlowPage<CountListRow>> ListAsync(Guid warehouseId, string tab, string? q, int page, int size, CancellationToken ct = default);
    Task<CountHead?> GetHeadAsync(Guid warehouseId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<CountLineView>> GetLinesAsync(Guid id, CancellationToken ct = default);
    Task<int> CountForPrefixAsync(string prefix, CancellationToken ct = default);
    Task InsertPlanAsync(Guid id, string no, Guid warehouseId, CountHead h, Guid userId, CancellationToken ct = default);
    Task<bool> UpdatePlanAsync(Guid id, CountHead h, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<CountSnapRow>> SnapshotAsync(Guid warehouseId, string type, string? scope, CancellationToken ct = default);
    Task<bool> StartAsync(Guid id, IReadOnlyList<CountSnapRow> rows, Guid userId, CancellationToken ct = default);
    Task<bool> SaveCountAsync(Guid id, Guid lineId, decimal qty, int round, Guid userId, CancellationToken ct = default);
    Task<int> MarkRecountAsync(Guid id, Guid userId, CancellationToken ct = default, bool all = false);
    Task<IReadOnlyList<string>> ZonesAsync(Guid warehouseId, CancellationToken ct = default);
}

public interface ICountPlanRepositoryFactory { ICountPlanRepository For(Guid tenantId); }

public sealed class CountPlanRepositoryFactory : ICountPlanRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public CountPlanRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ICountPlanRepository For(Guid tenantId) => new CountPlanRepository(_cf.CreateConnection(tenantId));
}

internal sealed class CountPlanRepository : ICountPlanRepository
{
    private readonly IDbConnection _db;
    public CountPlanRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct) => new(sql, p, cancellationToken: ct);

    private const string ListBase = @"
WITH c AS (
    SELECT c.Id, c.CountNumber No, c.Status, c.CountType Type, c.Scope, c.Blind, CONVERT(INT, c.[Round]) [Round], CAST(c.DueDate AS DATETIME2) Due,
           c.StartedAt Started, COALESCE(u.FullName, u.Email) [By],
           ISNULL(a.Total, 0) Total, ISNULL(a.Counted, 0) Counted, ISNULL(a.Recount, 0) Recount, ISNULL(a.Variance, 0) Variance,
           ISNULL(a.Net, 0) Net, ISNULL(a.Value, 0) Value, a.Counters
    FROM counts.CycleCounts c
    LEFT JOIN security.Users u ON u.Id = c.StartedBy
    OUTER APPLY (
        SELECT COUNT(*) Total,
               SUM(CASE WHEN l.LineStatus <> 'Pending' AND (l.NeedsRecount = 0 OR l.RecountQuantity IS NOT NULL) THEN 1 ELSE 0 END) Counted,
               SUM(CASE WHEN l.NeedsRecount = 1 AND l.RecountQuantity IS NULL THEN 1 ELSE 0 END) Recount,
               SUM(CASE WHEN l.LineStatus = 'Counted' AND ISNULL(l.RecountQuantity, l.CountedQuantity) <> l.ExpectedQuantity THEN 1 ELSE 0 END) Variance,
               SUM(CASE WHEN l.LineStatus = 'Counted' THEN ISNULL(l.RecountQuantity, l.CountedQuantity) - l.ExpectedQuantity ELSE 0 END) Net,
               SUM(CASE WHEN l.LineStatus = 'Counted' THEN (ISNULL(l.RecountQuantity, l.CountedQuantity) - l.ExpectedQuantity) * ISNULL(p.CostPrice, 0) ELSE 0 END) Value,
               (SELECT STRING_AGG(n, ', ') FROM (SELECT DISTINCT COALESCE(x.FullName, x.Email) n FROM counts.CycleCountLines y
                    JOIN security.Users x ON x.Id IN (y.CountedBy, y.RecountBy) WHERE y.CycleCountId = c.Id) z) Counters
        FROM counts.CycleCountLines l JOIN master.Products p ON p.Id = l.ProductId
        WHERE l.CycleCountId = c.Id) a
    WHERE c.WarehouseId = @wh AND (@q IS NULL OR c.CountNumber LIKE @like OR c.Scope LIKE @like))";

    public async Task<FlowPage<CountListRow>> ListAsync(Guid warehouseId, string tab, string? q, int page, int size, CancellationToken ct = default)
    {
        page = Math.Max(1, page); size = Math.Clamp(size, 1, 500);
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var p = new { wh = warehouseId, q, like = $"%{q}%", tab, skip = (page - 1) * size, size };
        using var m = await _db.QueryMultipleAsync(Cmd(ListBase + @"
SELECT 'all' Status, SUM(CASE WHEN Status <> 'Cancelled' THEN 1 ELSE 0 END) Count FROM c UNION ALL
SELECT 'plan', SUM(CASE WHEN Status = 'Planned' THEN 1 ELSE 0 END) FROM c UNION ALL
SELECT 'run', SUM(CASE WHEN Status = 'Counting' THEN 1 ELSE 0 END) FROM c UNION ALL
SELECT 'review', SUM(CASE WHEN Status = 'Review' THEN 1 ELSE 0 END) FROM c UNION ALL
SELECT 'done', SUM(CASE WHEN Status = 'Applied' THEN 1 ELSE 0 END) FROM c;
" + ListBase + @"
SELECT c.*, COUNT(*) OVER () TotalRows FROM c
WHERE (@tab = 'all' AND Status <> 'Cancelled') OR (@tab = 'plan' AND Status = 'Planned') OR (@tab = 'run' AND Status = 'Counting')
   OR (@tab = 'review' AND Status = 'Review') OR (@tab = 'done' AND Status = 'Applied') OR (@tab = 'cancel' AND Status = 'Cancelled')
ORDER BY CASE Status WHEN 'Review' THEN 0 WHEN 'Counting' THEN 1 WHEN 'Planned' THEN 2 ELSE 3 END, ISNULL(Due, '9999-12-31'), Started DESC
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", p, ct));
        var counts = (await m.ReadAsync<(string Status, int? Count)>()).Select(c => new FlowCount(c.Status, c.Count ?? 0)).ToList();
        var rows = (await m.ReadAsync<ListT>()).ToList();
        var total = rows.FirstOrDefault()?.TotalRows ?? 0;
        foreach (var r in rows) { r.Started = DateTime.SpecifyKind(r.Started, DateTimeKind.Utc); }
        return new FlowPage<CountListRow>
        {
            Items = rows.Cast<CountListRow>().ToList(), Total = total, Page = page, PageSize = size,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)), Counts = counts,
        };
    }
    private sealed class ListT : CountListRow { public int TotalRows { get; set; } }

    public async Task<CountHead?> GetHeadAsync(Guid warehouseId, Guid id, CancellationToken ct = default)
    {
        var h = await _db.QueryFirstOrDefaultAsync<CountHead>(Cmd(@"
SELECT c.Id, c.CountNumber No, c.Status, c.CountType Type, c.Scope, c.Blind, c.RecountPct, c.RecountMinQty, CAST(c.DueDate AS DATETIME2) Due,
       CONVERT(INT, c.[Round]) [Round], c.Notes, c.StartedAt Started, COALESCE(u.FullName, u.Email) [By], c.StartedBy,
       c.CountedAt, COALESCE(cu.FullName, cu.Email) SubmittedBy, c.AppliedAt, COALESCE(ru.FullName, ru.Email) ApprovedBy, c.CancelReason
FROM counts.CycleCounts c
LEFT JOIN security.Users u ON u.Id = c.StartedBy
LEFT JOIN security.Users cu ON cu.Id = c.CountedBy
LEFT JOIN security.Users ru ON ru.Id = c.ReviewedBy
WHERE c.Id = @id AND c.WarehouseId = @wh", new { id, wh = warehouseId }, ct));
        if (h is not null)
        {
            h.Started = DateTime.SpecifyKind(h.Started, DateTimeKind.Utc);
            if (h.CountedAt is { } a) h.CountedAt = DateTime.SpecifyKind(a, DateTimeKind.Utc);
            if (h.AppliedAt is { } b) h.AppliedAt = DateTime.SpecifyKind(b, DateTimeKind.Utc);
        }
        return h;
    }

    public async Task<IReadOnlyList<CountLineView>> GetLinesAsync(Guid id, CancellationToken ct = default) =>
        (await _db.QueryAsync<CountLineView>(Cmd(@"
SELECT l.Id, l.LineNumber [LineNo], loc.Code Loc, p.Code Sku, p.Name, u.Code Uom, lot.LotNumber Lot, pal.PalletNumber Lpn,
       l.ExpectedQuantity Sys, l.CountedQuantity C1, l.RecountQuantity C2, l.LineStatus Status, l.NeedsRecount,
       COALESCE(u1.FullName, u1.Email) By1, COALESCE(u2.FullName, u2.Email) By2, l.CountedBy By1Id, l.RecountBy By2Id, ISNULL(p.CostPrice, 0) Cost, l.ProductId, ow.Code Owner
FROM counts.CycleCountLines l
JOIN master.Locations loc ON loc.Id = l.LocationId
JOIN master.Products p ON p.Id = l.ProductId
JOIN master.UnitsOfMeasure u ON u.Id = l.UomId
LEFT JOIN master.Owners ow ON ow.Id = l.OwnerId
LEFT JOIN inventory.Lots lot ON lot.Id = l.LotId
LEFT JOIN inventory.Pallets pal ON pal.Id = l.PalletId
LEFT JOIN security.Users u1 ON u1.Id = l.CountedBy
LEFT JOIN security.Users u2 ON u2.Id = l.RecountBy
WHERE l.CycleCountId = @id
ORDER BY loc.Code, p.Code, lot.LotNumber", new { id }, ct))).AsList();

    public Task<int> CountForPrefixAsync(string prefix, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM counts.CycleCounts WHERE CountNumber LIKE @p + '%'", new { p = prefix }, ct));

    public Task InsertPlanAsync(Guid id, string no, Guid warehouseId, CountHead h, Guid userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd(@"
INSERT INTO counts.CycleCounts (Id, CountNumber, WarehouseId, Status, Notes, StartedBy, StartedAt, CountType, Scope, Blind, RecountPct, RecountMinQty, DueDate, CreatedBy, UpdatedBy)
VALUES (@id, @no, @wh, 'Planned', @Notes, @u, SYSUTCDATETIME(), @Type, @Scope, @Blind, @RecountPct, @RecountMinQty, @Due, @u, @u)",
            new { id, no, wh = warehouseId, h.Notes, u = userId, h.Type, h.Scope, h.Blind, h.RecountPct, h.RecountMinQty, Due = h.Due?.Date }, ct));

    public async Task<bool> UpdatePlanAsync(Guid id, CountHead h, Guid userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(@"
UPDATE counts.CycleCounts SET
    CountType = CASE WHEN Status = 'Planned' THEN @Type ELSE CountType END,
    Scope = CASE WHEN Status = 'Planned' THEN @Scope ELSE Scope END,
    Blind = CASE WHEN Status = 'Planned' THEN @Blind ELSE Blind END,
    RecountPct = @RecountPct, RecountMinQty = @RecountMinQty, DueDate = @Due, Notes = @Notes,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @id AND Status IN ('Planned', 'Counting', 'Review')",
            new { id, h.Type, h.Scope, h.Blind, h.RecountPct, h.RecountMinQty, Due = h.Due?.Date, h.Notes, u = userId }, ct)) == 1;

    // loc: location code prefix (comma separated, e.g. "01-02, 01-03") or zone code; sku: SKU codes; abc: velocity class; random: N locations
    public async Task<IReadOnlyList<CountSnapRow>> SnapshotAsync(Guid warehouseId, string type, string? scope, CancellationToken ct = default)
    {
        var parts = (scope ?? "").Split(new[] { ',', ' ', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant()).Distinct().Take(200).ToArray();
        var n = type == "random" && int.TryParse(scope, out var k) ? Math.Clamp(k, 1, 500) : 20;
        const string sel = "SELECT s.Id, s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId, s.QuantityOnHand FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId";
        var sql = type switch
        {
            "sku" => sel + " JOIN master.Products p ON p.Id = s.ProductId WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND p.Code IN @parts",
            "abc" => sel + " JOIN master.Products p ON p.Id = s.ProductId WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0 AND p.VelocityClass IN @parts",
            "random" => sel + @" WHERE s.QuantityOnHand > 0 AND s.LocationId IN (
                    SELECT TOP (@n) x.LocationId FROM (SELECT DISTINCT s2.LocationId FROM inventory.Stock s2 JOIN master.Locations l2 ON l2.Id = s2.LocationId
                    WHERE l2.WarehouseId = @wh AND s2.QuantityOnHand > 0) x ORDER BY NEWID())",
            _ => sel + @" LEFT JOIN master.Zones z ON z.Id = l.ZoneId WHERE l.WarehouseId = @wh AND s.QuantityOnHand > 0
                    AND (EXISTS (SELECT 1 FROM STRING_SPLIT(@csv, ',') v WHERE v.value <> '' AND (l.Code LIKE v.value + '%' OR z.Code = v.value)))",
        };
        return (await _db.QueryAsync<CountSnapRow>(Cmd(sql + " ORDER BY l.Code", new { wh = warehouseId, parts, n, csv = string.Join(',', parts) }, ct))).AsList();
    }

    public async Task<bool> StartAsync(Guid id, IReadOnlyList<CountSnapRow> rows, Guid userId, CancellationToken ct = default)
    {
        if (_db.State != ConnectionState.Open) (_db as SqlConnection)?.Open();
        using var tx = _db.BeginTransaction();
        var ok = await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE counts.CycleCounts SET Status = 'Counting', StartedBy = @u, StartedAt = SYSUTCDATETIME(), [Round] = 1,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @id AND Status = 'Planned'", new { id, u = userId }, tx, cancellationToken: ct)) == 1;
        if (!ok) { tx.Rollback(); return false; }
        await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO counts.CycleCountLines (Id, CycleCountId, LineNumber, StockId, LocationId, ProductId, LotId, PalletId, OwnerId, UomId, ExpectedQuantity, LineStatus, CreatedBy)
VALUES (NEWID(), @cc, @no, @Id, @LocationId, @ProductId, @LotId, @PalletId, @OwnerId, @UomId, @QuantityOnHand, 'Pending', @u)",
            rows.Select((r, i) => new { cc = id, no = i + 1, r.Id, r.LocationId, r.ProductId, r.LotId, r.PalletId, r.OwnerId, r.UomId, r.QuantityOnHand, u = userId }),
            tx, cancellationToken: ct));
        tx.Commit();
        return true;
    }

    public async Task<bool> SaveCountAsync(Guid id, Guid lineId, decimal qty, int round, Guid userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(Cmd(round >= 2 ? @"
UPDATE counts.CycleCountLines SET RecountQuantity = @qty, RecountBy = @u, RecountAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @line AND CycleCountId = @id AND NeedsRecount = 1" : @"
UPDATE counts.CycleCountLines SET CountedQuantity = @qty, LineStatus = 'Counted', CountedBy = @u, CountedAt = SYSUTCDATETIME(),
    Notes = ISNULL(Notes, N'นับ'), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
WHERE Id = @line AND CycleCountId = @id", new { id, line = lineId, qty, u = userId }, ct)) == 1;

    // Lines whose |count - system| is above max(RecountMinQty, RecountPct% of system) go back for a second count.
    public async Task<int> MarkRecountAsync(Guid id, Guid userId, CancellationToken ct = default, bool all = false)
    {
        if (_db.State != ConnectionState.Open) (_db as SqlConnection)?.Open();
        using var tx = _db.BeginTransaction();
        var n = await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE l SET NeedsRecount = 1, RecountQuantity = NULL, RecountBy = NULL, RecountAt = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
FROM counts.CycleCountLines l JOIN counts.CycleCounts c ON c.Id = l.CycleCountId
WHERE l.CycleCountId = @id AND c.Status = 'Review' AND l.LineStatus = 'Counted'
  AND (ABS(ISNULL(l.RecountQuantity, l.CountedQuantity) - l.ExpectedQuantity) > (CASE WHEN c.RecountMinQty > l.ExpectedQuantity * c.RecountPct / 100 THEN c.RecountMinQty ELSE l.ExpectedQuantity * c.RecountPct / 100 END)
       OR (@all = 1 AND ISNULL(l.RecountQuantity, l.CountedQuantity) <> l.ExpectedQuantity))",
            new { id, u = userId, all }, tx, cancellationToken: ct));
        if (n > 0)
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE counts.CycleCounts SET Status = 'Counting', [Round] = CASE WHEN [Round] < 9 THEN [Round] + 1 ELSE [Round] END, CountedAt = NULL, CountedBy = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = Version + 1
WHERE Id = @id AND Status = 'Review'", new { id, u = userId }, tx, cancellationToken: ct));
        tx.Commit();
        return n;
    }

    public async Task<IReadOnlyList<string>> ZonesAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<string>(Cmd("SELECT Code FROM master.Zones WHERE WarehouseId = @wh AND IsActive = 1 ORDER BY Code", new { wh = warehouseId }, ct))).AsList();
}
