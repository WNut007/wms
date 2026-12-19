using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Allocation / Picking strategies (outbound.Strategies + StrategyAssignments, migration 20261216_045).
// Strategies are tenant-wide records; assignments are per warehouse, and every warehouse-scoped read
// filters by WarehouseId.
public interface IStrategyRepository
{
    Task<IReadOnlyList<StrategyRow>> ListAsync(string kind, Guid warehouseId, string? search, CancellationToken ct = default);
    Task<StrategyRow?> GetAsync(Guid id, Guid warehouseId, CancellationToken ct = default);
    Task<IReadOnlyList<StrategyAssignmentRow>> GetAssignmentsAsync(Guid strategyId, Guid warehouseId, CancellationToken ct = default);
    // All assignments of one kind in a warehouse, with the strategy's settings (resolver input).
    Task<IReadOnlyList<StrategyBinding>> GetBindingsAsync(string kind, Guid warehouseId, CancellationToken ct = default);
    Task<StrategyBinding?> GetBindingByIdAsync(Guid strategyId, CancellationToken ct = default);
    Task<bool> CodeExistsAsync(string kind, string code, Guid? exceptId, CancellationToken ct = default);
    // Insert/update the strategy and replace its assignments in this warehouse (one transaction).
    Task<Guid> SaveAsync(StrategyRow s, Guid warehouseId, IReadOnlyList<StrategyAssignmentRow> use, Guid? userId, CancellationToken ct = default, bool moveDefault = false);
    Task<IReadOnlyList<StrategyJobRow>> GetJobsAsync(Guid strategyId, string kind, int top, CancellationToken ct = default);
    Task<StrategyLookups> GetLookupsAsync(CancellationToken ct = default);
    Task<Guid?> FindProductAsync(string code, CancellationToken ct = default);
    Task<Guid?> FindCategoryAsync(string code, CancellationToken ct = default);
    // Storer + channel of a sales order (channel through the OMS fulfillment order; null for manual SOs).
    Task<(Guid? OwnerId, Guid? ChannelId)> GetOrderScopeAsync(Guid salesOrderId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, Guid?>> GetProductCategoriesAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);
}

public interface IStrategyRepositoryFactory { IStrategyRepository For(Guid tenantId); }

public sealed class StrategyRepositoryFactory : IStrategyRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public StrategyRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IStrategyRepository For(Guid tenantId) => new StrategyRepository(_cf.CreateConnection(tenantId));
}

public sealed class StrategyRow
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "alloc";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Note { get; set; }
    public bool IsActive { get; set; } = true;
    public string SettingsJson { get; set; } = "{}";
    public int Version { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
    // this warehouse
    public int Uses { get; set; }
    public bool IsDefault { get; set; }
    public string? UseText { get; set; }
}

public sealed class StrategyAssignmentRow
{
    public Guid Id { get; set; }
    public Guid StrategyId { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseCode { get; set; }
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public Guid? ChannelId { get; set; }
    public string? ChannelCode { get; set; }
    public Guid? ProductId { get; set; }
    public string? ProductCode { get; set; }
    public Guid? CategoryId { get; set; }
    public string? CategoryCode { get; set; }
    // owner and/or channel, product, category, none = warehouse default
    public bool IsWarehouseDefault => OwnerId is null && ChannelId is null && ProductId is null && CategoryId is null;
}

// One assignment row + its strategy (for resolving which strategy a job uses).
public sealed class StrategyBinding
{
    public Guid StrategyId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
    public string SettingsJson { get; set; } = "{}";
    public Guid? OwnerId { get; set; }
    public Guid? ChannelId { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? CategoryId { get; set; }
}

public sealed class StrategyJobRow
{
    public string Kind { get; set; } = "";     // round | rule | pick
    public Guid Id { get; set; }
    public string No { get; set; } = "";
    public string? Name { get; set; }
    public DateTime? At { get; set; }
    public string? Status { get; set; }
    public int A { get; set; }
    public int B { get; set; }
    public int C { get; set; }
}

public sealed class StrategyLookupItem
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string? Name { get; set; }
}

public sealed class StrategyLookups
{
    public List<StrategyLookupItem> Owners { get; set; } = new();
    public List<StrategyLookupItem> Channels { get; set; } = new();
    public List<StrategyLookupItem> Categories { get; set; } = new();
}

internal sealed class StrategyRepository : IStrategyRepository
{
    private readonly IDbConnection _db;
    public StrategyRepository(IDbConnection db) => _db = db;

