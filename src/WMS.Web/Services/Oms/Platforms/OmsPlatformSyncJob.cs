using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Oms.Carriers;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.Stock;

namespace WMS.Web.Services.Oms.Platforms;

// Recurring workers for the marketplace connectors, run for every active tenant:
//   oms-platform-sync      every minute  — token refresh, polling, inbox, label / ship jobs, stock push,
//                                          carrier booking for off-platform orders (+ COD follow-up)
//   oms-platform-tracking  every 30 min  — tracking for parcels on the road
//   oms-billing-collect    hourly        — 3PL billable activities + the day's storage count
// A tenant that fails is logged and skipped so the others still run. Tenants
// with no platform app configured cost one small query each.
public sealed class OmsPlatformSyncJob
{
    public const string SyncJobId = "oms-platform-sync";
    public const string TrackingJobId = "oms-platform-tracking";
    public const string BillingJobId = "oms-billing-collect";

    private readonly IConfiguration _config;
    private readonly IPlatformSyncService _sync;
    private readonly IStockSyncService _stock;
    private readonly ICarrierShippingService _carriers;
    private readonly WMS.BLL.Services.Oms.Returns.IReturnService _returns;
    private readonly WMS.BLL.Services.Oms.Billing.IBillingService _billing;
    private readonly ILogger<OmsPlatformSyncJob> _logger;

    public OmsPlatformSyncJob(IConfiguration config, IPlatformSyncService sync, IStockSyncService stock, ICarrierShippingService carriers,
        WMS.BLL.Services.Oms.Returns.IReturnService returns, WMS.BLL.Services.Oms.Billing.IBillingService billing,
        ILogger<OmsPlatformSyncJob> logger)
    {
        _billing = billing;
        _returns = returns;
        _carriers = carriers;
        _config = config;
        _sync = sync;
        _stock = stock;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    [AutomaticRetry(Attempts = 0)]
    public Task SyncAsync(CancellationToken ct) => ForEachTenantAsync("sync", bothModules: false, async (t, wms, c) =>
    {
        var r = await _sync.RunAsync(t, c);
        if (r.TokensRefreshed + r.ShopsPolled + r.MessagesProcessed + r.JobsRun > 0)
            _logger.LogInformation(
                "OMS platform sync tenant {TenantId}: tokens {Tokens}, shops polled {Shops}, messages {Messages}, jobs {Jobs} ({Failed} failed)",
                t, r.TokensRefreshed, r.ShopsPolled, r.MessagesProcessed, r.JobsRun, r.JobsFailed);

        // Stock push, carrier booking and restocking returns work on our WMS:
        // a tenant with OMS only gets those from its own WMS (external API).
        if (!wms) return;

        // Stock after orders: the new orders are already subtracted from what we push.
        var s = await _stock.RunAsync(t, c);
        if (s.ItemsPushed + s.ItemsFailed + s.ItemsImported > 0)
            _logger.LogInformation("OMS stock sync tenant {TenantId}: pushed {Pushed} ({Failed} failed), listings imported {Imported}",
                t, s.ItemsPushed, s.ItemsFailed, s.ItemsImported);

        var cr = await _carriers.RunAsync(t, c);
        if (cr.Booked + cr.Failed + cr.Tracked > 0)
            _logger.LogInformation("OMS carriers tenant {TenantId}: booked {Booked} ({Failed} failed), tracked {Tracked}",
                t, cr.Booked, cr.Failed, cr.Tracked);

        var rr = await _returns.RunAsync(t, c);
        if (rr.RtsCreated + rr.Restocked + rr.Completed > 0)
            _logger.LogInformation("OMS returns tenant {TenantId}: RTS {Rts}, restocked {Restocked}, completed {Completed}",
                t, rr.RtsCreated, rr.Restocked, rr.Completed);
    }, ct);

    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 0)]
    public Task TrackingAsync(CancellationToken ct) => ForEachTenantAsync("tracking", bothModules: false, async (t, _, c) =>
    {
        var n = await _sync.RunTrackingAsync(t, c);
        if (n > 0) _logger.LogInformation("OMS tracking tenant {TenantId}: {Count} parcels checked", t, n);
    }, ct);

    [DisableConcurrentExecution(timeoutInSeconds: 900)]
    [AutomaticRetry(Attempts = 0)]
    public Task BillingAsync(CancellationToken ct) => ForEachTenantAsync("billing", bothModules: true, async (t, _, c) =>
    {
        var r = await _billing.CollectAsync(t, c);
        if (r.Added + r.Updated + r.Dropped > 0)
            _logger.LogInformation("OMS billing tenant {TenantId}: activities added {Added}, updated {Updated}, dropped {Dropped}",
                t, r.Added, r.Updated, r.Dropped);
    }, ct);

    // Marketplace work runs for tenants with OMS; 3PL billing collects warehouse
    // activities, so it needs our WMS too.
    private async Task ForEachTenantAsync(string what, bool bothModules, Func<Guid, bool, CancellationToken, Task> run, CancellationToken ct)
    {
        var master = _config.GetConnectionString("MasterDb")
            ?? throw new InvalidOperationException("MasterDb connection string is required.");
        List<(Guid Id, bool Wms)> tenants;
        await using (var conn = new SqlConnection(master))
            tenants = (await conn.QueryAsync<(Guid, bool)>(new CommandDefinition(
                "SELECT Id, ModuleWms FROM master.Tenants WHERE Status = 'Active' AND ModuleOms = 1"
                + (bothModules ? " AND ModuleWms = 1;" : ";"), cancellationToken: ct))).AsList();

        foreach (var (tenantId, wms) in tenants)
        {
            try { await run(tenantId, wms, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS platform {What} failed for tenant {TenantId}", what, tenantId);
            }
        }
    }
}
