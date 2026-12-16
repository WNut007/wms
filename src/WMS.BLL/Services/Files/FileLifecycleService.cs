using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WMS.DAL.Repositories.Documents;
using WMS.Domain.Entities.Documents;

namespace WMS.BLL.Services.Files;

public sealed record LifecycleRunResult(int MovedToCold, int Purged, int Failed, long BytesMoved, long BytesPurged);

public sealed record PolicyView(string FileClass, string LabelTh, int? ColdAfterDays, int? DeleteAfterDays,
    bool IsOwnerOverride, int? MinKeepDays, int? DefaultColdAfterDays, int? DefaultDeleteAfterDays);

public interface IFileLifecycleService
{
    // Nightly: Hot -> Cold for due files, then purge expired ones. One tenant per call.
    Task<LifecycleRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);

    Task<IReadOnlyList<PolicyView>> GetPoliciesAsync(Guid tenantId, Guid? ownerId, CancellationToken ct = default);
    Task<(int Files, long Bytes)> PreviewShortenAsync(Guid tenantId, string fileClass, Guid? ownerId, int? deleteAfterDays, CancellationToken ct = default);
    // ownerId null = tenant default. Recomputes dates of affected live files.
    Task SetPolicyAsync(Guid tenantId, string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays, Guid? userId, CancellationToken ct = default);
    // Owner goes back to the tenant default for this class.
    Task ResetOwnerPolicyAsync(Guid tenantId, string fileClass, Guid ownerId, Guid? userId, CancellationToken ct = default);

    // Stop purge for everything attached to a document (order, return, parcel...) e.g. while a claim is open.
    Task<Guid> HoldEntityAsync(Guid tenantId, string entityType, string entityId, string reason, Guid? userId, CancellationToken ct = default);
    Task<Guid> HoldOwnerAsync(Guid tenantId, Guid ownerId, string reason, Guid? userId, CancellationToken ct = default);
    Task ReleaseHoldAsync(Guid tenantId, Guid holdId, Guid? userId, CancellationToken ct = default);
}

public sealed class FileLifecycleService : IFileLifecycleService
{
    private readonly IBlobStoreRegistry _stores;
    private readonly IDocumentRepositoryFactory _docs;
    private readonly IFileLifecycleRepositoryFactory _life;
    private readonly FileStorageOptions _options;
    private readonly ILogger<FileLifecycleService> _logger;
    private readonly Func<DateTime> _clock;

    public FileLifecycleService(IBlobStoreRegistry stores, IDocumentRepositoryFactory docs, IFileLifecycleRepositoryFactory life,
        IOptions<FileStorageOptions> options, ILogger<FileLifecycleService> logger, Func<DateTime>? clock = null)
    {
        _stores = stores;
        _docs = docs;
        _life = life;
        _options = options.Value;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public async Task<LifecycleRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        var repo = _life.For(tenantId);
        var now = _clock();
        int moved = 0, purged = 0, failed = 0;
        long bytesMoved = 0, bytesPurged = 0;
        var batch = Math.Max(1, _options.LifecycleBatchSize);

        // 1. Hot -> Cold (only when a Cold store is configured).
        if (_stores.Cold is { } cold)
        {
            var skip = new HashSet<Guid>();
            while (!ct.IsCancellationRequested)
            {
                var due = (await repo.GetDueForColdAsync(now, batch, ct)).Where(f => !skip.Contains(f.Id)).ToList();
                if (due.Count == 0) break;
                foreach (var f in due)
                {
                    if (await MoveToColdAsync(repo, f, cold, ct)) { moved++; bytesMoved += f.FileSize; }
                    else { failed++; skip.Add(f.Id); }
                }
                if (due.Count < batch) break;
            }
        }

        // 2. Purge what has passed RetainUntil (holds excluded in the query).
        {
            var skip = new HashSet<Guid>();
            while (!ct.IsCancellationRequested)
            {
                var due = (await repo.GetDueForPurgeAsync(now, batch, ct)).Where(f => !skip.Contains(f.Id)).ToList();
                if (due.Count == 0) break;
                foreach (var f in due)
                {
                    if (await PurgeAsync(repo, f, now, ct)) { purged++; bytesPurged += f.FileSize; }
                    else { failed++; skip.Add(f.Id); }
                }
                if (due.Count < batch) break;
            }
        }

        if (moved + purged + failed > 0)
            _logger.LogInformation("File lifecycle tenant {TenantId}: {Moved} moved to cold ({BytesMoved} B), {Purged} purged ({BytesPurged} B), {Failed} failed",
                tenantId, moved, bytesMoved, purged, bytesPurged, failed);
        return new LifecycleRunResult(moved, purged, failed, bytesMoved, bytesPurged);
    }