    // Seek on UX_Strategies_Kind_Code; assignment counts per strategy seek IX_StrategyAssignments_Strategy.
    public async Task<IReadOnlyList<StrategyRow>> ListAsync(string kind, Guid warehouseId, string? search, CancellationToken ct = default)
    {
        var rows = (await _db.QueryAsync<StrategyRow>(new CommandDefinition(@"
SELECT s.Id, s.Kind, s.Code, s.Name, s.Note, s.IsActive, s.SettingsJson, s.Version, s.CreatedAt, s.UpdatedAt,
       COALESCE(u.FullName, u.Email) AS UpdatedByName,
       (SELECT COUNT(*) FROM outbound.StrategyAssignments a WHERE a.StrategyId = s.Id AND a.WarehouseId = @warehouseId
            AND NOT (a.OwnerId IS NULL AND a.ChannelId IS NULL AND a.ProductId IS NULL AND a.CategoryId IS NULL)) AS Uses,
       CAST(CASE WHEN EXISTS (SELECT 1 FROM outbound.StrategyAssignments a WHERE a.StrategyId = s.Id AND a.WarehouseId = @warehouseId
            AND a.OwnerId IS NULL AND a.ChannelId IS NULL AND a.ProductId IS NULL AND a.CategoryId IS NULL) THEN 1 ELSE 0 END AS BIT) AS IsDefault,
       (SELECT STRING_AGG(CAST(CONCAT_WS(' + ', 'Storer ' + o.Code, N'ช่องทาง ' + ch.Code, p.Code, N'หมวด ' + c.Code) AS NVARCHAR(MAX)), ', ')
          FROM outbound.StrategyAssignments a
          LEFT JOIN master.Owners o ON o.Id = a.OwnerId LEFT JOIN master.Channels ch ON ch.Id = a.ChannelId
          LEFT JOIN master.Products p ON p.Id = a.ProductId LEFT JOIN master.ProductCategories c ON c.Id = a.CategoryId
         WHERE a.StrategyId = s.Id AND a.WarehouseId = @warehouseId
           AND NOT (a.OwnerId IS NULL AND a.ChannelId IS NULL AND a.ProductId IS NULL AND a.CategoryId IS NULL)) AS UseText
FROM outbound.Strategies s
LEFT JOIN security.Users u ON u.Id = COALESCE(s.UpdatedBy, s.CreatedBy)
WHERE s.Kind = @kind
  AND (@q IS NULL OR s.Code LIKE '%' + @q + '%' OR s.Name LIKE '%' + @q + '%')
ORDER BY s.Code;",
            new { kind, warehouseId, q = string.IsNullOrWhiteSpace(search) ? null : search.Trim() }, cancellationToken: ct))).AsList();
        return rows;
    }

    public async Task<StrategyRow?> GetAsync(Guid id, Guid warehouseId, CancellationToken ct = default)
    {
        var kind = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT Kind FROM outbound.Strategies WHERE Id = @id", new { id }, cancellationToken: ct));
        if (kind is null) return null;
        return (await ListAsync(kind, warehouseId, null, ct)).FirstOrDefault(r => r.Id == id);
    }

