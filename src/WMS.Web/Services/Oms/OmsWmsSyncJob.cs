using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Oms;

namespace WMS.Web.Services.Oms;

// Recurring (every minute), per active tenant:
//   1. brings OMS fulfilment / channel order statuses up to date with the WMS
//      sales orders (allocated, picking, packed, shipped, cancelled);
//   2. moves cancel requests on (stops what is not picked yet, finishes orders);
//   3. starts / retries allocation for OMS sales orders short of stock;
//   4. re-routes orders held for stock once stock has arrived (each order at
//      most every 10 minutes). Stands in for integration.OutboxEvents until WMS writes
// them (Part C3e). Set-based SQL per tenant; a tenant that fails is logged and
// skipped so the others still sync.
public sealed class OmsWmsSyncJob
{
    public const string JobId = "oms-wms-status-sync";

    private readonly IConfiguration _config;
    private readonly IOrderReleaseService _release;
    private readonly IOrderCancelService _cancel;
    private readonly ILogger<OmsWmsSyncJob> _logger;

    public OmsWmsSyncJob(IConfiguration config, IOrderReleaseService release, IOrderCancelService cancel, ILogger<OmsWmsSyncJob> logger)
    {
        _config = config;
        _release = release;
        _cancel = cancel;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 120)]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var master = _config.GetConnectionString("MasterDb")
            ?? throw new InvalidOperationException("MasterDb connection string is required.");
        List<Guid> tenants;
        await using (var conn = new SqlConnection(master))
            tenants = (await conn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM master.Tenants WHERE Status = 'Active' AND ModuleOms = 1 AND ModuleWms = 1;", cancellationToken: ct))).AsList();

        foreach (var tenantId in tenants)
        {
            try
            {
                var moved = await _release.SyncFromWmsAsync(tenantId, ct);
                if (moved > 0)
                    _logger.LogInformation("OMS sync: {Count} channel orders moved in tenant {TenantId}", moved, tenantId);
                await _cancel.ProcessPendingAsync(tenantId, ct);
                await _release.AllocatePendingAsync(tenantId, ct);
                await _release.RetryStockHoldsAsync(tenantId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS sync failed for tenant {TenantId}", tenantId);
            }
        }
    }
}
