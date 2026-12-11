using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Billing;

namespace WMS.Web.Services.Billing;

// Hourly: collect billable activities (and the day's storage count) for every active tenant
// with the Billing add-on. What gets collected follows the tenant's plan: WMS feeds warehouse
// work, OMS feeds order work (BillingService.SourcesFor). A tenant that fails is logged and skipped.
public sealed class BillingCollectJob
{
    public const string JobId = "billing-collect";
    // Billing used to run inside the OMS platform job under this id.
    public const string LegacyJobId = "oms-billing-collect";

    private readonly IConfiguration _config;
    private readonly IBillingService _billing;
    private readonly ILogger<BillingCollectJob> _logger;

    public BillingCollectJob(IConfiguration config, IBillingService billing, ILogger<BillingCollectJob> logger)
    {
        _config = config;
        _billing = billing;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 900)]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var master = _config.GetConnectionString("MasterDb")
            ?? throw new InvalidOperationException("MasterDb connection string is required.");
        List<Guid> tenants;
        await using (var conn = new SqlConnection(master))
            tenants = (await conn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM master.Tenants WHERE Status = 'Active' AND ModuleBilling = 1 AND (ModuleWms = 1 OR ModuleOms = 1);",
                cancellationToken: ct))).AsList();

        foreach (var tenantId in tenants)
        {
            try
            {
                var r = await _billing.CollectAsync(tenantId, ct);
                if (r.Added + r.Updated + r.Dropped > 0)
                    _logger.LogInformation("Billing tenant {TenantId}: activities added {Added}, updated {Updated}, dropped {Dropped}",
                        tenantId, r.Added, r.Updated, r.Dropped);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Billing collect failed for tenant {TenantId}", tenantId);
            }
        }
    }
}
