using Dapper;
using Hangfire;
using WMS.BLL.Services.Files;
using WMS.Common.Multitenancy;

namespace WMS.Web.Infrastructure;

// Nightly file lifecycle (replaces the fixed 10-day PackVideoRetentionCleanupJob):
// for every active tenant, move files past MoveToColdAt to the Cold store (copy, verify
// SHA-256, then delete Hot) and purge files past RetainUntil that are not under legal hold.
// Policies are per FileClass, per owner (documents.RetentionPolicies). One tenant failing
// (e.g. its DB not migrated yet) never stops the others.
public sealed class FileLifecycleJob
{
    public const string JobId = "file-lifecycle";
    public const string LegacyJobId = "pack-video-retention-cleanup";

    private readonly IMasterConnectionFactory _master;
    private readonly IFileLifecycleService _lifecycle;
    private readonly ILogger<FileLifecycleJob> _logger;

    public FileLifecycleJob(IMasterConnectionFactory master, IFileLifecycleService lifecycle, ILogger<FileLifecycleJob> logger)
    {
        _master = master;
        _lifecycle = lifecycle;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 3600)]
    [AutomaticRetry(Attempts = 1)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        IEnumerable<Guid> tenants;
        using (var conn = _master.CreateConnection())
            tenants = await conn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM master.Tenants WHERE Status = 'Active'", cancellationToken: ct));

        foreach (var tenantId in tenants)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await _lifecycle.RunAsync(tenantId, ct);
                _logger.LogInformation(
                    "File lifecycle tenant {TenantId}: {Cold} to cold ({ColdBytes:N0} B), {Purged} purged ({PurgedBytes:N0} B), {Failed} failed",
                    tenantId, r.MovedToCold, r.BytesMoved, r.Purged, r.BytesPurged, r.Failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "File lifecycle failed for tenant {TenantId}", tenantId);
            }
        }
    }

    // Asia/Bangkok on Linux, "SE Asia Standard Time" on Windows.
    public static TimeZoneInfo Bangkok()
    {
        foreach (var id in new[] { "Asia/Bangkok", "SE Asia Standard Time" })
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz)) return tz;
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "ICT", "ICT");
    }
}
