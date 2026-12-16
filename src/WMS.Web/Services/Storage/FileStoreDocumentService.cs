using WMS.BLL.Services.Files;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Documents;
using WMS.Domain.Entities.Documents;

namespace WMS.Web.Services.Storage;

// Request-scoped adapter: the existing IDocumentStorageService API (controllers, Detail-page
// panels) on top of the shared IFileStore. Tenant comes from the cookie, user from
// ICurrentUser, client IP from the request. All bytes go through IFileStore, so every upload
// gets a FileClass, a retention date and an Uploaded event, and every read can be logged.
//
// Delete is a tombstone (bytes removed, row kept with PurgeReason='Manual') so FK references
// (labels, slips, invoices) and the file history stay intact.
public sealed class FileStoreDocumentService : IDocumentStorageService
{
    private readonly IFileStore _files;
    private readonly IDocumentRepositoryFactory _repoFactory;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _currentUser;
    private readonly IHttpContextAccessor _http;

    public FileStoreDocumentService(IFileStore files, IDocumentRepositoryFactory repoFactory,
        ITenantContext tenant, ICurrentUser currentUser, IHttpContextAccessor http)
    {
        _files = files;
        _repoFactory = repoFactory;
        _tenant = tenant;
        _currentUser = currentUser;
        _http = http;
    }

    public async Task<DocumentMetadata> UploadAsync(Stream content, string fileName, string contentType,
        string entityType, string entityId, string category, string uploadedBy,
        CancellationToken ct = default, FileContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(entityType) || string.IsNullOrWhiteSpace(entityId))
            throw new StorageValidationException("Entity type and id are required.");
        var tenantId = _tenant.RequireTenantId();
        var fileClass = context?.FileClass ?? FileClasses.FromCategory(category, entityType);
        try
        {
            var saved = await _files.SaveAsync(tenantId, new NewFile(
                fileClass, entityType, entityId, fileName, contentType,
                OwnerId: context?.OwnerId,
                WarehouseId: context?.WarehouseId ?? _currentUser.WarehouseId,
                CapturedAt: context?.CapturedAt,
                DurationSec: context?.DurationSec,
                Category: string.IsNullOrWhiteSpace(category) ? null : category,
                WarehouseCode: context?.WarehouseCode), content, _currentUser.UserId, ct);
            return ToMetadata(saved, uploadedBy);
        }
        catch (FileValidationException ex)
        {
            throw new StorageValidationException(ex.Message);
        }
    }

    public async Task<DocumentMetadata?> GetMetadataAsync(Guid documentId, CancellationToken ct = default)
    {
        var e = await _repoFactory.For(_tenant.RequireTenantId()).GetByIdAsync(documentId, ct);
        return e is null || e.PurgedAt is not null ? null : ToMetadata(e, "");
    }

    public async Task<(Stream Stream, DocumentMetadata Metadata)?> GetStreamAsync(
        Guid documentId, CancellationToken ct = default, string? logAs = "Downloaded")
    {
        var r = await _files.OpenAsync(_tenant.RequireTenantId(), documentId, _currentUser.UserId,
            ClientIp(), logAs, preferSignedUrl: false, ct);
        if (r.Status != FileOpenStatus.Ok || r.Stream is null || r.File is null) return null;
        return (r.Stream, ToMetadata(r.File, ""));
    }

    public async Task<bool> DeleteAsync(Guid documentId, CancellationToken ct = default)
    {
        try
        {
            return await _files.DeleteAsync(_tenant.RequireTenantId(), documentId, _currentUser.UserId, "Manual", ct);
        }
        catch (FileValidationException ex)
        {
            throw new StorageValidationException(ex.Message);
        }
    }

    public async Task<List<DocumentMetadata>> ListByEntityAsync(string entityType, string entityId, CancellationToken ct = default)
    {
        var rows = await _repoFactory.For(_tenant.RequireTenantId()).GetByEntityAsync(entityType, entityId, ct);
        return rows.Select(r => ToMetadata(r, "")).ToList();
    }

    private string? ClientIp() => _http.HttpContext?.Connection.RemoteIpAddress?.ToString();

    internal static DocumentMetadata ToMetadata(DocumentFile e, string uploadedBy) => new()
    {
        DocumentId = e.Id,
        EntityType = e.EntityType,
        EntityId = e.EntityId,
        FileName = e.FileName,
        ContentType = e.ContentType,
        FileSize = e.FileSize,
        Category = e.Category,
        StorageProvider = e.StorageProvider,
        StorageKey = e.StorageKey,
        UploadedBy = uploadedBy ?? "",
        UploadedAt = e.CreatedAt,
        IsArchived = e.IsArchived,
        FileClass = e.FileClass,
        Tier = e.Tier,
        OwnerId = e.OwnerId,
    };

    public static string ResolveRoot(string configured, string contentRoot) =>
        Path.IsPathRooted(configured) ? configured : Path.GetFullPath(Path.Combine(contentRoot, configured));
}
