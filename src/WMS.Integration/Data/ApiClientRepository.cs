using System.Data;
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;
using WMS.Integration.Keys;

namespace WMS.Integration.Data;

public interface IApiClientRepository
{
    Task<PagedResult<ApiClientListRow>> GetPagedAsync(ApiClientFilter f, CancellationToken ct = default);
    Task<ApiClientEdit?> GetAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveAsync(ApiClientEdit e, Guid? userId, CancellationToken ct = default);
    Task<ApiClientAuth?> GetForAuthAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ApiOwner>> GetOwnersAsync(CancellationToken ct = default);
    Task LogCallAsync(ApiCallRow r, CancellationToken ct = default);
    Task<IReadOnlyList<ApiCallRow>> RecentCallsAsync(Guid clientId, int top, CancellationToken ct = default);
}

public interface IApiClientRepositoryFactory { IApiClientRepository For(Guid tenantId); }

public sealed class ApiClientRepositoryFactory : IApiClientRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public ApiClientRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IApiClientRepository For(Guid tenantId) => new ApiClientRepository(_cf.CreateConnection(tenantId));
}

public sealed class ApiClientRepository : IApiClientRepository
{
    private static readonly Regex CodeRx = new("^[A-Z0-9][A-Z0-9_-]{1,29}$", RegexOptions.Compiled);
    private readonly IDbConnection _db;
    public ApiClientRepository(IDbConnection db) => _db = db;

