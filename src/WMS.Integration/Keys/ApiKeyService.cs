using WMS.Integration.Auth;
using WMS.Integration.Data;

namespace WMS.Integration.Keys;

public sealed record IssuedKey(Guid Id, string FullKey, string Masked, string Environment, string Name);

// Issue / revoke keys from the clients screen. The full key is returned once and never stored.
public interface IApiKeyService
{
    Task<IssuedKey> IssueAsync(Guid tenantId, Guid clientId, string environment, string? name, DateTime? expiresAt,
        Guid? userId, string? userName, CancellationToken ct = default);
    Task<bool> RevokeAsync(Guid tenantId, Guid clientId, Guid keyId, Guid? userId, string? userName, CancellationToken ct = default);
}

public sealed class ApiKeyService : IApiKeyService
{
    // Two active keys per client per environment, so a client can rotate without downtime.
    public const int MaxActivePerEnvironment = 2;
    private readonly IApiKeyStore _store;
    private readonly IApiClientRepositoryFactory _clients;
    private readonly IApiKeyCache _cache;

    public ApiKeyService(IApiKeyStore store, IApiClientRepositoryFactory clients, IApiKeyCache cache)
    {
        _store = store;
        _clients = clients;
        _cache = cache;
    }

    public async Task<IssuedKey> IssueAsync(Guid tenantId, Guid clientId, string environment, string? name, DateTime? expiresAt,
        Guid? userId, string? userName, CancellationToken ct = default)
    {
        if (environment is not ("live" or "test")) throw new InvalidOperationException("เลือกระบบ live หรือ test");
        if (expiresAt is { } e && e <= DateTime.UtcNow) throw new InvalidOperationException("วันหมดอายุต้องเป็นวันในอนาคต");
        var client = await _clients.For(tenantId).GetAsync(clientId, ct) ?? throw new InvalidOperationException("ไม่พบผู้เชื่อมต่อ");
        if (client.Status != "Active") throw new InvalidOperationException("ผู้เชื่อมต่อถูกระงับ ออก key ไม่ได้");

        var active = (await _store.ListForClientAsync(tenantId, clientId, ct))
            .Count(k => k.Status == "Active" && k.Environment == environment);
        if (active >= MaxActivePerEnvironment)
            throw new InvalidOperationException($"มี key {environment} ใช้งานอยู่ {active} ตัวแล้ว เพิกถอนตัวเก่าก่อน");

        var key = ApiKeyCodec.Generate(environment);
        var label = string.IsNullOrWhiteSpace(name) ? $"{environment} key" : name.Trim();
        if (label.Length > 100) label = label[..100];
        var row = new ApiKeyRow
        {
            Id = Guid.NewGuid(), KeyId = key.KeyId, TenantId = tenantId, ApiClientId = clientId, Environment = environment,
            Name = label, SecretHash = key.SecretHash, Last4 = key.Last4, ExpiresAt = expiresAt, CreatedByName = userName,
        };
        await _store.InsertAsync(row, userId, ct);
        return new IssuedKey(row.Id, key.FullKey, ApiKeyCodec.Masked(environment, key.KeyId, key.Last4), environment, label);
    }

    public async Task<bool> RevokeAsync(Guid tenantId, Guid clientId, Guid keyId, Guid? userId, string? userName, CancellationToken ct = default)
    {
        var row = (await _store.ListForClientAsync(tenantId, clientId, ct)).FirstOrDefault(k => k.Id == keyId);
        if (row is null) return false;
        var ok = await _store.RevokeAsync(tenantId, clientId, keyId, userId, userName, ct);
        _cache.Forget(row.KeyId);
        return ok;
    }
}
