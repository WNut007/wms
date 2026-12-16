using System.Data;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.Domain.Entities.Documents;

namespace WMS.DAL.Repositories.Documents;

// File lifecycle data (migration 20261216_070): retention policies, legal holds, the
// append-only FileEvents log and the tier / purge state on documents.Files. Every query
// here is written against one of the indexes named in that migration's header.

public sealed record RetentionPolicyRow(
    Guid Id, string FileClass, Guid? OwnerId, int? ColdAfterDays, int? DeleteAfterDays, int Version);

public sealed record FileEventRow(
    long Id, Guid FileId, string EventType, Guid? UserId, string? UserName, DateTime At, string? ClientIp, string? Detail);

public sealed record LegalHoldRow(
    Guid Id, string Scope, Guid? FileId, string? EntityType, string? EntityId, Guid? OwnerId,
    string Reason, DateTime CreatedAt, Guid? CreatedBy);

public sealed record FileOwnerRow(Guid Id, string Code, string Name);
public sealed record FileClassStatRow(string FileClass, string Tier, int FileCount, long Bytes);
public sealed record FileUpcomingRow(long ColdBytes, int ColdFiles, long PurgeBytes, int PurgeFiles);
// Active hold for the settings page: what it covers in words the user knows (SO / pack number, owner code).
public sealed record LegalHoldListRow(Guid Id, string Scope, string? EntityType, string? EntityId, Guid? OwnerId,
    string? OwnerCode, string? SoNumber, string? PackNumber, string Reason, DateTime CreatedAt, string? CreatedByName);
public sealed record PackTaskRef(Guid PackTaskId, string PackNumber, string SoNumber);

public sealed record OwnerStorageUsageRow(Guid? OwnerId, string FileClass, string Tier, int FileCount, long Bytes);

public interface IFileLifecycleRepository
{
    // ----- policies -----
    Task<IReadOnlyList<RetentionPolicyRow>> GetPoliciesAsync(Guid? ownerId, CancellationToken ct = default);
    Task UpsertPolicyAsync(string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteOwnerPolicyAsync(string fileClass, Guid ownerId, CancellationToken ct = default);

    // Recompute MoveToColdAt / RetainUntil for live files of one class (+ owner, NULL = files with
    // no owner policy of their own). Returns rows touched.
    Task<int> RecomputeDatesAsync(string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays,
        bool onlyFilesWithoutOwnerPolicy, DateTime notBefore, CancellationToken ct = default);

    // Preview for the "shorten retention" confirm modal.
    Task<(int Files, long Bytes)> CountWouldPurgeAsync(string fileClass, Guid? ownerId, int deleteAfterDays,
        DateTime now, CancellationToken ct = default);

    // ----- jobs -----
    Task<IReadOnlyList<DocumentFile>> GetDueForColdAsync(DateTime now, int take, CancellationToken ct = default);
    Task<IReadOnlyList<DocumentFile>> GetDueForPurgeAsync(DateTime now, int take, CancellationToken ct = default);
    Task<bool> SetColdAsync(Guid fileId, short storeId, CancellationToken ct = default);
    Task<bool> MarkPurgedAsync(Guid fileId, string reason, Guid? userId, DateTime now, CancellationToken ct = default);

    // ----- holds -----
    Task<Guid> AddHoldAsync(string scope, Guid? fileId, string? entityType, string? entityId, Guid? ownerId,
        string reason, Guid? userId, CancellationToken ct = default);
    Task<bool> ReleaseHoldAsync(Guid holdId, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<LegalHoldRow>> GetActiveHoldsAsync(string? entityType, string? entityId, CancellationToken ct = default);
    Task<bool> IsHeldAsync(Guid fileId, string entityType, string entityId, Guid? ownerId, CancellationToken ct = default);
    // Re-derive Files.LegalHold for every file a hold could touch (after add / release).
    Task<int> RefreshHoldFlagsAsync(Guid? fileId, string? entityType, string? entityId, Guid? ownerId, CancellationToken ct = default);

    // ----- events -----
    Task LogAsync(Guid fileId, string eventType, Guid? userId, string? clientIp, string? detail, CancellationToken ct = default);
    Task<IReadOnlyList<FileEventRow>> GetEventsAsync(Guid fileId, int take, CancellationToken ct = default);
    // Metadata of any file, purged ones included (tombstone display).
    Task<DocumentFile?> GetFileAsync(Guid fileId, CancellationToken ct = default);

    // ----- reports -----
    Task<IReadOnlyList<OwnerStorageUsageRow>> GetUsageAsync(CancellationToken ct = default);

    // ----- settings page -----
    Task<IReadOnlyList<FileOwnerRow>> GetOwnersAsync(CancellationToken ct = default);
    // ownerId NULL = whole tenant.
    Task<IReadOnlyList<FileClassStatRow>> GetClassStatsAsync(Guid? ownerId, CancellationToken ct = default);
    Task<FileUpcomingRow> GetUpcomingAsync(Guid? ownerId, DateTime now, DateTime until, CancellationToken ct = default);
    Task<IReadOnlyList<LegalHoldListRow>> GetHoldListAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PackTaskRef>> FindPackTasksAsync(string orderOrPackNumber, CancellationToken ct = default);
}

public interface IFileLifecycleRepositoryFactory
{
    IFileLifecycleRepository For(Guid tenantId);
}

public sealed class FileLifecycleRepositoryFactory : IFileLifecycleRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public FileLifecycleRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IFileLifecycleRepository For(Guid tenantId) => new FileLifecycleRepository(_connections.CreateConnection(tenantId));
}

internal sealed class FileLifecycleRepository : IFileLifecycleRepository
{
    private readonly IDbConnection _c;
    public FileLifecycleRepository(IDbConnection connection) => _c = connection;

