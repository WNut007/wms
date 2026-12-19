using System.Data;
using System.Text;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Audit;

// One feed for the /System/Audit screen: data changes (audit.ChangeLog, trigger-written) + security events
// (security.AuditLog: sign-in, lockout, password). Rows are keyed "C:{ChangeLog.Id}" / "S:{AuditLog.Id}".
// Groups: edit (add/update), del (delete), appr (a change that stamps Approved*), sec (security.AuditLog).
// Indexes: ChangeLog is partitioned by month on OccurredAt (date range = partition elimination), user filter ->
// IX_ChangeLog_User, label prefix -> IX_ChangeLog_Label, one record -> IX_ChangeLog_Entity;
// AuditLog date range -> IX_AuditLog_CreatedAt (migration 20261219_100). Line rows show their document's label
// (parent's latest Label, one seek on IX_ChangeLog_Entity per listed row).
public sealed class AuditViewRow
{
    public string Key { get; set; } = "";
    public DateTime At { get; set; }
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }
    public string Act { get; set; } = "";
    public string Grp { get; set; } = "";
    public string Tbl { get; set; } = "";
    public string? EntityId { get; set; }
    public string? Rec { get; set; }
    public string? Changes { get; set; }
    public int? Rows { get; set; }
    public string? Ip { get; set; }
    public string? Source { get; set; }
    public string? Device { get; set; }
    public string? Reason { get; set; }
    public string? Corr { get; set; }
    public int Total { get; set; }
}

public sealed record AuditViewFilter(DateTime FromUtc, string Tab = "all", string? Q = null, Guid? UserId = null, int Page = 1, int Size = 50);
public sealed record AuditGroupCount(string Grp, int N);
public sealed record AuditUser(Guid Id, string Name);

public interface IAuditViewRepository
{
    Task<IReadOnlyList<AuditViewRow>> SearchAsync(AuditViewFilter f, CancellationToken ct = default);
    Task<IReadOnlyList<AuditGroupCount>> CountsAsync(AuditViewFilter f, CancellationToken ct = default);
    Task<AuditViewRow?> GetAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyList<AuditViewRow>> SameRecordAsync(string table, string entityId, int take, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<IReadOnlyList<AuditUser>> UsersAsync(CancellationToken ct = default);
}

public interface IAuditViewRepositoryFactory { IAuditViewRepository For(Guid tenantId); }

public sealed class AuditViewRepositoryFactory : IAuditViewRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public AuditViewRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IAuditViewRepository For(Guid tenantId) => new AuditViewRepository(_cf.CreateConnection(tenantId));
}

internal sealed class AuditViewRepository : IAuditViewRepository
{
    private readonly IDbConnection _c;
    public AuditViewRepository(IDbConnection c) => _c = c;

    private const string CAct = "CASE l.[Action] WHEN 'I' THEN 'Insert' WHEN 'U' THEN 'Update' WHEN 'D' THEN 'Delete' ELSE CASE l.BulkAction WHEN 'D' THEN 'Delete' WHEN 'I' THEN 'Insert' ELSE 'Update' END END";
    private const string CGrp = "CASE WHEN l.[Action] = 'D' OR l.BulkAction = 'D' THEN 'del' WHEN l.Changes LIKE N'%\"f\":\"Approved%' THEN 'appr' ELSE 'edit' END";

    private static string CSelect(bool withChanges) => $@"
SELECT 'C:' + CAST(l.Id AS varchar(20)) [Key], l.OccurredAt At, l.UserId, COALESCE(l.UserName, cu.FullName, cu.Email) UserName,
       {CAct} Act, {CGrp} Grp, l.EntityType Tbl, l.EntityId, CASE WHEN l.ParentId IS NULL THEN COALESCE(l.Label, l.EntityId) ELSE CONCAT(pl.Label, N' · ', COALESCE(l.Label, l.EntityId)) END Rec, {(withChanges ? "l.Changes" : "LEFT(l.Changes, 4000) Changes")},
       l.RowsAffected [Rows], l.ClientIp Ip, l.Source, l.DeviceId Device, l.Reason, l.CorrelationId Corr
FROM audit.ChangeLog l LEFT JOIN security.Users cu ON cu.Id = l.UserId
OUTER APPLY (SELECT TOP (1) x.Label FROM audit.ChangeLog x WHERE l.ParentId IS NOT NULL AND x.EntityType = l.ParentType AND x.EntityId = l.ParentId AND x.Label IS NOT NULL ORDER BY x.Id DESC) pl";

    private const string SSelect = @"
SELECT 'S:' + CAST(s.Id AS varchar(40)) [Key], s.CreatedAt At, s.UserId, COALESCE(su.FullName, su.Email) UserName,
       s.EventType Act, 'sec' Grp, 'security.AuditLog' Tbl, CAST(s.EntityId AS nvarchar(64)) EntityId, COALESCE(su.Email, s.EntityType) Rec, s.Details Changes,
       NULL [Rows], s.IpAddress Ip, 'Web' Source, s.UserAgent Device, NULL Reason, NULL Corr
FROM security.AuditLog s LEFT JOIN security.Users su ON su.Id = s.UserId";

