using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.Web.Services.Outbound;

// Hangfire side of allocation rounds.
//   RunWarehouseAsync  enqueued when a round is queued: runs the warehouse's queued rounds one after
//                      the other (the DB allows one Running round per warehouse, so a second copy of
//                      this job for the same warehouse simply finds nothing to claim).
//   TickAsync          recurring every minute, per tenant with WMS: rounds left Running by a restart go
//                      back to Queued, due auto-round rules start their rounds, and every warehouse with
//                      queued rounds gets a worker (in case an enqueue was lost).
public sealed class AllocationRoundJob
{
    public const string JobId = "wms-allocation-rounds";

    private readonly IConfiguration _config;
    private readonly IAllocationRoundService _svc;
    private readonly IAllocRoundRepositoryFactory _repos;
    private readonly ILogger<AllocationRoundJob> _logger;

    public AllocationRoundJob(IConfiguration config, IAllocationRoundService svc, IAllocRoundRepositoryFactory repos, ILogger<AllocationRoundJob> logger)
    {
        _config = config; _svc = svc; _repos = repos; _logger = logger;
    }

    [AutomaticRetry(Attempts = 0)]
    [Queue("default")]
    public async Task RunWarehouseAsync(Guid tenantId, Guid warehouseId, CancellationToken ct)
    {
        var n = await _svc.RunWarehouseAsync(tenantId, warehouseId, ct);
        if (n > 0) _logger.LogInformation("Allocation rounds: {Count} finished in warehouse {Warehouse} (tenant {Tenant})", n, warehouseId, tenantId);
    }

    [DisableConcurrentExecution(timeoutInSeconds: 50)]
    [AutomaticRetry(Attempts = 0)]
    public async Task TickAsync(CancellationToken ct)
    {
        var master = _config.GetConnectionString("MasterDb") ?? throw new InvalidOperationException("MasterDb connection string is required.");
        List<Guid> tenants;
        await using (var conn = new SqlConnection(master))
            tenants = (await conn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM master.Tenants WHERE Status = 'Active' AND ModuleWms = 1;", cancellationToken: ct))).AsList();

        foreach (var tenantId in tenants)
        {
            try
            {
                var repo = _repos.For(tenantId);
                await repo.RequeueStaleAsync(TimeSpan.FromMinutes(10), ct);
                var started = await _svc.RunDueRulesAsync(tenantId, DateTime.UtcNow, ct);
                if (started.Count > 0) _logger.LogInformation("Allocation rules: {Count} rounds queued in tenant {Tenant}", started.Count, tenantId);
                foreach (var wh in await repo.GetWarehousesWithQueuedRoundsAsync(ct))
                    BackgroundJob.Enqueue<AllocationRoundJob>(j => j.RunWarehouseAsync(tenantId, wh, CancellationToken.None));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Allocation round tick failed for tenant {Tenant}", tenantId);
            }
        }
    }
}

public sealed class HangfireAllocationRoundQueue : IAllocationRoundQueue
{
    public void Kick(Guid tenantId, Guid warehouseId) =>
        BackgroundJob.Enqueue<AllocationRoundJob>(j => j.RunWarehouseAsync(tenantId, warehouseId, CancellationToken.None));
}