    // Copy -> verify SHA-256 by reading back -> switch the row -> delete the Hot copy.
    // Any mismatch leaves the Hot copy untouched; the next run tries again.
    private async Task<bool> MoveToColdAsync(IFileLifecycleRepository repo, DocumentFile f, IBlobStore cold, CancellationToken ct)
    {
        var hot = _stores.Get(f.StoreId);
        try
        {
            await using (var src = await hot.OpenReadAsync(f.StorageKey, ct)
                ?? throw new InvalidOperationException("bytes missing in hot store"))
                await cold.PutAsync(f.StorageKey, src, f.ContentType, ct);

            await using (var back = await cold.OpenReadAsync(f.StorageKey, ct)
                ?? throw new InvalidOperationException("copy not found in cold store"))
            {
                var hash = await System.Security.Cryptography.SHA256.HashDataAsync(back, ct);
                if (f.Sha256 is { Length: 32 } expected && !hash.AsSpan().SequenceEqual(expected))
                    throw new InvalidOperationException("SHA-256 mismatch after copy");
            }

            if (!await repo.SetColdAsync(f.Id, cold.Id, ct)) return true;   // someone else moved it
            try { await hot.DeleteAsync(f.StorageKey, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "File {FileId} moved to cold but hot copy not deleted", f.Id); }
            await repo.LogAsync(f.Id, "MovedToCold", null, null, $"{hot.Name} -> {cold.Name}", ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Move to cold failed for file {FileId}", f.Id);
            await SafeLog(repo, f.Id, "MoveFailed", ex.Message, ct);
            return false;
        }
    }

    private async Task<bool> PurgeAsync(IFileLifecycleRepository repo, DocumentFile f, DateTime now, CancellationToken ct)
    {
        try
        {
            await _stores.Get(f.StoreId).DeleteAsync(f.StorageKey, ct);
            if (await repo.MarkPurgedAsync(f.Id, "Policy", null, now, ct))
                await repo.LogAsync(f.Id, "Purged", null, null, $"Policy, retain until {f.RetainUntil:yyyy-MM-dd}", ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Purge failed for file {FileId}", f.Id);
            await SafeLog(repo, f.Id, "PurgeFailed", ex.Message, ct);
            return false;
        }
    }

    private static async Task SafeLog(IFileLifecycleRepository repo, Guid id, string type, string detail, CancellationToken ct)
    {
        try { await repo.LogAsync(id, type, null, null, detail, ct); } catch { /* logging must not stop the run */ }
    }

    public async Task<IReadOnlyList<PolicyView>> GetPoliciesAsync(Guid tenantId, Guid? ownerId, CancellationToken ct = default)
    {
        var rows = await _life.For(tenantId).GetPoliciesAsync(ownerId, ct);
        return FileClasses.All.Select(c =>
        {
            var def = rows.FirstOrDefault(r => r.FileClass == c.Name && r.OwnerId is null);
            var own = ownerId is null ? null : rows.FirstOrDefault(r => r.FileClass == c.Name && r.OwnerId == ownerId);
            var dCold = def is null ? c.ColdAfterDays : def.ColdAfterDays;
            var dDel = def is null ? c.DeleteAfterDays : def.DeleteAfterDays;
            return new PolicyView(c.Name, c.LabelTh,
                own?.ColdAfterDays ?? (own is null ? dCold : null),
                own?.DeleteAfterDays ?? (own is null ? dDel : null),
                own is not null, c.MinKeepDays, dCold, dDel);
        }).ToList();
    }

    public async Task<(int Files, long Bytes)> PreviewShortenAsync(Guid tenantId, string fileClass, Guid? ownerId, int? deleteAfterDays, CancellationToken ct = default)
    {
        if (deleteAfterDays is null) return (0, 0);
        // Files whose new delete date falls inside the grace window: they go on the grace day.
        return await _life.For(tenantId).CountWouldPurgeAsync(FileClasses.Get(fileClass).Name, ownerId, deleteAfterDays.Value,
            _clock().AddDays(_options.ShortenGraceDays), ct);
    }

    public async Task SetPolicyAsync(Guid tenantId, string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays, Guid? userId, CancellationToken ct = default)
    {
        if (!FileClasses.IsKnown(fileClass)) throw new FileValidationException($"Unknown file class '{fileClass}'.");
        var cls = FileClasses.Get(fileClass);
        if (RetentionCalculator.Validate(cls, coldAfterDays, deleteAfterDays) is { } err) throw new FileValidationException(err);
        if (coldAfterDays is { } c && deleteAfterDays is { } d && c == d) coldAfterDays = null;

        var repo = _life.For(tenantId);
        await repo.UpsertPolicyAsync(cls.Name, ownerId, coldAfterDays, deleteAfterDays, userId, ct);
        var grace = _clock().AddDays(_options.ShortenGraceDays);
        // Tenant default: only files whose owner has no override of its own.
        await repo.RecomputeDatesAsync(cls.Name, ownerId, coldAfterDays, deleteAfterDays,
            onlyFilesWithoutOwnerPolicy: ownerId is null, notBefore: grace, ct);
    }

    public async Task ResetOwnerPolicyAsync(Guid tenantId, string fileClass, Guid ownerId, Guid? userId, CancellationToken ct = default)
    {
        var cls = FileClasses.Get(fileClass);
        var repo = _life.For(tenantId);
        if (!await repo.DeleteOwnerPolicyAsync(cls.Name, ownerId, ct)) return;
        var def = (await repo.GetPoliciesAsync(null, ct)).FirstOrDefault(p => p.FileClass == cls.Name);
        var r = RetentionCalculator.Resolve(cls, def is null ? null : new RetentionDays(def.ColdAfterDays, def.DeleteAfterDays), null);
        await repo.RecomputeDatesAsync(cls.Name, ownerId, r.ColdAfterDays, r.DeleteAfterDays, false,
            _clock().AddDays(_options.ShortenGraceDays), ct);
    }

    public async Task<Guid> HoldEntityAsync(Guid tenantId, string entityType, string entityId, string reason, Guid? userId, CancellationToken ct = default)
    {
        var repo = _life.For(tenantId);
        var id = await repo.AddHoldAsync("Entity", null, entityType, entityId, null, reason, userId, ct);
        await repo.RefreshHoldFlagsAsync(null, entityType, entityId, null, ct);
        return id;
    }

    public async Task<Guid> HoldOwnerAsync(Guid tenantId, Guid ownerId, string reason, Guid? userId, CancellationToken ct = default)
    {
        var repo = _life.For(tenantId);
        var id = await repo.AddHoldAsync("Owner", null, null, null, ownerId, reason, userId, ct);
        await repo.RefreshHoldFlagsAsync(null, null, null, ownerId, ct);
        return id;
    }

    public async Task ReleaseHoldAsync(Guid tenantId, Guid holdId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _life.For(tenantId);
        var hold = (await repo.GetActiveHoldsAsync(null, null, ct)).FirstOrDefault(h => h.Id == holdId);
        if (hold is null || !await repo.ReleaseHoldAsync(holdId, userId, ct)) return;
        await repo.RefreshHoldFlagsAsync(hold.FileId, hold.EntityType, hold.EntityId, hold.OwnerId, ct);
    }
}
