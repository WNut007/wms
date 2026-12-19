using Hangfire;
using Microsoft.Extensions.Options;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Services.Storage;

namespace WMS.Web.Services.Oms;

// Where uploaded OMS bulk files live on disk:
//   {Storage:Local:RootPath}/{tenantId:N}/bulkjobs/{jobId:N}{.xlsx|.csv}
//   {Storage:Local:RootPath}/{tenantId:N}/bulkjobs/{jobId:N}-errors.xlsx
// The tenant folder keeps one tenant's files away from another's.
public sealed class OmsBulkFileStore
{
    private readonly string _root;

    public OmsBulkFileStore(IOptions<DocumentStorageOptions> options, IWebHostEnvironment env)
    {
        var configured = options.Value.Local.RootPath;
        _root = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
    }

    public string SourcePath(Guid tenantId, Guid jobId, string fileName)
        => Path.Combine(Folder(tenantId), jobId.ToString("N") + (fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? ".csv" : ".xlsx"));

    public string ErrorPath(Guid tenantId, Guid jobId) => Path.Combine(Folder(tenantId), jobId.ToString("N") + "-errors.xlsx");

    public async Task SaveAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, ct);
    }

    private string Folder(Guid tenantId) => Path.Combine(_root, tenantId.ToString("N"), "bulkjobs");
}

// Hangfire job that applies a validated import / update file after the user
// confirms. The job only runs when the BulkJob is in Applying (set by the
// controller in the same request that enqueues it), so a double click or a
// retry cannot apply the same file twice.
public sealed class OmsBulkJobRunner
{
    private readonly IOmsRepositoryFactory _repos;
    private readonly IOrderImportService _import;
    private readonly OmsBulkFileStore _files;
    private readonly ILogger<OmsBulkJobRunner> _log;

    public OmsBulkJobRunner(IOmsRepositoryFactory repos, IOrderImportService import, OmsBulkFileStore files, ILogger<OmsBulkJobRunner> log)
    {
        _repos = repos;
        _import = import;
        _files = files;
        _log = log;
    }

    [AutomaticRetry(Attempts = 0)]
    [JobDisplayName("OMS bulk job {1}")]
    public async Task ApplyAsync(Guid tenantId, Guid jobId, Guid? userId, CancellationToken ct)
    {
        var jobs = _repos.BulkJobs(tenantId);
        var job = await jobs.GetAsync(jobId, ct);
        if (job is null || job.Status != "Applying" || job.OwnerId is not Guid ownerId) return;

        try
        {
            var path = _files.SourcePath(tenantId, jobId, job.FileName);
            await using var stream = File.OpenRead(path);
            var update = job.Mode == "Update";
            var sheet = OmsExcel.Read(stream, job.FileName, update ? OrderImportColumns.Update : OrderImportColumns.Import);
            if (sheet.Error is not null || sheet.MissingColumns.Count > 0)
            {
                await jobs.FinishAsync(jobId, "Failed", 0, ct);
                return;
            }
            var allOrNothing = job.OnError == "AllOrNothing";
            var result = update
                ? await _import.ApplyUpdateAsync(tenantId, ownerId, OmsExcel.ToUpdateRows(sheet), allOrNothing, userId, ct)
                : await _import.ApplyImportAsync(tenantId, ownerId, OmsExcel.ToImportRows(sheet), allOrNothing, userId, ct);
            await jobs.FinishAsync(jobId, result.Failed ? "Failed" : "Completed", result.AppliedRows, ct);
        }
        catch (Exception e)
        {
            _log.LogError(e, "OMS bulk job {JobId} failed for tenant {TenantId}", jobId, tenantId);
            await jobs.FinishAsync(jobId, "Failed", 0, CancellationToken.None);
        }
    }
}
