using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Oms;

namespace WMS.Web.Services.Oms;

// Recurring: brings OMS fulfilment / channel order statuses up to date with
// the WMS sales orders (allocated, picking, packed, shipped, cancelled) for
// every active tenant. Stands in for integration.OutboxEvents until WMS writes
// them (Part C3e). Set-based SQL per tenant; a tenant that fails is logged and
// skipped so the others still sync.
public sealed class OmsWmsSyncJob
{
    public const string JobId = "oms-wms-status-sync";

    private readonly IConfiguration _config;
    private readonly IOrderReleaseService _release;
    private readonly ILogger<OmsWmsSyncJob> _logger;

    public OmsWmsSyncJob(IConfiguration config, IOrderReleaseService release, ILogger<OmsWmsSyncJob> logger)
    {
        _config = config;
        _release = release;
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
                "SELECT Id FROM master.Tenants WHERE Status = 'Active';", cancellationToken: ct))).AsList();

        foreach (var tenantId in tenants)
        {
            try
            {
                var moved = await _release.SyncFromWmsAsync(tenantId, ct);
                if (moved > 0)
                    _logger.LogInformation("OMS sync: {Count} channel orders moved in tenant {TenantId}", moved, tenantId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS sync failed for tenant {TenantId}", tenantId);
            }
        }
    }
}
