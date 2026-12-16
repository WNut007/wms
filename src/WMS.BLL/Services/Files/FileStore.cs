using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WMS.DAL.Repositories.Documents;
using WMS.Domain.Entities.Documents;

namespace WMS.BLL.Services.Files;

public sealed class FileValidationException : Exception
{
    public FileValidationException(string message) : base(message) { }
}

public sealed record NewFile(
    string FileClass,
    string EntityType,
    string EntityId,
    string FileName,
    string ContentType,
    Guid? OwnerId = null,
    Guid? WarehouseId = null,
    DateTime? CapturedAt = null,
    int? DurationSec = null,
    string? Category = null,
    string? WarehouseCode = null);

public enum FileOpenStatus { Ok, NotFound, Purged, BytesMissing }

public sealed record FileOpenResult(FileOpenStatus Status, DocumentFile? File, Stream? Stream = null, Uri? SignedUrl = null);

public interface IFileStore
{
    Task<DocumentFile> SaveAsync(Guid tenantId, NewFile file, Stream data, Guid? userId, CancellationToken ct = default);

    // preferSignedUrl: S3 stores answer with a presigned URL instead of a stream (no bytes through the app).
    // logAs: "Viewed" / "Downloaded" writes a FileEvents row; null = internal read, not logged.
    Task<FileOpenResult> OpenAsync(Guid tenantId, Guid fileId, Guid? userId, string? clientIp, string? logAs,
        bool preferSignedUrl = false, CancellationToken ct = default);

    // User-initiated delete: bytes removed, row kept as a tombstone (PurgeReason) so FKs and history stay.
    Task<bool> DeleteAsync(Guid tenantId, Guid fileId, Guid? userId, string reason = "Manual", CancellationToken ct = default);
}

// The one place that writes file bytes + documents.Files rows. Tenant comes in as an argument so
// background jobs (labels, lifecycle) and HTTP requests share the same code.
//
// Key layout: {tenant:N}/{FileClass}/{owner:N | _shared}/{yyyy}/{MM}/{dd}/{whCode_}{fileId:N}{ext}
public sealed class FileStore : IFileStore
{
    private readonly IBlobStoreRegistry _stores;
    private readonly IDocumentRepositoryFactory _docs;
    private readonly IFileLifecycleRepositoryFactory _life;
    private readonly FileStorageOptions _options;
    private readonly ILogger<FileStore> _logger;
    private readonly HashSet<string> _allowedExt;
    private readonly Func<DateTime> _clock;

    public FileStore(IBlobStoreRegistry stores, IDocumentRepositoryFactory docs, IFileLifecycleRepositoryFactory life,
        IOptions<FileStorageOptions> options, ILogger<FileStore> logger, Func<DateTime>? clock = null)
    {
        _stores = stores;
        _docs = docs;
        _life = life;
        _options = options.Value;
        _logger = logger;
        _allowedExt = new HashSet<string>(_options.AllowedExtensions, StringComparer.OrdinalIgnoreCase);
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public static string BuildKey(Guid tenantId, string fileClass, Guid? ownerId, DateTime capturedAt,
        string? warehouseCode, Guid fileId, string ext)
    {
        var wh = string.IsNullOrWhiteSpace(warehouseCode) ? "" : Sanitize(warehouseCode) + "_";
        var owner = ownerId is { } o ? o.ToString("N") : "_shared";
        return $"{tenantId:N}/{fileClass}/{owner}/{capturedAt:yyyy}/{capturedAt:MM}/{capturedAt:dd}/{wh}{fileId:N}{ext}";
    }

    private static string Sanitize(string raw)
    {
        var s = new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return s.Length > 20 ? s[..20] : s;
    }

    public async Task<DocumentFile> SaveAsync(Guid tenantId, NewFile f, Stream data, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(f.FileName)) throw new FileValidationException("File name is required.");
        if (string.IsNullOrWhiteSpace(f.EntityType) || string.IsNullOrWhiteSpace(f.EntityId))
            throw new FileValidationException("Entity type and id are required.");
        var cls = FileClasses.Get(f.FileClass);
        var ext = (Path.GetExtension(f.FileName) ?? "").ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !_allowedExt.Contains(ext))
            throw new FileValidationException($"Extension '{ext}' is not allowed. Allowed: {string.Join(", ", _options.AllowedExtensions)}.");
        var maxBytes = (long)_options.MaxFileSizeMB * 1024 * 1024;
        if (data.CanSeek && data.Length - data.Position > maxBytes)
            throw new FileValidationException($"File exceeds {_options.MaxFileSizeMB} MB limit.");

        var now = _clock();
        var captured = f.CapturedAt ?? now;
        var id = Guid.NewGuid();
        var key = BuildKey(tenantId, cls.Name, f.OwnerId, captured, f.WarehouseCode, id, ext);
        var store = _stores.Hot;

        var life = _life.For(tenantId);
        var policies = await life.GetPoliciesAsync(f.OwnerId, ct);
        RetentionDays? Pick(Guid? owner) => policies.Where(p => p.FileClass == cls.Name && p.OwnerId == owner)
            .Select(p => new RetentionDays(p.ColdAfterDays, p.DeleteAfterDays)).FirstOrDefault();
        var days = RetentionCalculator.Resolve(cls, Pick(null), f.OwnerId is null ? null : Pick(f.OwnerId));
        var (coldAt, until) = RetentionCalculator.Dates(captured, days);

