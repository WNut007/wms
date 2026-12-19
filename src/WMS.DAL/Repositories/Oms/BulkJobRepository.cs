using System.Data;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Domain.Entities.Oms;

namespace WMS.DAL.Repositories.Oms;

// integration.BulkJobs + BulkJobRows. Owner scoping is applied by callers on
// read (GetRecentAsync filters by Owner; the service checks job.OwnerId).
internal sealed class BulkJobRepository : IBulkJobRepository
{
    private const string Columns = @"
        Id, OwnerId, JobType, Mode, FileName, FileUrl, ErrorFileUrl, Status, OnError,
        TotalRows, OkRows, WarningRows, ErrorRows, AppliedRows, StartedAt, FinishedAt,
        CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Version
        FROM integration.BulkJobs";

    private readonly IDbConnection _db;

    public BulkJobRepository(IDbConnection db) => _db = db;

    public Task CreateAsync(BulkJob job, Guid? userId, CancellationToken ct = default)
    {
        if (job.Id == Guid.Empty) job.Id = Guid.NewGuid();
        return _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO integration.BulkJobs (Id, OwnerId, JobType, Mode, FileName, FileUrl, Status, OnError, CreatedBy)
              VALUES (@Id, @OwnerId, @JobType, @Mode, @FileName, @FileUrl, @Status, @OnError, @userId)",
            new { job.Id, job.OwnerId, job.JobType, job.Mode, job.FileName, job.FileUrl, job.Status, job.OnError, userId },
            cancellationToken: ct));
    }

    public Task<BulkJob?> GetAsync(Guid jobId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<BulkJob?>(new CommandDefinition(
            $"SELECT {Columns} WHERE Id = @jobId", new { jobId }, cancellationToken: ct));

    public async Task<IReadOnlyList<BulkJob>> GetRecentAsync(Guid? ownerId, int top, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<BulkJob>(new CommandDefinition(
            $@"SELECT TOP (@top) {Columns}
               WHERE (@ownerId IS NULL OR OwnerId = @ownerId)
               ORDER BY CreatedAt DESC",
            new { ownerId, top = Math.Clamp(top, 1, 200) }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task SaveValidationAsync(Guid jobId, int total, int ok, int warnings, int errors,
        IReadOnlyList<BulkJobRow> rows, string? errorFileUrl, CancellationToken ct = default)
    {
        var opened = EnsureOpen();
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            // Re-validation replaces the previous findings.
            await _db.ExecuteAsync(new CommandDefinition(
                "DELETE FROM integration.BulkJobRows WHERE BulkJobId = @jobId",
                new { jobId }, tx, cancellationToken: ct));

            if (rows.Count > 0)
            {
                await _db.ExecuteAsync(new CommandDefinition(
                    @"INSERT INTO integration.BulkJobRows (BulkJobId, RowNo, Severity, ColumnName, RawValue, ReasonCode, Message)
                      VALUES (@jobId, @RowNo, @Severity, @ColumnName, @RawValue, @ReasonCode, @Message)",
                    rows.Select(r => new
                    {
                        jobId, r.RowNo, r.Severity, r.ColumnName,
                        RawValue = r.RawValue is { Length: > 400 } ? r.RawValue[..400] : r.RawValue,
                        r.ReasonCode,
                        Message = r.Message.Length > 400 ? r.Message[..400] : r.Message,
                    }),
                    tx, cancellationToken: ct));
            }

            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE integration.BulkJobs
                  SET TotalRows = @total, OkRows = @ok, WarningRows = @warnings, ErrorRows = @errors,
                      ErrorFileUrl = @errorFileUrl, Status = 'Validated',
                      UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
                  WHERE Id = @jobId",
                new { jobId, total, ok, warnings, errors, errorFileUrl }, tx, cancellationToken: ct));

            tx?.Commit();
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            // Inside an ambient TransactionScope the connection stays enlisted
            // until the scope ends; otherwise give it back to the pool now.
            if (opened && !hasAmbient) _db.Close();
        }
    }

    public async Task<IReadOnlyList<BulkJobRowView>> GetRowsAsync(Guid jobId, int top, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<BulkJobRowView>(new CommandDefinition(
            @"SELECT TOP (@top) RowNo, Severity, ColumnName, RawValue, ReasonCode, Message
              FROM integration.BulkJobRows WHERE BulkJobId = @jobId
              ORDER BY RowNo, Id",
            new { jobId, top = Math.Clamp(top, 1, 100_000) }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<bool> SetStatusAsync(Guid jobId, string fromStatus, string toStatus, Guid? userId, CancellationToken ct = default)
    {
        var n = await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.BulkJobs
              SET Status = @toStatus,
                  StartedAt = CASE WHEN @toStatus = 'Applying' THEN SYSUTCDATETIME() ELSE StartedAt END,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @jobId AND Status = @fromStatus",
            new { jobId, fromStatus, toStatus, userId }, cancellationToken: ct));
        return n == 1;
    }

    public async Task<bool> StartApplyAsync(Guid jobId, string onError, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.BulkJobs
              SET Status = 'Applying', OnError = @onError, StartedAt = SYSUTCDATETIME(),
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @jobId AND Status = 'Validated'",
            new { jobId, onError, userId }, cancellationToken: ct)) == 1;

    public Task FinishAsync(Guid jobId, string status, int appliedRows, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE integration.BulkJobs
              SET Status = @status, AppliedRows = @appliedRows, FinishedAt = SYSUTCDATETIME(),
                  UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @jobId",
            new { jobId, status, appliedRows }, cancellationToken: ct));

    private bool EnsureOpen()
    {
        if (_db.State == ConnectionState.Open) return false;
        _db.Open();
        return true;
    }
}
