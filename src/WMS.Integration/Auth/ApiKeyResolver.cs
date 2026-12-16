using Microsoft.Extensions.Caching.Memory;
using WMS.Common.Multitenancy;
using WMS.Integration.Data;
using WMS.Integration.Keys;

namespace WMS.Integration.Auth;

// Who is calling, after the key checked out.
public sealed record ApiPrincipal(
    Guid TenantId, string KeyId, string Environment, ApiClientAuth Client)
{
    public bool HasScope(string scope) => Client.Scopes.Contains(scope);
}

public sealed record ResolveResult(ApiPrincipal? Principal, string? ErrorCode, string? Message)
{
    public static ResolveResult Fail(string code, string message) => new(null, code, message);
}

// Lets the clients screen drop a revoked key / edited client from this instance's cache at once.
// Other API instances pick the change up within the 60 s cache window.
public interface IApiKeyCache
{
    void Forget(string keyId);
    void ForgetClient(Guid clientId);
}

public interface IApiKeyResolver
{
    Task<ResolveResult> ResolveAsync(string? bearer, string hostEnvironment, CancellationToken ct = default);
}

public sealed class ApiKeyResolver : IApiKeyResolver, IApiKeyCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private readonly IApiKeyStore _store;
    private readonly IApiClientRepositoryFactory _clients;
    private readonly ITenantModuleReader _modules;
    private readonly IMemoryCache _cache;

    public ApiKeyResolver(IApiKeyStore store, IApiClientRepositoryFactory clients, ITenantModuleReader modules, IMemoryCache cache)
    {
        _store = store;
        _clients = clients;
        _modules = modules;
        _cache = cache;
    }

    public async Task<ResolveResult> ResolveAsync(string? bearer, string hostEnvironment, CancellationToken ct = default)
    {
        var parsed = ApiKeyCodec.TryParse(bearer);
        if (parsed is null) return ResolveResult.Fail("unauthorized", "ไม่พบ API key หรือรูปแบบไม่ถูกต้อง (Authorization: Bearer sk_...)");
        if (parsed.Environment != hostEnvironment)
            return ResolveResult.Fail("key_environment_mismatch", hostEnvironment == "live"
                ? "key ทดสอบ (sk_test_) ใช้ได้เฉพาะ sandbox-api.shipcodehub.com"
                : "key จริง (sk_live_) ใช้กับ sandbox ไม่ได้");

        var key = await _cache.GetOrCreateAsync("apikey:" + parsed.KeyId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            return await _store.GetByKeyIdAsync(parsed.KeyId, ct);
        });
        if (key is null || !ApiKeyCodec.Matches(parsed.Secret, key.SecretHash) || key.Environment != parsed.Environment)
            return ResolveResult.Fail("unauthorized", "API key ไม่ถูกต้อง");
        if (key.Status != "Active") return ResolveResult.Fail("key_revoked", "API key นี้ถูกเพิกถอนแล้ว");
        if (key.ExpiresAt is { } exp && exp <= DateTime.UtcNow) return ResolveResult.Fail("key_expired", "API key หมดอายุแล้ว");

        var modules = await _modules.GetAsync(key.TenantId, ct);
        if (!modules.Wms) return ResolveResult.Fail("module_not_licensed", "บัญชีนี้ยังไม่ได้เปิดใช้ WMS");

        var client = await _cache.GetOrCreateAsync("apiclient:" + key.ApiClientId, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            return await _clients.For(key.TenantId).GetForAuthAsync(key.ApiClientId, ct);
        });
        if (client is null) return ResolveResult.Fail("unauthorized", "ไม่พบผู้เชื่อมต่อของ key นี้");
        if (client.Status != "Active") return ResolveResult.Fail("client_suspended", "ผู้เชื่อมต่อนี้ถูกระงับ");

        _ = TouchQuietly(key.KeyId);
        return new ResolveResult(new ApiPrincipal(key.TenantId, key.KeyId, key.Environment, client), null, null);
    }

    private async Task TouchQuietly(string keyId)
    {
        try { await _store.TouchAsync(keyId); } catch { /* LastUsedAt is informational */ }
    }

    public void Forget(string keyId) => _cache.Remove("apikey:" + keyId);
    public void ForgetClient(Guid clientId) => _cache.Remove("apiclient:" + clientId);
}
