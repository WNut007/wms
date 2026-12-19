using System.Text.Json;
using System.Text.RegularExpressions;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Platforms;

public sealed class PlatformAppView
{
    public string ChannelCode { get; init; } = "";
    public string ChannelName { get; init; } = "";
    public bool Configured { get; init; }
    public string Environment { get; init; } = "Production";
    public string AppKey { get; init; } = "";
    public bool HasSecret { get; init; }
    public bool HasWebhookSecret { get; init; }
    public string ApiBaseUrl { get; init; } = "";
    public string DefaultApiBaseUrl { get; init; } = "";
    public int RateLimitPerMinute { get; init; } = 600;
    public string? ServiceId { get; init; }
    public DateTime? UpdatedAt { get; init; }
}

public sealed record PlatformAppInput(
    string ChannelCode,
    string Environment,
    string AppKey,
    string? AppSecret,          // blank = keep
    string? WebhookSecret,      // blank = keep
    bool ClearWebhookSecret,
    string? ApiBaseUrl,         // blank = platform default
    int? RateLimitPerMinute,
    string? ServiceId);

// The shops page: developer app keys, connect (OAuth), pause / resume / disconnect.
public interface IPlatformConnectService
{
    Task<IReadOnlyList<PlatformAppView>> GetAppsAsync(Guid tenantId, CancellationToken ct = default);
    Task SaveAppAsync(Guid tenantId, PlatformAppInput input, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<PlatformShopRow>> GetShopsAsync(Guid tenantId, Guid ownerId, CancellationToken ct = default);
    Task<string> BuildConnectUrlAsync(Guid tenantId, string channelCode, string redirectUrl, string state, CancellationToken ct = default);
    Task<Guid> CompleteConnectAsync(Guid tenantId, Guid ownerId, string channelCode, IReadOnlyDictionary<string, string> query,
        Guid? userId, CancellationToken ct = default);
    Task SetPausedAsync(Guid tenantId, Guid ownerId, Guid shopId, bool paused, Guid? userId, CancellationToken ct = default);
    Task DisconnectAsync(Guid tenantId, Guid ownerId, Guid shopId, Guid? userId, CancellationToken ct = default);
}

public sealed class PlatformConnectService : IPlatformConnectService
{
    private static readonly Regex Digits = new("^[0-9]{1,20}$", RegexOptions.Compiled);

    private readonly IOmsRepositoryFactory _repos;
    private readonly PlatformContextFactory _contexts;

    public PlatformConnectService(IOmsRepositoryFactory repos, PlatformContextFactory contexts)
    {
        _repos = repos;
        _contexts = contexts;
    }

    public async Task<IReadOnlyList<PlatformAppView>> GetAppsAsync(Guid tenantId, CancellationToken ct = default)
    {
        var rows = await _repos.Integration(tenantId).GetAppsAsync(ct);
        return PlatformChannels.All.Select(code =>
        {
            var row = rows.Where(r => r.ChannelCode == code).OrderByDescending(r => r.IsActive).FirstOrDefault();
            var adapter = _contexts.Adapter(code);
            var env = row?.Environment ?? "Production";
            return new PlatformAppView
            {
                ChannelCode = code,
                ChannelName = row?.ChannelName ?? code switch { "SHOPEE" => "Shopee", "LAZADA" => "Lazada", _ => "TikTok Shop" },
                Configured = row is { IsActive: true },
                Environment = env,
                AppKey = row?.AppKey ?? "",
                HasSecret = row is not null,
                HasWebhookSecret = row?.WebhookSecretEncrypted is { Length: > 0 },
                ApiBaseUrl = row?.ApiBaseUrl ?? adapter.DefaultApiBaseUrl(env),
                DefaultApiBaseUrl = adapter.DefaultApiBaseUrl(env),
                RateLimitPerMinute = row?.RateLimitPerMinutePerShop ?? 600,
                ServiceId = PlatformContextFactory.ReadExtra(row?.ExtraJson, "serviceId"),
                UpdatedAt = row?.UpdatedAt,
            };
        }).ToList();
    }

