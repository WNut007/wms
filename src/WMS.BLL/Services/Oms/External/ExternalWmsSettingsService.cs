using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.External;

// Settings for connections to a customer's own warehouse system: which of our
// warehouse rows it runs (with its own codes), its webhook, its API key. The API
// key and webhook secret are shown once when made; only a hash of the key and
// the encrypted secret are stored.
public interface IExternalWmsSettingsService
{
    Task<IReadOnlyList<ExternalWmsConnectionRow>> GetConnectionsAsync(Guid tenantId, CancellationToken ct = default);
    Task<ExternalWmsConnectionRow?> GetConnectionAsync(Guid tenantId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalWarehouseOption>> GetWarehouseOptionsAsync(Guid tenantId, CancellationToken ct = default);
    Task<ExternalWmsSecrets> CreateAsync(Guid tenantId, ExternalWmsInput input, Guid? userId, CancellationToken ct = default);
    Task<ExternalWmsSecrets> UpdateAsync(Guid tenantId, Guid id, int version, ExternalWmsInput input, bool isActive, bool newWebhookSecret,
        Guid? userId, CancellationToken ct = default);
    Task<string> RotateApiKeyAsync(Guid tenantId, Guid id, Guid? userId, CancellationToken ct = default);
    Task<bool> RequeueAsync(Guid tenantId, Guid id, long outboxId, CancellationToken ct = default);
}

public sealed record ExternalWmsInput(string? Name, string? WebhookUrl, IReadOnlyList<ExternalWarehouseInput> Warehouses);

// Shown once to the person who made them.
public sealed record ExternalWmsSecrets(Guid Id, string? ApiKey, string? WebhookSecret);

public sealed class ExternalWmsOptions
{
    public const string SectionName = "Oms:ExternalWms";
    // Development / tests only: plain http webhooks and webhooks on private addresses.
    public bool AllowHttpWebhooks { get; set; }
    public bool AllowPrivateWebhookAddresses { get; set; }
}

public sealed class ExternalWmsSettingsService : IExternalWmsSettingsService
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly ISecretProtector _secrets;
    private readonly ExternalWmsOptions _options;

    public ExternalWmsSettingsService(IOmsRepositoryFactory repos, ISecretProtector secrets,
        Microsoft.Extensions.Options.IOptions<ExternalWmsOptions> options)
    {
        _repos = repos;
        _secrets = secrets;
        _options = options.Value;
    }

    public Task<IReadOnlyList<ExternalWmsConnectionRow>> GetConnectionsAsync(Guid tenantId, CancellationToken ct = default) =>
        _repos.ExternalWms(tenantId).GetConnectionsAsync(ct);

    public Task<ExternalWmsConnectionRow?> GetConnectionAsync(Guid tenantId, Guid id, CancellationToken ct = default) =>
        _repos.ExternalWms(tenantId).GetConnectionAsync(id, ct);

    public Task<IReadOnlyList<ExternalWarehouseOption>> GetWarehouseOptionsAsync(Guid tenantId, CancellationToken ct = default) =>
        _repos.ExternalWms(tenantId).GetWarehouseOptionsAsync(ct);

    public async Task<ExternalWmsSecrets> CreateAsync(Guid tenantId, ExternalWmsInput input, Guid? userId, CancellationToken ct = default)
    {
        var (name, url, warehouses) = await ValidateAsync(tenantId, null, input, ct);
        var key = ExternalWmsContract.NewApiKey();
        var secret = url is null ? null : ExternalWmsContract.NewWebhookSecret();
        var id = await _repos.ExternalWms(tenantId).CreateConnectionAsync(name, ExternalWmsContract.HashKey(key),
            ExternalWmsContract.Last4(key), url, secret is null ? null : _secrets.Protect(secret), warehouses, userId, ct);
        return new ExternalWmsSecrets(id, key, secret);
    }

    public async Task<ExternalWmsSecrets> UpdateAsync(Guid tenantId, Guid id, int version, ExternalWmsInput input, bool isActive,
        bool newWebhookSecret, Guid? userId, CancellationToken ct = default)
    {
        var current = await _repos.ExternalWms(tenantId).GetConnectionAsync(id, ct) ?? throw new KeyNotFoundException("ไม่พบการเชื่อมต่อ");
        var (name, url, warehouses) = await ValidateAsync(tenantId, id, input, ct);
        // A secret is made when a webhook is set for the first time, or on request.
        var secret = url is not null && (newWebhookSecret || !current.HasWebhookSecret) ? ExternalWmsContract.NewWebhookSecret() : null;
        if (!await _repos.ExternalWms(tenantId).UpdateConnectionAsync(id, version, name, url,
                secret is null ? null : _secrets.Protect(secret), isActive, warehouses, userId, ct))
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
        return new ExternalWmsSecrets(id, null, secret);
    }

    public async Task<string> RotateApiKeyAsync(Guid tenantId, Guid id, Guid? userId, CancellationToken ct = default)
    {
        var key = ExternalWmsContract.NewApiKey();
        if (!await _repos.ExternalWms(tenantId).SetApiKeyAsync(id, ExternalWmsContract.HashKey(key), ExternalWmsContract.Last4(key), userId, ct))
            throw new KeyNotFoundException("ไม่พบการเชื่อมต่อ");
        return key;
    }

    public Task<bool> RequeueAsync(Guid tenantId, Guid id, long outboxId, CancellationToken ct = default) =>
        _repos.ExternalWms(tenantId).RequeueOutboxAsync(id, outboxId, ct);

    private async Task<(string Name, string? Url, IReadOnlyList<ExternalWarehouseInput> Warehouses)> ValidateAsync(
        Guid tenantId, Guid? id, ExternalWmsInput input, CancellationToken ct)
    {
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100) throw new ArgumentException("ตั้งชื่อการเชื่อมต่อ (ไม่เกิน 100 ตัวอักษร)");
        var url = CheckUrl(input.WebhookUrl);

        var warehouses = input.Warehouses
            .Select(w => new ExternalWarehouseInput(w.WarehouseId, w.ExternalCode?.Trim() ?? ""))
            .ToList();
        if (warehouses.Count == 0) throw new ArgumentException("เลือกคลังที่ระบบนี้ดูแลอย่างน้อย 1 คลัง");
        if (warehouses.Any(w => w.ExternalCode.Length is 0 or > 50))
            throw new ArgumentException("ใส่รหัสคลังในระบบของลูกค้าให้ทุกคลัง (ไม่เกิน 50 ตัวอักษร)");
        if (warehouses.Select(w => w.WarehouseId).Distinct().Count() != warehouses.Count
            || warehouses.Select(w => w.ExternalCode.ToUpperInvariant()).Distinct().Count() != warehouses.Count)
            throw new ArgumentException("คลังหรือรหัสคลังซ้ำกัน");

        var options = (await _repos.ExternalWms(tenantId).GetWarehouseOptionsAsync(ct)).ToDictionary(o => o.Id);
        foreach (var w in warehouses)
        {
            if (!options.TryGetValue(w.WarehouseId, out var o)) throw new ArgumentException("ไม่พบคลังที่เลือก");
            if (o.LinkedTo is Guid other && other != id)
                throw new ArgumentException($"คลัง {o.Code} ผูกกับการเชื่อมต่ออื่นอยู่แล้ว");
        }
        return (name, url, warehouses);
    }

    private string? CheckUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length > 500 || !Uri.TryCreate(s, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (_options.AllowHttpWebhooks && uri.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Webhook URL ต้องขึ้นต้นด้วย https:// และไม่มีชื่อผู้ใช้/รหัสผ่านใน URL");
        return uri.ToString();
    }
}
