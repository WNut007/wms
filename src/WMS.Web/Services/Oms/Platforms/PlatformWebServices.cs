using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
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

// Platform shipping labels (PDF) go to the same storage root and documents.Files
// layout as uploaded documents: {root}/{tenantId:N}/Parcel/{parcelId}/{fileId:N}.pdf.
// Runs from background jobs, so the tenant comes in as an argument, not from the
// request, and CreatedBy is NULL (system action).
public sealed class OmsLabelFileStore : ILabelFileStore
{
    private readonly IDocumentRepositoryFactory _docs;
    private readonly string _root;

    public OmsLabelFileStore(IDocumentRepositoryFactory docs, IOptions<DocumentStorageOptions> options, IWebHostEnvironment env)
    {
        _docs = docs;
        var configured = options.Value.Local.RootPath;
        _root = Path.IsPathRooted(configured) ? configured : Path.GetFullPath(Path.Combine(env.ContentRootPath, configured));
    }

    public async Task<Guid> SaveAsync(Guid tenantId, Guid parcelId, PlatformLabel label, CancellationToken ct)
    {
        if (label.Content.Length == 0) throw new InvalidOperationException("Label file is empty.");
        var ext = label.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? ".pdf"
            : (Path.GetExtension(label.FileName) is { Length: > 1 and < 8 } e ? e.ToLowerInvariant() : ".bin");
        var id = Guid.NewGuid();
        var rel = $"{tenantId:N}/Parcel/{parcelId:N}/{id:N}{ext}";
        var abs = Path.GetFullPath(Path.Combine(_root, rel));
        if (!abs.StartsWith(Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Label path escapes storage root.");
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        await File.WriteAllBytesAsync(abs, label.Content, ct);
        try
        {
            await _docs.For(tenantId).InsertAsync(new DocumentFile
            {
                Id = id,
                EntityType = "Parcel",
                EntityId = parcelId.ToString(),
                FileName = string.IsNullOrWhiteSpace(label.FileName) ? $"label-{parcelId:N}{ext}" : label.FileName,
                ContentType = string.IsNullOrWhiteSpace(label.ContentType) ? "application/pdf" : label.ContentType,
                FileSize = label.Content.Length,
                Extension = ext,
                Category = "Label",
                StorageProvider = "Local",
                StorageKey = rel,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = null,
            }, ct);
        }
        catch
        {
            try { File.Delete(abs); } catch { /* best effort */ }
            throw;
        }
        return id;
    }

    // For the label download on the order panel (caller has already checked Owner).
    public async Task<(Stream Stream, DocumentFile File)?> OpenAsync(Guid tenantId, Guid fileId, CancellationToken ct)
    {
        var doc = await _docs.For(tenantId).GetByIdAsync(fileId, ct);
        if (doc is null) return null;
        var abs = Path.GetFullPath(Path.Combine(_root, doc.StorageKey));
        if (!abs.StartsWith(Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase) || !File.Exists(abs)) return null;
        return (new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read), doc);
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
