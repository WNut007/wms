using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using WMS.Common.Auditing;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Multitenancy;

// Resolves a tenant's per-DB connection string by reading master.Tenants
// (Id, DatabaseName, Status) then formatting the configured template
// (e.g. "Server=...;Database={0};...").
//
// Cached in IMemoryCache with 5-minute sliding expiration — covers the
// common case of request bursts from one tenant while still picking up
// DatabaseName changes within minutes (no app restart needed). The
// underlying SqlConnection pool handles per-connection reuse below this
// layer.
//
// ConnectionStringEncrypted (VARBINARY) is reserved for future encrypted
// per-tenant credentials and is intentionally not consulted here.
public sealed class TenantConnectionFactory : ITenantConnectionFactory
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly string _masterConnectionString;
    private readonly string _tenantTemplate;
    private readonly IMemoryCache _cache;
    private readonly IAuditContextProvider? _audit;

    public TenantConnectionFactory(
        string masterConnectionString,
        string tenantTemplate,
        IMemoryCache cache,
        IAuditContextProvider? audit = null)
    {
        _audit = audit;
        if (string.IsNullOrWhiteSpace(masterConnectionString))
            throw new ArgumentException(
                "Master connection string is required.", nameof(masterConnectionString));
        if (!tenantTemplate.Contains("{0}"))
            throw new ArgumentException(
                "Tenant template must contain '{0}' placeholder for the database name.",
                nameof(tenantTemplate));

        _masterConnectionString = masterConnectionString;
        _tenantTemplate = tenantTemplate;
        _cache = cache;
    }

    public IDbConnection CreateConnection(Guid tenantId)
    {
        var connString = _cache.GetOrCreate(
            CacheKey(tenantId),
            entry =>
            {
                entry.SlidingExpiration = CacheTtl;
                return ResolveConnectionString(tenantId);
            })!;
        var conn = new SqlConnection(connString);
        if (_audit is not null) conn.StateChange += PushAuditContext;
        return conn;
    }

    // Phase 1 audit trail: every time a tenant connection opens (pooled connections are
    // reset on reuse, which clears SESSION_CONTEXT) we stamp who/where/why so the
    // audit triggers can copy it onto audit.ChangeLog. One small batch per open.
    private void PushAuditContext(object sender, StateChangeEventArgs e)
    {
        if (e.CurrentState != ConnectionState.Open || sender is not SqlConnection conn) return;
        var actor = _audit!.Current;
        if (actor is null) return;

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "EXEC sys.sp_set_session_context N'wms.uid', @uid;" +
            "EXEC sys.sp_set_session_context N'wms.uname', @uname;" +
            "EXEC sys.sp_set_session_context N'wms.src', @src;" +
            "EXEC sys.sp_set_session_context N'wms.cid', @cid;" +
            "EXEC sys.sp_set_session_context N'wms.ip', @ip;" +
            "EXEC sys.sp_set_session_context N'wms.dev', @dev;" +
            "EXEC sys.sp_set_session_context N'wms.reason', @reason;";
        cmd.Parameters.AddWithValue("@uid", (object?)actor.UserId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@uname", (object?)Trunc(actor.UserName, 200) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@src", Trunc(actor.Source, 20) ?? "Web");
        cmd.Parameters.AddWithValue("@cid", (object?)Trunc(actor.CorrelationId, 64) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ip", (object?)Trunc(actor.ClientIp, 45) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@dev", (object?)Trunc(actor.DeviceId, 100) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reason", (object?)Trunc(actor.Reason, 500) ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static string? Trunc(string? s, int max) =>
        string.IsNullOrEmpty(s) ? null : s.Length <= max ? s : s[..max];

    private static string CacheKey(Guid tenantId) => $"tenant:{tenantId:N}:conn";

    private string ResolveConnectionString(Guid tenantId)
    {
        using var master = new SqlConnection(_masterConnectionString);
        var dbName = master.QueryFirstOrDefault<string>(
            "SELECT DatabaseName FROM master.Tenants " +
            "WHERE Id = @id AND Status = 'Active'",
            new { id = tenantId });

        if (string.IsNullOrEmpty(dbName))
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' not found or is not Active.");

        return string.Format(_tenantTemplate, dbName);
    }
}