    private Task<int> Exec(string sql, object? p, CancellationToken ct) =>
        _c.ExecuteAsync(new CommandDefinition(sql, p, cancellationToken: ct));

    public async Task<IReadOnlyList<RetentionPolicyRow>> GetPoliciesAsync(Guid? ownerId, CancellationToken ct = default)
    {
        // Tenant defaults + (optionally) one owner's overrides. Uses the two filtered unique indexes.
        var rows = await _c.QueryAsync<RetentionPolicyRow>(new CommandDefinition(@"
SELECT Id, FileClass, OwnerId, ColdAfterDays, DeleteAfterDays, Version
FROM [documents].[RetentionPolicies]
WHERE OwnerId IS NULL OR (@ownerId IS NOT NULL AND OwnerId = @ownerId);", new { ownerId }, cancellationToken: ct));
        return rows.AsList();
    }

    public Task UpsertPolicyAsync(string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays, Guid? userId, CancellationToken ct = default) =>
        Exec(@"
UPDATE [documents].[RetentionPolicies]
   SET ColdAfterDays = @coldAfterDays, DeleteAfterDays = @deleteAfterDays,
       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
 WHERE FileClass = @fileClass AND ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId);
IF @@ROWCOUNT = 0
    INSERT INTO [documents].[RetentionPolicies] (FileClass, OwnerId, ColdAfterDays, DeleteAfterDays, CreatedBy)
    VALUES (@fileClass, @ownerId, @coldAfterDays, @deleteAfterDays, @userId);",
            new { fileClass, ownerId, coldAfterDays, deleteAfterDays, userId }, ct);

    public async Task<bool> DeleteOwnerPolicyAsync(string fileClass, Guid ownerId, CancellationToken ct = default) =>
        await Exec("DELETE FROM [documents].[RetentionPolicies] WHERE FileClass = @fileClass AND OwnerId = @ownerId;",
            new { fileClass, ownerId }, ct) > 0;

    public Task<int> RecomputeDatesAsync(string fileClass, Guid? ownerId, int? coldAfterDays, int? deleteAfterDays,
        bool onlyFilesWithoutOwnerPolicy, DateTime notBefore, CancellationToken ct = default) =>
        // A shortened policy never deletes a file sooner than @notBefore (the 7-day grace).
        // Files already in Cold keep Tier; only their RetainUntil moves.
        Exec(@"
UPDATE f SET
    MoveToColdAt = CASE WHEN @coldAfterDays IS NULL THEN NULL ELSE DATEADD(DAY, @coldAfterDays, f.CapturedAt) END,
    RetainUntil  = CASE WHEN @deleteAfterDays IS NULL THEN NULL
                        WHEN DATEADD(DAY, @deleteAfterDays, f.CapturedAt) < @notBefore
                             AND (f.RetainUntil IS NULL OR f.RetainUntil > @notBefore) THEN @notBefore
                        ELSE DATEADD(DAY, @deleteAfterDays, f.CapturedAt) END
FROM [documents].[Files] f
WHERE f.FileClass = @fileClass AND f.PurgedAt IS NULL
  AND ( (@ownerId IS NOT NULL AND f.OwnerId = @ownerId)
     OR (@ownerId IS NULL AND (@onlyWithout = 0 OR f.OwnerId IS NULL OR NOT EXISTS (
            SELECT 1 FROM [documents].[RetentionPolicies] p WHERE p.FileClass = f.FileClass AND p.OwnerId = f.OwnerId))) );",
            new { fileClass, ownerId, coldAfterDays, deleteAfterDays, onlyWithout = onlyFilesWithoutOwnerPolicy, notBefore }, ct);

    public async Task<(int Files, long Bytes)> CountWouldPurgeAsync(string fileClass, Guid? ownerId, int deleteAfterDays,
        DateTime now, CancellationToken ct = default)
    {
        var r = await _c.QueryFirstAsync<(int, long)>(new CommandDefinition(@"
SELECT COUNT(*), ISNULL(SUM(f.FileSize), 0)
FROM [documents].[Files] f
WHERE f.FileClass = @fileClass AND f.PurgedAt IS NULL AND f.LegalHold = 0
  AND ( (@ownerId IS NOT NULL AND f.OwnerId = @ownerId)
     OR (@ownerId IS NULL AND (f.OwnerId IS NULL OR NOT EXISTS (
            SELECT 1 FROM [documents].[RetentionPolicies] p WHERE p.FileClass = f.FileClass AND p.OwnerId = f.OwnerId))) )
  AND DATEADD(DAY, @deleteAfterDays, f.CapturedAt) <= @now
  AND (f.RetainUntil IS NULL OR f.RetainUntil > @now);",
            new { fileClass, ownerId, deleteAfterDays, now }, cancellationToken: ct));
        return r;
    }

    public async Task<IReadOnlyList<DocumentFile>> GetDueForColdAsync(DateTime now, int take, CancellationToken ct = default)
    {
        // IX_Files_ToCold. A file whose delete date comes first is left to the purge job, unless it
        // is on legal hold (it can't be purged, so it should at least sit on cheap storage).
        var rows = await _c.QueryAsync<DocumentFile>(new CommandDefinition(@"
SELECT TOP (@take) f.*
FROM [documents].[Files] f
WHERE f.Tier = 'Hot' AND f.MoveToColdAt IS NOT NULL AND f.MoveToColdAt <= @now
  AND (f.RetainUntil IS NULL OR f.RetainUntil > @now OR f.LegalHold = 1)
ORDER BY f.MoveToColdAt;", new { now, take }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<DocumentFile>> GetDueForPurgeAsync(DateTime now, int take, CancellationToken ct = default)
    {
        // IX_Files_Purge + the three filtered hold indexes for the NOT EXISTS checks.
        var rows = await _c.QueryAsync<DocumentFile>(new CommandDefinition(@"
SELECT TOP (@take) f.*
FROM [documents].[Files] f
WHERE f.PurgedAt IS NULL AND f.LegalHold = 0 AND f.RetainUntil IS NOT NULL AND f.RetainUntil <= @now
  AND NOT EXISTS (SELECT 1 FROM [documents].[LegalHolds] h WHERE h.ReleasedAt IS NULL AND h.Scope = 'Entity'
                    AND h.EntityType = f.EntityType AND h.EntityId = f.EntityId)
  AND NOT EXISTS (SELECT 1 FROM [documents].[LegalHolds] h WHERE h.ReleasedAt IS NULL AND h.Scope = 'Owner'
                    AND h.OwnerId = f.OwnerId)
  AND NOT EXISTS (SELECT 1 FROM [documents].[LegalHolds] h WHERE h.ReleasedAt IS NULL AND h.Scope = 'File'
                    AND h.FileId = f.Id)
ORDER BY f.RetainUntil;", new { now, take }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<bool> SetColdAsync(Guid fileId, short storeId, CancellationToken ct = default) =>
        await Exec(@"
UPDATE [documents].[Files]
   SET Tier = 'Cold', StoreId = @storeId, StorageProvider = 'Cold', UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
 WHERE Id = @fileId AND Tier = 'Hot';", new { fileId, storeId }, ct) > 0;

    public async Task<bool> MarkPurgedAsync(Guid fileId, string reason, Guid? userId, DateTime now, CancellationToken ct = default) =>
        await Exec(@"
UPDATE [documents].[Files]
   SET Tier = 'Purged', PurgedAt = @now, PurgedBy = @userId, PurgeReason = @reason,
       UpdatedAt = @now, UpdatedBy = @userId, Version = Version + 1
 WHERE Id = @fileId AND PurgedAt IS NULL;", new { fileId, reason, userId, now }, ct) > 0;

    public async Task<Guid> AddHoldAsync(string scope, Guid? fileId, string? entityType, string? entityId, Guid? ownerId,
        string reason, Guid? userId, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await Exec(@"
INSERT INTO [documents].[LegalHolds] (Id, Scope, FileId, EntityType, EntityId, OwnerId, Reason, CreatedBy)
VALUES (@id, @scope, @fileId, @entityType, @entityId, @ownerId, @reason, @userId);",
            new { id, scope, fileId, entityType, entityId, ownerId, reason, userId }, ct);
        return id;
    }

    public async Task<bool> ReleaseHoldAsync(Guid holdId, Guid? userId, CancellationToken ct = default) =>
        await Exec(@"
UPDATE [documents].[LegalHolds] SET ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @userId
 WHERE Id = @holdId AND ReleasedAt IS NULL;", new { holdId, userId }, ct) > 0;

    public async Task<IReadOnlyList<LegalHoldRow>> GetActiveHoldsAsync(string? entityType, string? entityId, CancellationToken ct = default)
    {
        var rows = await _c.QueryAsync<LegalHoldRow>(new CommandDefinition(@"
SELECT Id, Scope, FileId, EntityType, EntityId, OwnerId, Reason, CreatedAt, CreatedBy
FROM [documents].[LegalHolds]
WHERE ReleasedAt IS NULL AND (@entityType IS NULL OR (Scope = 'Entity' AND EntityType = @entityType AND EntityId = @entityId))
ORDER BY CreatedAt DESC;", new { entityType, entityId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<bool> IsHeldAsync(Guid fileId, string entityType, string entityId, Guid? ownerId, CancellationToken ct = default) =>
        await _c.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM [documents].[LegalHolds] h WHERE h.ReleasedAt IS NULL AND (
         (h.Scope = 'File' AND h.FileId = @fileId)
      OR (h.Scope = 'Entity' AND h.EntityType = @entityType AND h.EntityId = @entityId)
      OR (h.Scope = 'Owner' AND @ownerId IS NOT NULL AND h.OwnerId = @ownerId))) THEN 1 ELSE 0 END;",
            new { fileId, entityType, entityId, ownerId }, cancellationToken: ct)) == 1;

    public Task<int> RefreshHoldFlagsAsync(Guid? fileId, string? entityType, string? entityId, Guid? ownerId, CancellationToken ct = default) =>
        Exec(@"
UPDATE f SET LegalHold = CASE WHEN EXISTS (
    SELECT 1 FROM [documents].[LegalHolds] h WHERE h.ReleasedAt IS NULL AND (
         (h.Scope = 'File' AND h.FileId = f.Id)
      OR (h.Scope = 'Entity' AND h.EntityType = f.EntityType AND h.EntityId = f.EntityId)
      OR (h.Scope = 'Owner' AND h.OwnerId = f.OwnerId))) THEN 1 ELSE 0 END
FROM [documents].[Files] f
WHERE f.PurgedAt IS NULL AND (
       (@fileId IS NOT NULL AND f.Id = @fileId)
    OR (@entityType IS NOT NULL AND f.EntityType = @entityType AND f.EntityId = @entityId)
    OR (@ownerId IS NOT NULL AND f.OwnerId = @ownerId));", new { fileId, entityType, entityId, ownerId }, ct);

    public Task LogAsync(Guid fileId, string eventType, Guid? userId, string? clientIp, string? detail, CancellationToken ct = default) =>
        Exec(@"
INSERT INTO [documents].[FileEvents] (FileId, EventType, UserId, ClientIp, Detail)
VALUES (@fileId, @eventType, @userId, @clientIp, @detail);",
            new { fileId, eventType, userId, clientIp, detail = detail is { Length: > 400 } d ? d[..400] : detail }, ct);

    public Task<DocumentFile?> GetFileAsync(Guid fileId, CancellationToken ct = default) =>
        _c.QueryFirstOrDefaultAsync<DocumentFile>(new CommandDefinition(
            "SELECT * FROM [documents].[Files] WHERE Id = @fileId", new { fileId }, cancellationToken: ct));

    public async Task<IReadOnlyList<FileEventRow>> GetEventsAsync(Guid fileId, int take, CancellationToken ct = default)
    {
        var rows = await _c.QueryAsync<FileEventRow>(new CommandDefinition(@"
SELECT TOP (@take) e.Id, e.FileId, e.EventType, e.UserId, COALESCE(u.FullName, u.Email) AS UserName, e.At, e.ClientIp, e.Detail
FROM [documents].[FileEvents] e
LEFT JOIN [security].[Users] u ON u.Id = e.UserId
WHERE e.FileId = @fileId
ORDER BY e.Id DESC;", new { fileId, take }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<OwnerStorageUsageRow>> GetUsageAsync(CancellationToken ct = default)
    {
        // IX_Files_Owner covers (OwnerId, FileClass) + INCLUDE (FileSize, Tier).
        var rows = await _c.QueryAsync<OwnerStorageUsageRow>(new CommandDefinition(@"
SELECT OwnerId, FileClass, Tier, COUNT(*) AS FileCount, ISNULL(SUM(FileSize), 0) AS Bytes
FROM [documents].[Files]
WHERE PurgedAt IS NULL
GROUP BY OwnerId, FileClass, Tier;", cancellationToken: ct));
        return rows.AsList();
    }
    public async Task<IReadOnlyList<FileOwnerRow>> GetOwnersAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<FileOwnerRow>(new CommandDefinition(
            "SELECT Id, Code, Name FROM [master].[Owners] WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<FileClassStatRow>> GetClassStatsAsync(Guid? ownerId, CancellationToken ct = default) =>
        // IX_Files_Owner (OwnerId, FileClass) INCLUDE (FileSize, Tier) WHERE PurgedAt IS NULL.
        (await _c.QueryAsync<FileClassStatRow>(new CommandDefinition(@"
SELECT FileClass, Tier, COUNT(*) AS FileCount, ISNULL(SUM(FileSize), 0) AS Bytes
FROM [documents].[Files]
WHERE PurgedAt IS NULL AND (@ownerId IS NULL OR OwnerId = @ownerId)
GROUP BY FileClass, Tier;", new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<FileUpcomingRow> GetUpcomingAsync(Guid? ownerId, DateTime now, DateTime until, CancellationToken ct = default) =>
        // IX_Files_ToCold / IX_Files_Purge ranges.
        await _c.QueryFirstAsync<FileUpcomingRow>(new CommandDefinition(@"
SELECT
  (SELECT ISNULL(SUM(FileSize), 0) FROM [documents].[Files] WHERE Tier = 'Hot' AND MoveToColdAt IS NOT NULL AND MoveToColdAt <= @until
      AND (@ownerId IS NULL OR OwnerId = @ownerId)) AS ColdBytes,
  (SELECT COUNT(*) FROM [documents].[Files] WHERE Tier = 'Hot' AND MoveToColdAt IS NOT NULL AND MoveToColdAt <= @until
      AND (@ownerId IS NULL OR OwnerId = @ownerId)) AS ColdFiles,
  (SELECT ISNULL(SUM(FileSize), 0) FROM [documents].[Files] WHERE PurgedAt IS NULL AND LegalHold = 0 AND RetainUntil IS NOT NULL
      AND RetainUntil <= @until AND (@ownerId IS NULL OR OwnerId = @ownerId)) AS PurgeBytes,
  (SELECT COUNT(*) FROM [documents].[Files] WHERE PurgedAt IS NULL AND LegalHold = 0 AND RetainUntil IS NOT NULL
      AND RetainUntil <= @until AND (@ownerId IS NULL OR OwnerId = @ownerId)) AS PurgeFiles;",
            new { ownerId, now, until }, cancellationToken: ct));

    public async Task<IReadOnlyList<LegalHoldListRow>> GetHoldListAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<LegalHoldListRow>(new CommandDefinition(@"
SELECT h.Id, h.Scope, h.EntityType, h.EntityId, h.OwnerId, o.Code AS OwnerCode, so.SoNumber, pt.PackNumber,
       h.Reason, h.CreatedAt, COALESCE(u.FullName, u.Email) AS CreatedByName
FROM [documents].[LegalHolds] h
LEFT JOIN [master].[Owners] o ON o.Id = h.OwnerId
LEFT JOIN [outbound].[PackTasks] pt ON h.Scope = 'Entity' AND h.EntityType = 'PackTask' AND pt.Id = TRY_CONVERT(UNIQUEIDENTIFIER, h.EntityId)
LEFT JOIN [outbound].[SalesOrders] so ON so.Id = pt.SalesOrderId
LEFT JOIN [security].[Users] u ON u.Id = h.CreatedBy
WHERE h.ReleasedAt IS NULL
ORDER BY h.CreatedAt DESC;", cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<PackTaskRef>> FindPackTasksAsync(string orderOrPackNumber, CancellationToken ct = default) =>
        (await _c.QueryAsync<PackTaskRef>(new CommandDefinition(@"
SELECT pt.Id AS PackTaskId, pt.PackNumber, so.SoNumber
FROM [outbound].[PackTasks] pt
JOIN [outbound].[SalesOrders] so ON so.Id = pt.SalesOrderId
WHERE so.SoNumber = @no OR pt.PackNumber = @no;", new { no = orderOrPackNumber.Trim() }, cancellationToken: ct))).AsList();
}