    private static (string Sql, DynamicParameters P) Union(AuditViewFilter f, bool tabFilter)
    {
        var p = new DynamicParameters();
        p.Add("from", f.FromUtc);
        var cw = new StringBuilder(" WHERE l.OccurredAt >= @from");
        var sw = new StringBuilder(" WHERE s.CreatedAt >= @from");
        if (f.UserId is { } u) { cw.Append(" AND l.UserId = @uid"); sw.Append(" AND s.UserId = @uid"); p.Add("uid", u); }
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var q = Esc(f.Q.Trim());
            p.Add("qp", q + "%", DbType.String, size: 210);
            p.Add("qc", "%" + q + "%", DbType.String, size: 210);
            cw.Append(" AND (l.Label LIKE @qp OR l.EntityType LIKE @qc OR l.UserName LIKE @qc OR cu.FullName LIKE @qc)");
            sw.Append(" AND (su.FullName LIKE @qc OR su.Email LIKE @qc OR s.EventType LIKE @qc)");
        }
        var tab = tabFilter ? f.Tab : "all";
        var parts = new List<string>();
        if (tab != "sec")
        {
            if (tab is "edit" or "del" or "appr") { cw.Append($" AND {CGrp} = @tab"); p.Add("tab", tab, DbType.AnsiString, size: 8); }
            parts.Add(CSelect(false) + cw);
        }
        if (tab is "all" or "sec") parts.Add(SSelect + sw);
        return (string.Join("\nUNION ALL\n", parts), p);
    }

    public async Task<IReadOnlyList<AuditViewRow>> SearchAsync(AuditViewFilter f, CancellationToken ct = default)
    {
        var (u, p) = Union(f, true);
        var size = Math.Clamp(f.Size, 1, WMS.DAL.Common.ExportLimit.Max + 1);
        p.Add("skip", (Math.Max(1, f.Page) - 1) * size);
        p.Add("size", size);
        var sql = $"WITH a AS ({u})\nSELECT a.*, COUNT(*) OVER () Total FROM a ORDER BY a.At DESC, a.[Key] DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY OPTION (RECOMPILE);";
        return (await _c.QueryAsync<AuditViewRow>(new CommandDefinition(sql, p, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<AuditGroupCount>> CountsAsync(AuditViewFilter f, CancellationToken ct = default)
    {
        var (u, p) = Union(f, false);
        var sql = $"WITH a AS ({u})\nSELECT a.Grp, COUNT(*) N FROM a GROUP BY a.Grp OPTION (RECOMPILE);";
        return (await _c.QueryAsync<AuditGroupCount>(new CommandDefinition(sql, p, cancellationToken: ct))).AsList();
    }

    public async Task<AuditViewRow?> GetAsync(string key, CancellationToken ct = default)
    {
        if (key.StartsWith("C:") && long.TryParse(key[2..], out var cid))
            return await _c.QueryFirstOrDefaultAsync<AuditViewRow>(new CommandDefinition(CSelect(true) + " WHERE l.Id = @cid", new { cid }, cancellationToken: ct));
        if (key.StartsWith("S:") && Guid.TryParse(key[2..], out var sid))
            return await _c.QueryFirstOrDefaultAsync<AuditViewRow>(new CommandDefinition(SSelect + " WHERE s.Id = @sid", new { sid }, cancellationToken: ct));
        return null;
    }

    public async Task<IReadOnlyList<AuditViewRow>> SameRecordAsync(string table, string entityId, int take, CancellationToken ct = default)
    {
        if (table == "security.AuditLog") return Array.Empty<AuditViewRow>();
        var sql = $"SELECT TOP (@take) x.* FROM ({CSelect(false)} WHERE l.EntityType = @t AND l.EntityId = @e) x ORDER BY x.At DESC;";
        return (await _c.QueryAsync<AuditViewRow>(new CommandDefinition(sql,
            new { take, t = new DbString { Value = table, IsAnsi = true, Length = 100 }, e = new DbString { Value = entityId, Length = 64 } }, cancellationToken: ct))).AsList();
    }

    // Guid values in Changes (LocationId, UserId, ...) shown as their code / name.
    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return new Dictionary<Guid, string>();
        var rows = await _c.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(@"
SELECT Id, Code FROM master.Locations WHERE Id IN @ids
UNION ALL SELECT Id, Code FROM master.Warehouses WHERE Id IN @ids
UNION ALL SELECT Id, Code FROM master.Owners WHERE Id IN @ids
UNION ALL SELECT Id, Code FROM master.Products WHERE Id IN @ids
UNION ALL SELECT Id, Code FROM master.Zones WHERE Id IN @ids
UNION ALL SELECT Id, PalletNumber FROM inventory.Pallets WHERE Id IN @ids
UNION ALL SELECT Id, LotNumber FROM inventory.Lots WHERE Id IN @ids
UNION ALL SELECT Id, COALESCE(FullName, Email) FROM security.Users WHERE Id IN @ids;", new { ids = ids.Take(500).ToArray() }, cancellationToken: ct));
        var d = new Dictionary<Guid, string>();
        foreach (var r in rows) d.TryAdd(r.Id, r.Name);
        return d;
    }

    public async Task<IReadOnlyList<AuditUser>> UsersAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<AuditUser>(new CommandDefinition(
            "SELECT Id, COALESCE(FullName, Email) Name FROM security.Users ORDER BY IsActive DESC, COALESCE(FullName, Email);", cancellationToken: ct))).AsList();

    private static string Esc(string s) => s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
}
