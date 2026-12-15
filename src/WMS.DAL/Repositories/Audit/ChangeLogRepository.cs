using System.Data;
using System.Text;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Audit;

public sealed class ChangeLogRow
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; }
    public string EntityType { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string Action { get; set; } = "";        // I / U / D, or B = one bulk statement
    public string? BulkAction { get; set; }           // for B: I / U / D
    public int? RowsAffected { get; set; }            // for B
    public string? Label { get; set; }
    public string? ParentType { get; set; }
    public string? ParentId { get; set; }
    public Guid? OwnerId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Changes { get; set; }
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }
    public string? Source { get; set; }
    public string? CorrelationId { get; set; }
    public string? ClientIp { get; set; }
    public string? DeviceId { get; set; }
    public string? Reason { get; set; }
}

public sealed record ChangeLogFilter(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,          // exclusive
    string? EntityType = null,       // 'outbound.SalesOrders'
    string? EntityId = null,         // with EntityType: one record (+ its lines when IncludeChildren)
    bool IncludeChildren = true,
    string? Label = null,            // prefix search on document number / code
    Guid? UserId = null,
    Guid? OwnerId = null,
    string? Action = null,           // I / U / D / B (bulk)
    string? CorrelationId = null,
    string? Field = null,            // changed field name (scans the page's Changes JSON)
    long? BeforeId = null,           // keyset paging: rows with Id < BeforeId
    int PageSize = 50);

// Read side of audit.ChangeLog. Keyset paging on Id DESC (identity = time order) so deep
// pages stay as cheap as the first. Every filter maps to an index in migration 037/039 (039 partitions by month, CX on OccurredAt):
// Entity/Parent -> IX_ChangeLog_Entity / _Parent, Label -> IX_ChangeLog_Label,
// User -> IX_ChangeLog_User, Owner -> IX_ChangeLog_Owner, date range -> IX_ChangeLog_OccurredAt,
// CorrelationId -> IX_ChangeLog_Correlation.
public interface IChangeLogRepository
{
    Task<IReadOnlyList<ChangeLogRow>> SearchAsync(ChangeLogFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetEntityTypesAsync(CancellationToken ct = default);
}

public interface IChangeLogRepositoryFactory
{
    IChangeLogRepository For(Guid tenantId);
}

public sealed class ChangeLogRepositoryFactory : IChangeLogRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public ChangeLogRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IChangeLogRepository For(Guid tenantId) => new ChangeLogRepository(_cf.CreateConnection(tenantId));
}

internal sealed class ChangeLogRepository : IChangeLogRepository
{
    private readonly IDbConnection _c;
    public ChangeLogRepository(IDbConnection c) => _c = c;

    public async Task<IReadOnlyList<ChangeLogRow>> SearchAsync(ChangeLogFilter f, CancellationToken ct = default)
    {
        var size = Math.Clamp(f.PageSize, 1, 200);
        var where = new StringBuilder("WHERE 1 = 1");
        var p = new DynamicParameters();
        p.Add("size", size);

        if (f.BeforeId is { } before) { where.Append(" AND l.Id < @before"); p.Add("before", before); }
        if (f.FromUtc is { } from) { where.Append(" AND l.OccurredAt >= @from"); p.Add("from", from); }
        if (f.ToUtc is { } to) { where.Append(" AND l.OccurredAt < @to"); p.Add("to", to); }
        if (!string.IsNullOrWhiteSpace(f.EntityType) && !string.IsNullOrWhiteSpace(f.EntityId))
        {
            // Bulk events (EntityId '*') list the touched ids in Keys; a record's history includes them.
            var bulk = " OR (l.EntityType = @etype AND l.EntityId = N'*' AND l.Keys LIKE @ekey)";
            where.Append(f.IncludeChildren
                ? " AND ((l.EntityType = @etype AND l.EntityId = @eid) OR (l.ParentType = @etype AND l.ParentId = @eid)" + bulk + ")"
                : " AND ((l.EntityType = @etype AND l.EntityId = @eid)" + bulk + ")");
            p.Add("ekey", "%\"" + EscapeLike(f.EntityId.Trim()) + "\"%", DbType.AnsiString, size: 80);
            p.Add("etype", f.EntityType, DbType.AnsiString, size: 100);
            p.Add("eid", f.EntityId, DbType.String, size: 64);
        }
        else if (!string.IsNullOrWhiteSpace(f.EntityType))
        {
            where.Append(" AND l.EntityType = @etype");
            p.Add("etype", f.EntityType, DbType.AnsiString, size: 100);
        }
        if (!string.IsNullOrWhiteSpace(f.Label))
        {
            where.Append(" AND l.Label LIKE @label");
            p.Add("label", EscapeLike(f.Label.Trim()) + "%", DbType.String, size: 210);
        }
        if (f.UserId is { } uid) { where.Append(" AND l.UserId = @uid"); p.Add("uid", uid); }
        if (f.OwnerId is { } oid) { where.Append(" AND l.OwnerId = @oid"); p.Add("oid", oid); }
        if (f.Action is "I" or "U" or "D" or "B") { where.Append(" AND l.[Action] = @act"); p.Add("act", f.Action, DbType.AnsiStringFixedLength, size: 1); }
        if (!string.IsNullOrWhiteSpace(f.CorrelationId)) { where.Append(" AND l.CorrelationId = @cid"); p.Add("cid", f.CorrelationId, DbType.AnsiString, size: 64); }
        if (!string.IsNullOrWhiteSpace(f.Field))
        {
            where.Append(" AND l.Changes LIKE @field");
            p.Add("field", "%\"f\":\"" + EscapeLike(f.Field.Trim()) + "\"%", DbType.String, size: 200);
        }

        // OPTION (RECOMPILE): the filter mix varies a lot per call; a fresh plan per search
        // lets the optimiser pick the right index instead of reusing a generic one.
        var sql = $@"
SELECT TOP (@size) l.Id, l.OccurredAt, l.EntityType, l.EntityId, l.[Action], l.BulkAction, l.RowsAffected, l.Label, l.ParentType, l.ParentId,
       l.OwnerId, l.WarehouseId, l.Changes, l.UserId, COALESCE(l.UserName, u.FullName, u.Email) AS UserName,
       l.Source, l.CorrelationId, l.ClientIp, l.DeviceId, l.Reason
FROM audit.ChangeLog l
LEFT JOIN security.Users u ON u.Id = l.UserId
{where}
ORDER BY l.Id DESC
OPTION (RECOMPILE);";
        return (await _c.QueryAsync<ChangeLogRow>(new CommandDefinition(sql, p, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<string>> GetEntityTypesAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<string>(new CommandDefinition(@"
SELECT OBJECT_SCHEMA_NAME(t.parent_id) + '.' + OBJECT_NAME(t.parent_id)
FROM sys.triggers t WHERE t.name LIKE 'TR[_]%[_]Audit' AND t.parent_class = 1
ORDER BY 1;", cancellationToken: ct))).AsList();

    private static string EscapeLike(string s) =>
        s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
}