    public async Task<IReadOnlyList<StrategyAssignmentRow>> GetAssignmentsAsync(Guid strategyId, Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StrategyAssignmentRow>(new CommandDefinition(@"
SELECT a.Id, a.StrategyId, a.WarehouseId, w.Code AS WarehouseCode, a.OwnerId, o.Code AS OwnerCode, a.ChannelId, ch.Code AS ChannelCode,
       a.ProductId, p.Code AS ProductCode, a.CategoryId, c.Code AS CategoryCode
FROM outbound.StrategyAssignments a
JOIN master.Warehouses w ON w.Id = a.WarehouseId
LEFT JOIN master.Owners o ON o.Id = a.OwnerId LEFT JOIN master.Channels ch ON ch.Id = a.ChannelId
LEFT JOIN master.Products p ON p.Id = a.ProductId LEFT JOIN master.ProductCategories c ON c.Id = a.CategoryId
WHERE a.StrategyId = @strategyId AND a.WarehouseId = @warehouseId
ORDER BY CASE WHEN a.ProductId IS NOT NULL THEN 0 WHEN a.CategoryId IS NOT NULL THEN 1 ELSE 2 END, o.Code, ch.Code;",
            new { strategyId, warehouseId }, cancellationToken: ct))).AsList();

    // Leading columns of UX_StrategyAssignments_Scope (Kind, WarehouseId).
    public async Task<IReadOnlyList<StrategyBinding>> GetBindingsAsync(string kind, Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<StrategyBinding>(new CommandDefinition(@"
SELECT s.Id AS StrategyId, s.Code, s.Name, s.IsActive, s.SettingsJson, a.OwnerId, a.ChannelId, a.ProductId, a.CategoryId
FROM outbound.StrategyAssignments a
JOIN outbound.Strategies s ON s.Id = a.StrategyId
WHERE a.Kind = @kind AND a.WarehouseId = @warehouseId;", new { kind, warehouseId }, cancellationToken: ct))).AsList();

    public Task<StrategyBinding?> GetBindingByIdAsync(Guid strategyId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<StrategyBinding?>(new CommandDefinition(@"
SELECT Id AS StrategyId, Code, Name, IsActive, SettingsJson FROM outbound.Strategies WHERE Id = @strategyId;",
            new { strategyId }, cancellationToken: ct));

    public async Task<bool> CodeExistsAsync(string kind, string code, Guid? exceptId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM outbound.Strategies WHERE Kind = @kind AND Code = @code AND (@exceptId IS NULL OR Id <> @exceptId)",
            new { kind, code, exceptId }, cancellationToken: ct)) > 0;

    public async Task<Guid> SaveAsync(StrategyRow s, Guid warehouseId, IReadOnlyList<StrategyAssignmentRow> use, Guid? userId, CancellationToken ct = default, bool moveDefault = false)
    {
        // Audited table: no INSERT .. OUTPUT, the Id is made here.
        var id = s.Id == Guid.Empty ? Guid.NewGuid() : s.Id;
        var ambient = Transaction.Current is not null;
        if (!ambient && _db.State != ConnectionState.Open) _db.Open();
        using var tx = ambient ? null : _db.BeginTransaction();
        if (s.Id == Guid.Empty)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO outbound.Strategies (Id, Kind, Code, Name, Note, IsActive, SettingsJson, CreatedBy)
VALUES (@id, @Kind, @Code, @Name, @Note, @IsActive, @SettingsJson, @userId);",
                new { id, s.Kind, s.Code, s.Name, s.Note, s.IsActive, s.SettingsJson, userId }, tx, cancellationToken: ct));
        else
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE outbound.Strategies SET Name = @Name, Note = @Note, IsActive = @IsActive, SettingsJson = @SettingsJson,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
WHERE Id = @id AND Kind = @Kind;", new { id, s.Kind, s.Name, s.Note, s.IsActive, s.SettingsJson, userId }, tx, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบกลยุทธ์นี้");
        }
        if (moveDefault)
            // The warehouse default moves to this strategy: one default per kind per warehouse.
            await _db.ExecuteAsync(new CommandDefinition(@"
DELETE FROM outbound.StrategyAssignments
WHERE Kind = @Kind AND WarehouseId = @warehouseId AND StrategyId <> @id
  AND OwnerId IS NULL AND ChannelId IS NULL AND ProductId IS NULL AND CategoryId IS NULL;",
                new { id, s.Kind, warehouseId }, tx, cancellationToken: ct));
        await _db.ExecuteAsync(new CommandDefinition(
            "DELETE FROM outbound.StrategyAssignments WHERE StrategyId = @id AND WarehouseId = @warehouseId;",
            new { id, warehouseId }, tx, cancellationToken: ct));
        foreach (var a in use)
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO outbound.StrategyAssignments (StrategyId, Kind, WarehouseId, OwnerId, ChannelId, ProductId, CategoryId, CreatedBy)
VALUES (@id, @Kind, @warehouseId, @OwnerId, @ChannelId, @ProductId, @CategoryId, @userId);",
                new { id, s.Kind, warehouseId, a.OwnerId, a.ChannelId, a.ProductId, a.CategoryId, userId }, tx, cancellationToken: ct));
        tx?.Commit();
        return id;
    }

    public async Task<IReadOnlyList<StrategyJobRow>> GetJobsAsync(Guid strategyId, string kind, int top, CancellationToken ct = default)
    {
        // Seeks: IX_AllocationRounds_Strategy / IX_PickWaves_Strategy (filtered on StrategyId).
        // Putaway: the movement note ends with "กลยุทธ์ {Code}" (InventoryPutawayController / MobileController); last 30 days,
        // IX_StockMovements_PerformedAt range then Stock / Locations / Products PK seeks.
        if (kind == "put")
            return (await _db.QueryAsync<StrategyJobRow>(new CommandDefinition(@"
DECLARE @pat NVARCHAR(60) = N'%กลยุทธ์ ' + (SELECT Code FROM outbound.Strategies WHERE Id = @strategyId);
SELECT TOP (@top) 'put' AS Kind, m.Id, ISNULL(pl.PalletNumber, p.Code) AS No, N'เข้า ' + l.Code AS Name, m.PerformedAt AS At,
       CASE WHEN m.Notes LIKE N'ไม่ตรงช่องแนะนำ%' THEN 'over' ELSE 'ok' END AS Status, CAST(m.QuantityDelta AS INT) AS A, 0 AS B, 0 AS C
FROM inventory.StockMovements m
JOIN inventory.Stock s ON s.Id = m.StockId JOIN master.Locations l ON l.Id = s.LocationId JOIN master.Products p ON p.Id = s.ProductId
LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
WHERE m.PerformedAt >= DATEADD(DAY, -30, SYSUTCDATETIME()) AND m.QuantityDelta > 0
  AND (m.ReferenceType = 'Putaway' OR m.MovementType = 'Putaway') AND m.Notes LIKE @pat
ORDER BY m.PerformedAt DESC;", new { strategyId, top }, cancellationToken: ct))).AsList();
        var sql = kind == "alloc" ? @"
SELECT 'rule' AS Kind, r.Id, r.Name AS No, CASE r.Mode WHEN 'instant' THEN N'ทันทีที่ออเดอร์เข้า' WHEN 'manual' THEN N'สั่งเอง' ELSE N'รอบอัตโนมัติ' END AS Name,
       r.LastRunAt AS At, CASE WHEN r.IsEnabled = 1 THEN 'on' ELSE 'off' END AS Status, 0 AS A, 0 AS B, 0 AS C
FROM outbound.AllocationRules r WHERE r.StrategyId = @strategyId
UNION ALL
SELECT * FROM (SELECT TOP (@top) 'round' AS Kind, a.Id, a.RoundNumber AS No,
       CASE a.Source WHEN 'rule' THEN N'รอบอัตโนมัติ' ELSE N'สั่งเอง' END AS Name, a.CreatedAt AS At, a.Status,
       a.OkCount AS A, a.PartCount AS B, a.FailCount AS C
FROM outbound.AllocationRounds a WHERE a.StrategyId = @strategyId ORDER BY a.CreatedAt DESC) x;" : @"
SELECT TOP (@top) 'pick' AS Kind, w.Id, w.WaveNumber AS No,
       CASE w.Source WHEN 'round' THEN N'สร้างอัตโนมัติหลังรอบจัดสรร' ELSE N'สร้างจากหน้าหยิบสินค้า' END AS Name, w.CreatedAt AS At,
       CASE WHEN w.Status = 'Cancelled' THEN 'Cancelled'
            WHEN NOT EXISTS (SELECT 1 FROM outbound.PickTasks t WHERE t.WaveId = w.Id AND t.Status IN ('Pending','InProgress'))
                 THEN CASE WHEN EXISTS (SELECT 1 FROM outbound.PickTasks t WHERE t.WaveId = w.Id AND t.Status = 'PartiallyPicked') THEN 'PartiallyPicked' ELSE 'Picked' END
            WHEN EXISTS (SELECT 1 FROM outbound.PickTasks t WHERE t.WaveId = w.Id AND t.Status <> 'Pending') THEN 'InProgress' ELSE 'Pending' END AS Status,
       (SELECT COUNT(*) FROM outbound.PickTasks t WHERE t.WaveId = w.Id) AS A,
       CAST((SELECT ISNULL(SUM(l.ExpectedQuantity), 0) FROM outbound.PickTasks t JOIN outbound.PickTaskLines l ON l.PickTaskId = t.Id WHERE t.WaveId = w.Id) AS INT) AS B, 0 AS C
FROM outbound.PickWaves w WHERE w.StrategyId = @strategyId ORDER BY w.CreatedAt DESC;";
        return (await _db.QueryAsync<StrategyJobRow>(new CommandDefinition(sql, new { strategyId, top }, cancellationToken: ct))).AsList();
    }

    public async Task<StrategyLookups> GetLookupsAsync(CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Code;
SELECT Id, Code, Name FROM master.Channels WHERE IsActive = 1 ORDER BY DisplayOrder, Name;
SELECT Id, Code, Name FROM master.ProductCategories WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct));
        return new StrategyLookups
        {
            Owners = (await m.ReadAsync<StrategyLookupItem>()).AsList(),
            Channels = (await m.ReadAsync<StrategyLookupItem>()).AsList(),
            Categories = (await m.ReadAsync<StrategyLookupItem>()).AsList(),
        };
    }

    public Task<Guid?> FindProductAsync(string code, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(new CommandDefinition("SELECT TOP 1 Id FROM master.Products WHERE Code = @code", new { code }, cancellationToken: ct));

    public Task<Guid?> FindCategoryAsync(string code, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(new CommandDefinition("SELECT TOP 1 Id FROM master.ProductCategories WHERE Code = @code", new { code }, cancellationToken: ct));

    public async Task<(Guid? OwnerId, Guid? ChannelId)> GetOrderScopeAsync(Guid salesOrderId, CancellationToken ct = default)
    {
        var r = await _db.QuerySingleOrDefaultAsync<(Guid? OwnerId, Guid? ChannelId)>(new CommandDefinition(@"
SELECT COALESCE(fo.OwnerId, (SELECT TOP 1 l.OwnerId FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = @salesOrderId ORDER BY l.LineNumber)) AS OwnerId,
       co.ChannelId
FROM (SELECT @salesOrderId AS Id) s
OUTER APPLY (SELECT TOP 1 f.OwnerId, f.ChannelOrderId FROM oms.FulfillmentOrders f WHERE f.SalesOrderId = s.Id ORDER BY f.CreatedAt DESC) fo
LEFT JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId;", new { salesOrderId }, cancellationToken: ct));
        return r;
    }

    public async Task<IReadOnlyDictionary<Guid, Guid?>> GetProductCategoriesAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        if (productIds.Count == 0) return new Dictionary<Guid, Guid?>();
        var rows = await _db.QueryAsync<(Guid Id, Guid? CategoryId)>(new CommandDefinition(
            "SELECT Id, CategoryId FROM master.Products WHERE Id IN @ids", new { ids = productIds }, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.CategoryId);
    }
}