    public async Task<PagedResult<ApiClientListRow>> GetPagedAsync(ApiClientFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, 200);
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : "%" + f.Search.Trim() + "%";
        // Call counts read IX_PublicApiCallLog_Client / _Errors; Id range of the last 24 h is found
        // once via the clustered key so the per-client counts are index seeks.
        var sql = @"
            DECLARE @since BIGINT = COALESCE((SELECT MIN(Id) FROM integration.PublicApiCallLog WHERE At >= DATEADD(DAY, -1, SYSUTCDATETIME())), 9223372036854775807);
            SELECT COUNT(*) FROM integration.PublicApiClients c
            WHERE (@status IS NULL OR c.Status = @status) AND (@search IS NULL OR c.Code LIKE @search OR c.Name LIKE @search);
            SELECT c.Id, c.Code, c.Name, c.Status, c.Scopes, c.LastCallAt,
                   (SELECT STRING_AGG(o.Code, ', ') WITHIN GROUP (ORDER BY o.Code) FROM integration.PublicApiClientOwners co
                        JOIN master.Owners o ON o.Id = co.OwnerId WHERE co.ApiClientId = c.Id) AS OwnerCodes,
                   (SELECT COUNT(*) FROM integration.PublicApiClientOwners co WHERE co.ApiClientId = c.Id) AS OwnerCount,
                   (SELECT COUNT(*) FROM integration.PublicApiCallLog l WHERE l.ApiClientId = c.Id AND l.Id >= @since) AS Calls24h,
                   (SELECT COUNT(*) FROM integration.PublicApiCallLog l WHERE l.ApiClientId = c.Id AND l.Id >= @since AND l.Status >= 400) AS Errors24h
            FROM integration.PublicApiClients c
            WHERE (@status IS NULL OR c.Status = @status) AND (@search IS NULL OR c.Code LIKE @search OR c.Name LIKE @search)
            ORDER BY c.Code OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;";
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(sql,
            new { status = string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, search, skip = (page - 1) * size, size }, cancellationToken: ct));
        var total = await m.ReadSingleAsync<int>();
        var items = (await m.ReadAsync<ApiClientListRow>()).AsList();
        return new PagedResult<ApiClientListRow> { Items = items.ToList(), Total = total, Page = page, PageSize = size, TotalPages = (total + size - 1) / size };
    }

    public async Task<ApiClientEdit?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT Id, Code, Name, Status, Scopes AS ScopesRaw, RateLimitPerMin, IpAllowlist, ContactName, ContactEmail, Notes,
                   LastCallAt, UpdatedAt, CreatedAt
            FROM integration.PublicApiClients WHERE Id = @id;
            SELECT OwnerId FROM integration.PublicApiClientOwners WHERE ApiClientId = @id;", new { id }, cancellationToken: ct));
        var h = await m.ReadSingleOrDefaultAsync<Header>();
        if (h is null) return null;
        return new ApiClientEdit
        {
            Id = h.Id, Code = h.Code, Name = h.Name, Status = h.Status, Scopes = ApiScopes.Parse(h.ScopesRaw).ToList(),
            RateLimitPerMin = h.RateLimitPerMin, IpAllowlist = h.IpAllowlist, ContactName = h.ContactName, ContactEmail = h.ContactEmail,
            Notes = h.Notes, LastCallAt = h.LastCallAt, UpdatedAt = h.UpdatedAt, CreatedAt = h.CreatedAt,
            OwnerIds = (await m.ReadAsync<Guid>()).AsList(),
        };
    }

    private sealed class Header
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public string ScopesRaw { get; set; } = "";
        public int RateLimitPerMin { get; set; }
        public string? IpAllowlist { get; set; }
        public string? ContactName { get; set; }
        public string? ContactEmail { get; set; }
        public string? Notes { get; set; }
        public DateTime? LastCallAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public async Task<Guid> SaveAsync(ApiClientEdit e, Guid? userId, CancellationToken ct = default)
    {
        e.Code = (e.Code ?? "").Trim().ToUpperInvariant();
        e.Name = (e.Name ?? "").Trim();
        var ips = NormalizeIps(e.IpAllowlist, out var badIp);
        var errors = new List<string>();
        if (!CodeRx.IsMatch(e.Code)) errors.Add("รหัสใช้ A-Z 0-9 - _ ยาว 2–30 ตัว");
        if (e.Name.Length is 0 or > 100) errors.Add("ใส่ชื่อผู้เชื่อมต่อ (ไม่เกิน 100 ตัว)");
        if (e.Status is not ("Active" or "Suspended")) errors.Add("สถานะไม่ถูกต้อง");
        if (e.RateLimitPerMin is < 1 or > 100000) errors.Add("จำกัดครั้งต่อนาทีต้องอยู่ระหว่าง 1–100,000");
        if (e.OwnerIds is null || e.OwnerIds.Count == 0) errors.Add("เลือก Storer อย่างน้อย 1 ราย");
        if (badIp is not null) errors.Add($"IP ไม่ถูกต้อง: {badIp}");
        if (!string.IsNullOrWhiteSpace(e.ContactEmail) && !e.ContactEmail.Contains('@')) errors.Add("อีเมลผู้ติดต่อไม่ถูกต้อง");
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" · ", errors));

        var id = e.Id ?? Guid.NewGuid();
        var owners = e.OwnerIds!.Distinct().ToList();
        var args = new
        {
            id, e.Code, e.Name, e.Status, scopes = ApiScopes.Normalize(e.Scopes), e.RateLimitPerMin, ips,
            contactName = Blank(e.ContactName), contactEmail = Blank(e.ContactEmail), notes = Blank(e.Notes), userId,
        };
        if (_db.State != ConnectionState.Open) _db.Open();
        using var tx = _db.BeginTransaction();
        try
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(e.Id is null ? @"
                INSERT integration.PublicApiClients (Id, Code, Name, Status, Scopes, RateLimitPerMin, IpAllowlist, ContactName, ContactEmail, Notes, CreatedAt, CreatedBy)
                VALUES (@id, @Code, @Name, @Status, @scopes, @RateLimitPerMin, @ips, @contactName, @contactEmail, @notes, SYSUTCDATETIME(), @userId);" : @"
                UPDATE integration.PublicApiClients SET Code = @Code, Name = @Name, Status = @Status, Scopes = @scopes, RateLimitPerMin = @RateLimitPerMin,
                       IpAllowlist = @ips, ContactName = @contactName, ContactEmail = @contactEmail, Notes = @notes,
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                WHERE Id = @id;", args, tx, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบผู้เชื่อมต่อ");

            var unknown = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT @n - COUNT(*) FROM master.Owners WHERE Id IN @owners;", new { n = owners.Count, owners }, tx, cancellationToken: ct));
            if (unknown > 0) throw new InvalidOperationException("ไม่พบ Storer บางราย");
            // Diff, not delete-all, so the history tab shows only real changes.
            await _db.ExecuteAsync(new CommandDefinition(@"
                DELETE integration.PublicApiClientOwners WHERE ApiClientId = @id AND OwnerId NOT IN @owners;
                INSERT integration.PublicApiClientOwners (ApiClientId, OwnerId)
                SELECT @id, o.Id FROM master.Owners o
                WHERE o.Id IN @owners AND NOT EXISTS (SELECT 1 FROM integration.PublicApiClientOwners x WHERE x.ApiClientId = @id AND x.OwnerId = o.Id);",
                new { id, owners }, tx, cancellationToken: ct));
            tx.Commit();
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            throw new InvalidOperationException($"รหัส {e.Code} มีอยู่แล้ว");
        }
        return id;
    }

    public async Task<ApiClientAuth?> GetForAuthAsync(Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT Id, Code, Name, Status, Scopes, RateLimitPerMin, IpAllowlist FROM integration.PublicApiClients WHERE Id = @id;
            SELECT o.Id, o.Code, o.Name FROM integration.PublicApiClientOwners co JOIN master.Owners o ON o.Id = co.OwnerId
            WHERE co.ApiClientId = @id AND o.IsActive = 1 ORDER BY o.Code;", new { id }, cancellationToken: ct));
        var h = await m.ReadSingleOrDefaultAsync<(Guid Id, string Code, string Name, string Status, string Scopes, int RateLimitPerMin, string? IpAllowlist)?>();
        if (h is not { } c) return null;
        var owners = (await m.ReadAsync<ApiOwner>()).AsList();
        var ips = string.IsNullOrWhiteSpace(c.IpAllowlist) ? Array.Empty<string>() : c.IpAllowlist.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new ApiClientAuth(c.Id, c.Code, c.Name, c.Status, ApiScopes.Parse(c.Scopes), c.RateLimitPerMin, ips, owners);
    }

    public async Task<IReadOnlyList<ApiOwner>> GetOwnersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<ApiOwner>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct))).AsList();

    public async Task LogCallAsync(ApiCallRow r, CancellationToken ct = default)
    {
        await _db.ExecuteAsync(new CommandDefinition(@"
            INSERT integration.PublicApiCallLog (ApiClientId, KeyId, Environment, Method, Path, Status, DurationMs, RequestId, ErrorCode, ItemCount, Ip)
            VALUES (@ApiClientId, @KeyId, @Environment, @Method, @Path, @Status, @DurationMs, @RequestId, @ErrorCode, @ItemCount, @Ip);
            UPDATE integration.PublicApiClients SET LastCallAt = SYSUTCDATETIME()
            WHERE Id = @ApiClientId AND (LastCallAt IS NULL OR LastCallAt < DATEADD(MINUTE, -1, SYSUTCDATETIME()));",
            new
            {
                r.ApiClientId, r.KeyId, r.Environment, r.Method, Path = Cut(r.Path, 300), r.Status, r.DurationMs, r.RequestId,
                ErrorCode = Cut(r.ErrorCode, 50), r.ItemCount, Ip = Cut(r.Ip, 45),
            }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ApiCallRow>> RecentCallsAsync(Guid clientId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<ApiCallRow>(new CommandDefinition(@"
            SELECT TOP (@top) Id, ApiClientId, KeyId, Environment, Method, Path, Status, DurationMs, RequestId, ErrorCode, ItemCount, Ip, At
            FROM integration.PublicApiCallLog WHERE ApiClientId = @clientId ORDER BY Id DESC;",
            new { clientId, top = Math.Clamp(top, 1, 500) }, cancellationToken: ct))).AsList();

    // Space-separated IPv4 / IPv6 addresses or CIDR ranges.
    internal static string? NormalizeIps(string? raw, out string? bad)
    {
        bad = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Split(new[] { ' ', ',', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            var slash = p.IndexOf('/');
            var ok = slash < 0 ? IPAddress.TryParse(p, out _) : IPNetwork.TryParse(p, out _);
            if (!ok) { bad = p; return null; }
        }
        var joined = string.Join(' ', parts.Distinct());
        if (joined.Length > 1000) { bad = "รายการยาวเกิน 1000 ตัวอักษร"; return null; }
        return joined;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static string? Cut(string? v, int n) => v is null ? null : v.Length <= n ? v : v[..n];
}
