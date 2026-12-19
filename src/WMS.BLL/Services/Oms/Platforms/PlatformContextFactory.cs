using System.Text.Json;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Platforms;

// Decrypts what a call needs (app secret, shop token) for the length of one
// unit of work, and writes the call log afterwards. Plaintext never leaves memory.
public sealed class PlatformContextFactory
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly ISecretProtector _secrets;
    private readonly IPlatformHttpClientProvider _http;
    private readonly IPlatformAdapterRegistry _adapters;

    public PlatformContextFactory(IOmsRepositoryFactory repos, ISecretProtector secrets, IPlatformHttpClientProvider http, IPlatformAdapterRegistry adapters)
    {
        _repos = repos;
        _secrets = secrets;
        _http = http;
        _adapters = adapters;
    }

    public IPlatformAdapter Adapter(string channelCode) => _adapters.Get(channelCode);

    public async Task<PlatformCallContext?> ForChannelAsync(Guid tenantId, string channelCode, CancellationToken ct)
    {
        var app = await _repos.Integration(tenantId).GetActiveAppAsync(channelCode, ct);
        return app is null ? null : new PlatformCallContext(ToConfig(app), _http.Get());
    }

    public PlatformAppConfig ToConfig(PlatformAppRow app) => new(
        app.ChannelId,
        app.ChannelCode,
        app.Environment,
        app.AppKey,
        _secrets.Unprotect(app.AppSecretEncrypted),
        app.WebhookSecretEncrypted is { Length: > 0 } w ? _secrets.Unprotect(w) : null,
        app.ApiBaseUrl,
        app.RateLimitPerMinutePerShop,
        ReadExtra(app.ExtraJson, "serviceId"));

    public async Task<PlatformShopAuth?> ShopAuthAsync(Guid tenantId, PlatformShopRow shop, CancellationToken ct)
    {
        var cred = await _repos.Integration(tenantId).GetCredentialAsync(shop.Id, ct);
        if (cred?.AccessTokenEncrypted is not { Length: > 0 } access || shop.ExternalShopId is null) return null;
        try
        {
            return new PlatformShopAuth(shop.ExternalShopId, _secrets.Unprotect(access), ReadExtra(cred.ExtraJson, "shopCipher"));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Encryption keys changed or were lost: the stored token is unreadable; the shop must be reconnected.
            return null;
        }
    }

    public ShopTokens Protect(PlatformTokenGrant g) => new(
        _secrets.Protect(g.AccessToken),
        _secrets.Protect(g.RefreshToken),
        g.AccessExpiresAt,
        g.RefreshExpiresAt,
        g.ShopCipher is null ? null : JsonSerializer.Serialize(new Dictionary<string, string> { ["shopCipher"] = g.ShopCipher }));

    public string UnprotectToken(byte[] data) => _secrets.Unprotect(data);
    public byte[] ProtectSecret(string value) => _secrets.Protect(value);

    public static async Task FlushCallsAsync(IIntegrationRepository repo, PlatformCallContext ctx, Guid? shopId, long? jobId, CancellationToken ct)
    {
        if (ctx.Calls.Count == 0) return;
        var entries = ctx.Calls.Select(c => new ApiCallLogEntry(ctx.App.ChannelId, shopId, "Outbound", c.Endpoint, c.HttpStatus,
            c.DurationMs, c.ErrorCode, c.RequestId, jobId)).ToList();
        ctx.Calls.Clear();
        try { await repo.LogCallsAsync(entries, ct); }
        catch { /* the call log is best effort; never fail the business step over it */ }
    }

    public static string? ReadExtra(string? json, string key)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// Stores a label PDF as a documents.Files row outside an HTTP request (worker).
public interface ILabelFileStore
{
    Task<Guid> SaveAsync(Guid tenantId, Guid parcelId, PlatformLabel label, CancellationToken ct);
}