    public async Task SaveAppAsync(Guid tenantId, PlatformAppInput i, Guid? userId, CancellationToken ct = default)
    {
        if (!PlatformChannels.IsPlatform(i.ChannelCode)) throw new ArgumentException("ช่องทางไม่ถูกต้อง");
        if (i.Environment is not ("Sandbox" or "Production")) throw new ArgumentException("เลือก Sandbox หรือ Production");
        var key = i.AppKey?.Trim() ?? "";
        if (key.Length is 0 or > 200) throw new ArgumentException("ระบุ App key / Partner ID");
        if (i.ChannelCode == PlatformChannels.Shopee && !Digits.IsMatch(key)) throw new ArgumentException("Shopee Partner ID ต้องเป็นตัวเลข");
        if (i.ChannelCode == PlatformChannels.TikTok && string.IsNullOrWhiteSpace(i.ServiceId)) throw new ArgumentException("TikTok ต้องมี Service ID");
        var secret = i.AppSecret?.Trim();
        if (secret is { Length: > 500 }) throw new ArgumentException("App secret ยาวเกินไป");

        var adapter = _contexts.Adapter(i.ChannelCode);
        var baseUrl = string.IsNullOrWhiteSpace(i.ApiBaseUrl) ? adapter.DefaultApiBaseUrl(i.Environment) : i.ApiBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || baseUrl.Length > 500)
            throw new ArgumentException("API base URL ต้องเป็น https");
        var rate = Math.Clamp(i.RateLimitPerMinute ?? 600, 1, 6000);
        var extra = string.IsNullOrWhiteSpace(i.ServiceId) ? null
            : JsonSerializer.Serialize(new Dictionary<string, string> { ["serviceId"] = i.ServiceId.Trim() });

        await _repos.Integration(tenantId).SaveAppAsync(new PlatformAppSave(
            i.ChannelCode, i.Environment, key,
            string.IsNullOrEmpty(secret) ? null : _contexts.ProtectSecret(secret),
            string.IsNullOrWhiteSpace(i.WebhookSecret) ? null : _contexts.ProtectSecret(i.WebhookSecret.Trim()),
            i.ClearWebhookSecret, baseUrl, rate, extra), userId, ct);
    }

    public Task<IReadOnlyList<PlatformShopRow>> GetShopsAsync(Guid tenantId, Guid ownerId, CancellationToken ct = default) =>
        _repos.Integration(tenantId).GetPlatformShopsAsync(ownerId, ct);

    public async Task<string> BuildConnectUrlAsync(Guid tenantId, string channelCode, string redirectUrl, string state, CancellationToken ct = default)
    {
        var ctx = await _contexts.ForChannelAsync(tenantId, channelCode, ct)
            ?? throw new InvalidOperationException("ยังไม่ได้ตั้งค่า app ของแพลตฟอร์มนี้ (ให้ผู้ดูแลกรอก key ก่อน)");
        return _contexts.Adapter(channelCode).BuildAuthorizeUrl(ctx.App, redirectUrl, state);
    }

    public async Task<Guid> CompleteConnectAsync(Guid tenantId, Guid ownerId, string channelCode, IReadOnlyDictionary<string, string> query,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Integration(tenantId);
        var ctx = await _contexts.ForChannelAsync(tenantId, channelCode, ct)
            ?? throw new InvalidOperationException("ยังไม่ได้ตั้งค่า app ของแพลตฟอร์มนี้");
        try
        {
            var grant = await _contexts.Adapter(channelCode).ExchangeCodeAsync(ctx, query, ct);
            var name = grant.ShopName ?? $"{ctx.App.ChannelCode} {grant.ExternalShopId}";
            var shopId = await repo.UpsertConnectedShopAsync(ownerId, channelCode, grant.ExternalShopId, name, _contexts.Protect(grant), userId, ct);
            await _repos.Shops(tenantId).EnsureDefaultCustomerAsync(ownerId, shopId, userId, ct);
            return shopId;
        }
        finally
        {
            await PlatformContextFactory.FlushCallsAsync(repo, ctx, null, null, ct);
        }
    }

    public async Task SetPausedAsync(Guid tenantId, Guid ownerId, Guid shopId, bool paused, Guid? userId, CancellationToken ct = default)
    {
        var ok = paused
            ? await _repos.Integration(tenantId).SetShopStatusAsync(ownerId, shopId, new[] { "Active" }, "Paused", userId, ct)
            : await _repos.Integration(tenantId).SetShopStatusAsync(ownerId, shopId, new[] { "Paused" }, "Active", userId, ct);
        if (!ok) throw new InvalidOperationException("สถานะร้านเปลี่ยนไปแล้ว ลองโหลดหน้าใหม่");
    }

    // Stops all sync and wipes the shop's tokens; connecting again starts fresh.
    public async Task DisconnectAsync(Guid tenantId, Guid ownerId, Guid shopId, Guid? userId, CancellationToken ct = default)
    {
        if (!await _repos.Integration(tenantId).SetShopStatusAsync(ownerId, shopId,
                new[] { "Active", "Paused", "ReauthRequired", "PendingAuth" }, "Disconnected", userId, ct))
            throw new InvalidOperationException("สถานะร้านเปลี่ยนไปแล้ว ลองโหลดหน้าใหม่");
        await _repos.Integration(tenantId).ClearCredentialAsync(shopId, ct);
    }
}