        using var counted = new HashingReadStream(data, maxBytes);
        await store.PutAsync(key, counted, f.ContentType, ct);

        var entity = new DocumentFile
        {
            Id = id,
            EntityType = f.EntityType,
            EntityId = f.EntityId,
            FileName = f.FileName,
            ContentType = string.IsNullOrWhiteSpace(f.ContentType) ? "application/octet-stream" : f.ContentType,
            FileSize = counted.BytesRead,
            Extension = ext,
            Category = string.IsNullOrWhiteSpace(f.Category) ? cls.Name : f.Category!,
            StorageProvider = store.Kind,
            StorageKey = key,
            FileClass = cls.Name,
            OwnerId = f.OwnerId,
            WarehouseId = f.WarehouseId,
            Tier = "Hot",
            StoreId = store.Id,
            Sha256 = counted.Hash(),
            CapturedAt = captured,
            DurationSec = f.DurationSec,
            HasPersonalData = cls.HasPersonalData,
            MoveToColdAt = coldAt,
            RetainUntil = until,
            CreatedAt = now,
            CreatedBy = userId,
        };

        try
        {
            entity.LegalHold = await life.IsHeldAsync(id, f.EntityType, f.EntityId, f.OwnerId, ct);
            await _docs.For(tenantId).InsertAsync(entity, ct);
            await life.LogAsync(id, "Uploaded", userId, null, $"{cls.Name} {entity.FileSize:N0} B -> {store.Name}", ct);
        }
        catch
        {
            try { await store.DeleteAsync(key, CancellationToken.None); } catch { /* best effort, no orphan if possible */ }
            throw;
        }

        _logger.LogInformation("Saved file {FileId} {Class} ({Bytes} B) for {EntityType}/{EntityId} tenant {TenantId} in store {Store}",
            id, cls.Name, entity.FileSize, f.EntityType, f.EntityId, tenantId, store.Name);
        return entity;
    }

    public async Task<FileOpenResult> OpenAsync(Guid tenantId, Guid fileId, Guid? userId, string? clientIp, string? logAs,
        bool preferSignedUrl = false, CancellationToken ct = default)
    {
        var file = await _docs.For(tenantId).GetByIdAsync(fileId, ct);
        if (file is null) return new FileOpenResult(FileOpenStatus.NotFound, null);
        if (file.PurgedAt is not null) return new FileOpenResult(FileOpenStatus.Purged, file);

        var store = _stores.Get(file.StoreId);
        if (logAs is not null)
            await _life.For(tenantId).LogAsync(fileId, logAs, userId, clientIp, null, ct);

        if (preferSignedUrl)
        {
            var url = await store.GetSignedUrlAsync(file.StorageKey,
                TimeSpan.FromMinutes(_options.SignedUrlMinutes), file.FileName, file.ContentType, ct);
            if (url is not null) return new FileOpenResult(FileOpenStatus.Ok, file, SignedUrl: url);
        }

        var stream = await store.OpenReadAsync(file.StorageKey, ct);
        if (stream is null)
        {
            _logger.LogWarning("File {FileId} row exists but bytes are missing in store {Store} at {Key}", fileId, store.Name, file.StorageKey);
            return new FileOpenResult(FileOpenStatus.BytesMissing, file);
        }
        return new FileOpenResult(FileOpenStatus.Ok, file, stream);
    }

    public async Task<bool> DeleteAsync(Guid tenantId, Guid fileId, Guid? userId, string reason = "Manual", CancellationToken ct = default)
    {
        var file = await _docs.For(tenantId).GetByIdAsync(fileId, ct);
        if (file is null || file.PurgedAt is not null) return false;
        var life = _life.For(tenantId);
        if (file.LegalHold || await life.IsHeldAsync(file.Id, file.EntityType, file.EntityId, file.OwnerId, ct))
            throw new FileValidationException("ไฟล์นี้ถูกล็อกไว้ (legal hold) ลบไม่ได้จนกว่าจะปลดล็อก");
        await _stores.Get(file.StoreId).DeleteAsync(file.StorageKey, ct);
        var ok = await life.MarkPurgedAsync(fileId, reason, userId, _clock(), ct);
        await life.LogAsync(fileId, "Purged", userId, null, reason, ct);
        return ok;
    }
}

// Pass-through read stream that hashes (SHA-256), counts, and enforces the size limit
// while the store copies it — no second pass over the bytes.
internal sealed class HashingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _max;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private byte[]? _final;

    public HashingReadStream(Stream inner, long maxBytes) { _inner = inner; _max = maxBytes; }
    public long BytesRead { get; private set; }
    public byte[] Hash() => _final ??= _hash.GetHashAndReset();

    private int Track(Span<byte> buf, int n)
    {
        if (n > 0)
        {
            BytesRead += n;
            if (BytesRead > _max) throw new FileValidationException($"File exceeds {_max / 1024 / 1024} MB limit.");
            _hash.AppendData(buf[..n]);
        }
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Track(buffer.AsSpan(offset), _inner.Read(buffer, offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await _inner.ReadAsync(buffer, ct);
        return Track(buffer.Span, n);
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
}
