using WMS.BLL.Services.Files;
using Dapper;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using WMS.BLL.Services.Oms.Verification;
using WMS.DAL.Repositories.Documents;
using WMS.Web.Services.Storage;

namespace WMS.Web.Services.Oms;

// Every minute, per active tenant: read new slips (when the AI key is set) and run the order rules on
// orders that were never checked. Upload also enqueues ReadSlipAsync so a slip is read within seconds.
public sealed class OmsVerifyJob
{
    public const string JobId = "oms-verify";

    private readonly IConfiguration _config;
    private readonly IVerificationService _verify;
    private readonly ILogger<OmsVerifyJob> _logger;

    public OmsVerifyJob(IConfiguration config, IVerificationService verify, ILogger<OmsVerifyJob> logger)
    {
        _config = config;
        _verify = verify;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var master = _config.GetConnectionString("MasterDb")
            ?? throw new InvalidOperationException("MasterDb connection string is required.");
        List<Guid> tenants;
        await using (var conn = new SqlConnection(master))
            tenants = (await conn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM master.Tenants WHERE Status = 'Active' AND ModuleOms = 1;", cancellationToken: ct))).AsList();

        foreach (var tenantId in tenants)
        {
            try
            {
                var r = await _verify.RunAsync(tenantId, ct);
                if (r.SlipsRead + r.OrdersChecked > 0)
                    _logger.LogInformation("OMS verify tenant {TenantId}: {Slips} slips read, {Orders} orders checked, {Held} held",
                        tenantId, r.SlipsRead, r.OrdersChecked, r.OrdersHeld);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS verify failed for tenant {TenantId}", tenantId);
            }
        }
    }

    [AutomaticRetry(Attempts = 1)]
    public Task ReadSlipAsync(Guid tenantId, Guid ownerId, Guid slipId) =>
        _verify.ReadSlipAsync(tenantId, ownerId, slipId, CancellationToken.None);
}

// Reads a slip's bytes by tenant explicitly (the job has no request, so no tenant context).
public sealed class OmsSlipImageSource : ISlipImageSource
{
    public const long MaxBytes = 10 * 1024 * 1024;
    private readonly IFileStore _files;

    public OmsSlipImageSource(IFileStore files) => _files = files;

    public async Task<(byte[] Bytes, string ContentType)?> LoadAsync(Guid tenantId, Guid fileId, CancellationToken ct = default)
    {
        // Internal read for the AI reader: not logged as a user view.
        var r = await _files.OpenAsync(tenantId, fileId, null, null, logAs: null, preferSignedUrl: false, ct);
        if (r.Status != FileOpenStatus.Ok || r.Stream is null || r.File is null) return null;
        await using var s = r.Stream;
        if (r.File.FileSize > MaxBytes) return null;
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        return ms.Length > MaxBytes ? null : (ms.ToArray(), r.File.ContentType);
    }
}
