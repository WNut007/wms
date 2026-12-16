using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using WMS.BLL.Services.Files;
using WMS.BLL.Services.Oms.Platforms;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Documents;
using WMS.Domain.Entities.Documents;
using WMS.Web.Services.Storage;

namespace WMS.Web.Services.Oms.Platforms;

// App secrets and shop tokens are encrypted with ASP.NET Core Data Protection.
// The key ring lives outside the tenant databases (DataProtection:KeysPath in
// production) so a stolen database copy can't be used against a platform.
public sealed class DataProtectionSecretProtector : ISecretProtector
{
    public const string Purpose = "WMS.Oms.PlatformSecrets.v1";
    private readonly IDataProtector _protector;

    public DataProtectionSecretProtector(IDataProtectionProvider provider) =>
        _protector = provider.CreateProtector(Purpose);

    public byte[] Protect(string plaintext) =>
        _protector.Protect(System.Text.Encoding.UTF8.GetBytes(plaintext));

    public string Unprotect(byte[] ciphertext) =>
        System.Text.Encoding.UTF8.GetString(_protector.Unprotect(ciphertext));
}

public sealed class HttpClientPlatformProvider : IPlatformHttpClientProvider
{
    public const string ClientName = "oms-platform";
    private readonly IHttpClientFactory _factory;
    public HttpClientPlatformProvider(IHttpClientFactory factory) => _factory = factory;
    public HttpClient Get() => _factory.CreateClient(ClientName);
}

// Platform / carrier shipping labels (PDF). Runs from background jobs, so the tenant comes in
// as an argument and CreatedBy is NULL (system action). Goes through IFileStore so labels get
// FileClass ShippingLabel, the parcel's owner + warehouse, and the owner's retention policy.
public sealed class OmsLabelFileStore : ILabelFileStore
{
    private readonly IFileStore _files;
    private readonly ITenantConnectionFactory _db;

    public OmsLabelFileStore(IFileStore files, ITenantConnectionFactory db)
    {
        _files = files;
        _db = db;
    }

    public async Task<Guid> SaveAsync(Guid tenantId, Guid parcelId, PlatformLabel label, CancellationToken ct)
    {
        if (label.Content.Length == 0) throw new InvalidOperationException("Label file is empty.");
        var ext = label.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf"
            : (Path.GetExtension(label.FileName) is { Length: > 1 and < 8 } e ? e.ToLowerInvariant() : ".pdf");
        var fileName = string.IsNullOrWhiteSpace(label.FileName) ? $"label-{parcelId:N}{ext}" : label.FileName;
        if (!fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) fileName += ext;

        LabelCtx? ctx;
        using (var conn = _db.CreateConnection(tenantId))
        {
            ctx = await conn.QuerySingleOrDefaultAsync<LabelCtx>(new CommandDefinition(@"
SELECT fo.OwnerId, fo.WarehouseId, w.Code AS WhCode
FROM [shipping].[Parcels] p
JOIN [oms].[FulfillmentOrders] fo ON fo.Id = p.FulfillmentOrderId
JOIN [master].[Warehouses] w ON w.Id = fo.WarehouseId
WHERE p.Id = @parcelId", new { parcelId }, cancellationToken: ct));
        }

        using var ms = new MemoryStream(label.Content, writable: false);
        var saved = await _files.SaveAsync(tenantId, new NewFile(
            FileClasses.ShippingLabel, "Parcel", parcelId.ToString(), fileName,
            string.IsNullOrWhiteSpace(label.ContentType) ? "application/pdf" : label.ContentType,
            OwnerId: ctx?.OwnerId, WarehouseId: ctx?.WarehouseId, Category: "Label",
            WarehouseCode: ctx?.WhCode), ms, userId: null, ct);
        return saved.Id;
    }

    // For the label download on the order panel (caller has already checked Owner).
    public async Task<(Stream Stream, DocumentFile File)?> OpenAsync(Guid tenantId, Guid fileId, Guid? userId, string? clientIp, CancellationToken ct)
    {
        var r = await _files.OpenAsync(tenantId, fileId, userId, clientIp, "Downloaded", preferSignedUrl: false, ct);
        return r.Status == FileOpenStatus.Ok && r.Stream is not null && r.File is not null ? (r.Stream, r.File) : null;
    }

    private sealed class LabelCtx
    {
        public Guid OwnerId { get; set; }
        public Guid WarehouseId { get; set; }
        public string WhCode { get; set; } = "";
    }
}

// Webhook URLs carry the tenant code (/hooks/oms/{channel}/{tenantCode}); this
// turns it into the tenant id. Only Active tenants resolve. Cached 5 minutes.
public interface IOmsTenantResolver
{
    Task<Guid?> ResolveAsync(string tenantCode, CancellationToken ct);
}

public sealed class OmsTenantResolver : IOmsTenantResolver
{
    private readonly IMasterConnectionFactory _master;
    private readonly IMemoryCache _cache;

    public OmsTenantResolver(IMasterConnectionFactory master, IMemoryCache cache)
    {
        _master = master;
        _cache = cache;
    }

    public async Task<Guid?> ResolveAsync(string tenantCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantCode) || tenantCode.Length > 20) return null;
        var key = "oms:tenantcode:" + tenantCode.ToUpperInvariant();
        if (_cache.TryGetValue<Guid>(key, out var hit)) return hit;
        using var conn = _master.CreateConnection();
        var id = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT Id FROM master.Tenants WHERE Code = @code AND Status = 'Active' AND ModuleOms = 1;",
            new { code = tenantCode }, cancellationToken: ct));
        if (id is { } v) _cache.Set(key, v, TimeSpan.FromMinutes(5));
        return id;
    }
}
