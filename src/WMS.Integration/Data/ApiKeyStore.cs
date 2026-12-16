using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.Integration.Data;

// master.ApiKeys. Classes (not positional records) so Dapper binds by column name.
public sealed class ApiKeyRow
{
    public Guid Id { get; set; }
    public string KeyId { get; set; } = "";
    public Guid TenantId { get; set; }
    public Guid ApiClientId { get; set; }
    public string Environment { get; set; } = "live";
    public string Name { get; set; } = "";
    public byte[] SecretHash { get; set; } = Array.Empty<byte>();
    public string Last4 { get; set; } = "";
    public string Status { get; set; } = "Active";
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? RevokedByName { get; set; }
}

public sealed record ActiveKeyCount(Guid ApiClientId, int Live, int Test);

public interface IApiKeyStore
{
    Task<ApiKeyRow?> GetByKeyIdAsync(string keyId, CancellationToken ct = default);
    Task<IReadOnlyList<ApiKeyRow>> ListForClientAsync(Guid tenantId, Guid clientId, CancellationToken ct = default);
    Task<IReadOnlyList<ActiveKeyCount>> ActiveCountsAsync(Guid tenantId, CancellationToken ct = default);
    Task InsertAsync(ApiKeyRow row, Guid? userId, CancellationToken ct = default);
    Task<bool> RevokeAsync(Guid tenantId, Guid clientId, Guid id, Guid? userId, string? userName, CancellationToken ct = default);
    Task TouchAsync(string keyId, CancellationToken ct = default);
}

public sealed class ApiKeyStore : IApiKeyStore
{
    private const string Cols = @"Id, KeyId, TenantId, ApiClientId, Environment, Name, SecretHash, Last4, Status, ExpiresAt,
        LastUsedAt, CreatedAt, CreatedByName, RevokedAt, RevokedByName";
    private readonly IMasterConnectionFactory _master;

    public ApiKeyStore(IMasterConnectionFactory master) => _master = master;

    public async Task<ApiKeyRow?> GetByKeyIdAsync(string keyId, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        // UX_ApiKeys_KeyId covers every column the auth handler needs.
        return await db.QuerySingleOrDefaultAsync<ApiKeyRow>(new CommandDefinition(
            $"SELECT {Cols} FROM master.ApiKeys WHERE KeyId = @keyId;", new { keyId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ApiKeyRow>> ListForClientAsync(Guid tenantId, Guid clientId, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        return (await db.QueryAsync<ApiKeyRow>(new CommandDefinition($@"
            SELECT {Cols} FROM master.ApiKeys WHERE TenantId = @tenantId AND ApiClientId = @clientId
            ORDER BY CASE Status WHEN 'Active' THEN 0 ELSE 1 END, CreatedAt DESC;",
            new { tenantId, clientId }, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<ActiveKeyCount>> ActiveCountsAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        return (await db.QueryAsync<ActiveKeyCount>(new CommandDefinition(@"
            SELECT ApiClientId, SUM(CASE WHEN Environment = 'live' THEN 1 ELSE 0 END) AS Live,
                   SUM(CASE WHEN Environment = 'test' THEN 1 ELSE 0 END) AS Test
            FROM master.ApiKeys WHERE TenantId = @tenantId AND Status = 'Active'
            GROUP BY ApiClientId;", new { tenantId }, cancellationToken: ct))).AsList();
    }

    public async Task InsertAsync(ApiKeyRow r, Guid? userId, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        await db.ExecuteAsync(new CommandDefinition(@"
            INSERT master.ApiKeys (Id, KeyId, TenantId, ApiClientId, Environment, Name, SecretHash, Last4, Status, ExpiresAt,
                   CreatedAt, CreatedByUserId, CreatedByName)
            VALUES (@Id, @KeyId, @TenantId, @ApiClientId, @Environment, @Name, @SecretHash, @Last4, 'Active', @ExpiresAt,
                   SYSUTCDATETIME(), @userId, @CreatedByName);",
            new { r.Id, r.KeyId, r.TenantId, r.ApiClientId, r.Environment, r.Name, r.SecretHash, r.Last4, r.ExpiresAt, userId, r.CreatedByName },
            cancellationToken: ct));
    }

    public async Task<bool> RevokeAsync(Guid tenantId, Guid clientId, Guid id, Guid? userId, string? userName, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        return await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE master.ApiKeys SET Status = 'Revoked', RevokedAt = SYSUTCDATETIME(), RevokedByUserId = @userId, RevokedByName = @userName
            WHERE Id = @id AND TenantId = @tenantId AND ApiClientId = @clientId AND Status = 'Active';",
            new { id, tenantId, clientId, userId, userName }, cancellationToken: ct)) == 1;
    }

    // At most one write per key per minute, however busy the client is.
    public async Task TouchAsync(string keyId, CancellationToken ct = default)
    {
        using var db = _master.CreateConnection();
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE master.ApiKeys SET LastUsedAt = SYSUTCDATETIME()
            WHERE KeyId = @keyId AND (LastUsedAt IS NULL OR LastUsedAt < DATEADD(MINUTE, -1, SYSUTCDATETIME()));",
            new { keyId }, cancellationToken: ct));
    }
}
