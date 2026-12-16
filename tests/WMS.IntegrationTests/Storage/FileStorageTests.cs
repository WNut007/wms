using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using WMS.BLL.Services.Files;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Documents;
using WMS.Domain.Entities.Documents;
using WMS.Web.Services.Storage;

namespace WMS.IntegrationTests.Storage;

// File storage end to end without SQL: real temp directories for the Hot / Cold stores,
// in-memory stand-ins for documents.Files + the lifecycle tables. Covers the request
// adapter (FileStoreDocumentService), FileStore and the nightly FileLifecycleService.
public sealed class FileStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wms-files-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly MemDocs _docs = new();
    private readonly MemLife _life;
    private DateTime _now = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);

    public FileStorageTests()
    {
        Directory.CreateDirectory(_root);
        _life = new MemLife(_docs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string HotDir => Path.Combine(_root, "hot");
    private string ColdDir => Path.Combine(_root, "cold");

    private BlobStoreRegistry Registry(bool withCold = true, int maxMb = 25) => new(Options.Create(new FileStorageOptions
    {
        HotStoreId = 1,
        ColdStoreId = withCold ? (short)2 : null,
        Stores = withCold
            ? new() { new() { Id = 1, Name = "hot", Kind = "Local", RootPath = "" }, new() { Id = 2, Name = "cold", Kind = "Local", RootPath = ColdDir } }
            : new(),
        MaxFileSizeMB = maxMb,
    }), _root, HotDir);

    private (FileStoreDocumentService Svc, FileStore Store, BlobStoreRegistry Reg) New(bool withCold = true, int maxMb = 25)
    {
        var reg = Registry(withCold, maxMb);
        var opts = Options.Create(new FileStorageOptions { MaxFileSizeMB = maxMb });
        var docsF = new Mock<IDocumentRepositoryFactory>();
        docsF.Setup(f => f.For(It.IsAny<Guid>())).Returns(_docs);
        var lifeF = new Mock<IFileLifecycleRepositoryFactory>();
        lifeF.Setup(f => f.For(It.IsAny<Guid>())).Returns(_life);
        var store = new FileStore(reg, docsF.Object, lifeF.Object, opts, NullLogger<FileStore>.Instance, () => _now);

        var tenant = new Mock<ITenantContext>();
        tenant.Setup(t => t.RequireTenantId()).Returns(_tenantId);
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.UserId).Returns(_userId);
        var http = new Mock<IHttpContextAccessor>();
        return (new FileStoreDocumentService(store, docsF.Object, tenant.Object, user.Object, http.Object), store, reg);
    }

    private FileLifecycleService Lifecycle(BlobStoreRegistry reg)
    {
        var docsF = new Mock<IDocumentRepositoryFactory>();
        docsF.Setup(f => f.For(It.IsAny<Guid>())).Returns(_docs);
        var lifeF = new Mock<IFileLifecycleRepositoryFactory>();
        lifeF.Setup(f => f.For(It.IsAny<Guid>())).Returns(_life);
        return new FileLifecycleService(reg, docsF.Object, lifeF.Object, Options.Create(new FileStorageOptions()),
            NullLogger<FileLifecycleService>.Instance, () => _now);
    }

    private static MemoryStream Bytes(string s) => new(System.Text.Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task Upload_WritesOrganisedKey_HashAndRetentionDates_AndLogsUpload()
    {
        var (svc, _, _) = New();
        var owner = Guid.NewGuid();
        var meta = await svc.UploadAsync(Bytes("video"), "pack.webm", "video/webm", "PackTask", Guid.NewGuid().ToString(),
            "PackVideo", "u", default, new FileContext(FileClasses.PackVideo, owner, WarehouseCode: "WH-DM01", DurationSec: 42));

        var row = _docs.Rows[meta.DocumentId];
        Assert.Equal("PackVideo", row.FileClass);
        Assert.Equal(owner, row.OwnerId);
        Assert.StartsWith($"{_tenantId:N}/PackVideo/{owner:N}/2026/12/01/WH-DM01_", row.StorageKey);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData("video"u8.ToArray()), row.Sha256);
        Assert.Equal(_now.AddDays(14), row.MoveToColdAt);
        Assert.Equal(_now.AddDays(180), row.RetainUntil);
        Assert.Equal(42, row.DurationSec);
        Assert.True(row.HasPersonalData);
        Assert.True(File.Exists(Path.Combine(HotDir, row.StorageKey)));
        Assert.Contains(_life.Events, e => e.FileId == row.Id && e.Type == "Uploaded");
    }

    [Fact]
    public async Task Upload_OwnerPolicyOverridesDefault()
    {
        var owner = Guid.NewGuid();
        _life.Policies.Add(new RetentionPolicyRow(Guid.NewGuid(), FileClasses.PackVideo, owner, 7, 60, 0));
        var (svc, _, _) = New();
        var meta = await svc.UploadAsync(Bytes("v"), "a.webm", "video/webm", "PackTask", "1", "PackVideo", "u", default,
            new FileContext(FileClasses.PackVideo, owner));
        Assert.Equal(_now.AddDays(60), _docs.Rows[meta.DocumentId].RetainUntil);
    }

    [Fact]
    public async Task Upload_LegacyCategory_InfersClass()
    {
        var (svc, _, _) = New();
        var meta = await svc.UploadAsync(Bytes("x"), "spec.pdf", "application/pdf", "Product", "SKU-1", "Specification", "u");
        Assert.Equal("Attachment", meta.FileClass);
        Assert.Equal("Specification", meta.Category);
    }

    [Fact]
    public async Task Upload_RejectsExtension_AndOversize_WithoutLeavingBytes()
    {
        var (svc, _, _) = New(maxMb: 1);
        await Assert.ThrowsAsync<StorageValidationException>(() =>
            svc.UploadAsync(Bytes("x"), "evil.exe", "application/octet-stream", "Product", "SKU", "Document", "u"));
        await Assert.ThrowsAsync<StorageValidationException>(() =>
            svc.UploadAsync(new NonSeekable(new byte[2 * 1024 * 1024]), "big.pdf", "application/pdf", "Product", "SKU", "Document", "u"));
        Assert.Empty(_docs.Rows);
        Assert.False(Directory.Exists(HotDir) && Directory.GetFiles(HotDir, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Download_LogsEvent_AndDeleteLeavesTombstone()
    {
        var (svc, _, _) = New();
        var meta = await svc.UploadAsync(Bytes("hello"), "a.pdf", "application/pdf", "Product", "SKU-A", "Document", "u");
        var got = await svc.GetStreamAsync(meta.DocumentId);
        Assert.NotNull(got);
        using (var r = new StreamReader(got!.Value.Stream)) Assert.Equal("hello", await r.ReadToEndAsync());
        Assert.Contains(_life.Events, e => e.Type == "Downloaded" && e.UserId == _userId);

        Assert.True(await svc.DeleteAsync(meta.DocumentId));
        var row = _docs.Rows[meta.DocumentId];
        Assert.Equal("Purged", row.Tier);
        Assert.Equal("Manual", row.PurgeReason);
        Assert.False(File.Exists(Path.Combine(HotDir, row.StorageKey)));
        Assert.Null(await svc.GetStreamAsync(meta.DocumentId));
        Assert.Empty(await svc.ListByEntityAsync("Product", "SKU-A"));
    }

    [Fact]
    public async Task Delete_UnderLegalHold_IsRefused()
    {
        var (svc, _, _) = New();
        var meta = await svc.UploadAsync(Bytes("x"), "a.pdf", "application/pdf", "ChannelOrder", "SO-1", "Document", "u");
        _life.HeldEntities.Add(("ChannelOrder", "SO-1"));
        await Assert.ThrowsAsync<StorageValidationException>(() => svc.DeleteAsync(meta.DocumentId));
        Assert.Null(_docs.Rows[meta.DocumentId].PurgedAt);
    }

    [Fact]
    public async Task Lifecycle_MovesToCold_ThenPurges_AndStillReadableWhileCold()
    {
        var (svc, _, reg) = New();
        var meta = await svc.UploadAsync(Bytes("frame"), "v.webm", "video/webm", "PackTask", "T1", "PackVideo", "u", default,
            new FileContext(FileClasses.PackVideo));
        var key = _docs.Rows[meta.DocumentId].StorageKey;
        var job = Lifecycle(reg);

        _now = _now.AddDays(15);
        var r1 = await job.RunAsync(_tenantId);
        Assert.Equal(1, r1.MovedToCold);
        var row = _docs.Rows[meta.DocumentId];
        Assert.Equal("Cold", row.Tier);
        Assert.Equal((short)2, row.StoreId);
        Assert.False(File.Exists(Path.Combine(HotDir, key)));
        Assert.True(File.Exists(Path.Combine(ColdDir, key)));
        var got = await svc.GetStreamAsync(meta.DocumentId);
        using (var rd = new StreamReader(got!.Value.Stream)) Assert.Equal("frame", await rd.ReadToEndAsync());

        _now = _now.AddDays(170);
        var r2 = await job.RunAsync(_tenantId);
        Assert.Equal(1, r2.Purged);
        Assert.Equal("Policy", _docs.Rows[meta.DocumentId].PurgeReason);
        Assert.False(File.Exists(Path.Combine(ColdDir, key)));
    }

    [Fact]
    public async Task Lifecycle_CorruptCopy_KeepsHot()
    {
        var (svc, _, reg) = New();
        var meta = await svc.UploadAsync(Bytes("frame"), "v.webm", "video/webm", "PackTask", "T1", "PackVideo", "u", default,
            new FileContext(FileClasses.PackVideo));
        _docs.Rows[meta.DocumentId].Sha256 = new byte[32];   // pretend the stored hash differs
        _now = _now.AddDays(15);
        var r = await Lifecycle(reg).RunAsync(_tenantId);
        Assert.Equal(0, r.MovedToCold);
        Assert.Equal(1, r.Failed);
        Assert.Equal("Hot", _docs.Rows[meta.DocumentId].Tier);
        Assert.True(File.Exists(Path.Combine(HotDir, _docs.Rows[meta.DocumentId].StorageKey)));
        Assert.Contains(_life.Events, e => e.Type == "MoveFailed");
    }

    [Fact]
    public async Task Lifecycle_HeldFile_IsNotPurged()
    {
        var (svc, _, reg) = New(withCold: false);
        var meta = await svc.UploadAsync(Bytes("x"), "v.webm", "video/webm", "PackTask", "T9", "PackVideo", "u", default,
            new FileContext(FileClasses.PackVideo));
        _life.HeldEntities.Add(("PackTask", "T9"));
        _now = _now.AddDays(400);
        var r = await Lifecycle(reg).RunAsync(_tenantId);
        Assert.Equal(0, r.Purged);
        Assert.Null(_docs.Rows[meta.DocumentId].PurgedAt);
    }

    [Fact]
    public void Registry_LegacyRootIsStore1_WhenNotConfigured()
    {
        var reg = Registry(withCold: false);
        Assert.Equal((short)1, reg.Hot.Id);
        Assert.Null(reg.Cold);
    }

    // ---------- in-memory stand-ins ----------

    private sealed class NonSeekable : MemoryStream
    {
        public NonSeekable(byte[] b) : base(b) { }
        public override bool CanSeek => false;
    }

    private sealed class MemDocs : IDocumentRepository
    {
        public readonly Dictionary<Guid, DocumentFile> Rows = new();
        public Task<Guid> InsertAsync(DocumentFile e, CancellationToken ct = default) { Rows[e.Id] = e; return Task.FromResult(e.Id); }
        public Task<DocumentFile?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Rows.TryGetValue(id, out var e) && !e.IsArchived ? e : null);
        public Task<IReadOnlyList<DocumentFile>> GetByEntityAsync(string t, string id, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DocumentFile>>(Rows.Values
                .Where(e => e.EntityType == t && e.EntityId == id && !e.IsArchived && e.PurgedAt == null).ToList());
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Rows.Remove(id));
    }

    private sealed class MemLife : IFileLifecycleRepository
    {
        private readonly MemDocs _docs;
        public MemLife(MemDocs docs) => _docs = docs;
        public readonly List<RetentionPolicyRow> Policies = new();
        public readonly List<(string EntityType, string EntityId)> HeldEntities = new();
        public readonly List<(Guid FileId, string Type, Guid? UserId)> Events = new();

        private bool Held(DocumentFile f) => HeldEntities.Contains((f.EntityType, f.EntityId));

        public Task<IReadOnlyList<RetentionPolicyRow>> GetPoliciesAsync(Guid? ownerId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RetentionPolicyRow>>(Policies.Where(p => p.OwnerId == null || p.OwnerId == ownerId).ToList());
        public Task<IReadOnlyList<DocumentFile>> GetDueForColdAsync(DateTime now, int take, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DocumentFile>>(_docs.Rows.Values.Where(f => f.Tier == "Hot" && f.MoveToColdAt <= now).Take(take).ToList());
        public Task<IReadOnlyList<DocumentFile>> GetDueForPurgeAsync(DateTime now, int take, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DocumentFile>>(_docs.Rows.Values
                .Where(f => f.PurgedAt == null && f.RetainUntil <= now && !f.LegalHold && !Held(f)).Take(take).ToList());
        public Task<bool> SetColdAsync(Guid fileId, short storeId, CancellationToken ct = default)
        {
            var f = _docs.Rows[fileId];
            if (f.Tier != "Hot") return Task.FromResult(false);
            f.Tier = "Cold"; f.StoreId = storeId;
            return Task.FromResult(true);
        }
        public Task<bool> MarkPurgedAsync(Guid fileId, string reason, Guid? userId, DateTime now, CancellationToken ct = default)
        {
            var f = _docs.Rows[fileId];
            if (f.PurgedAt != null) return Task.FromResult(false);
            f.Tier = "Purged"; f.PurgedAt = now; f.PurgeReason = reason; f.PurgedBy = userId;
            return Task.FromResult(true);
        }
        public Task<bool> IsHeldAsync(Guid fileId, string entityType, string entityId, Guid? ownerId, CancellationToken ct = default) =>
            Task.FromResult(HeldEntities.Contains((entityType, entityId)));
        public Task LogAsync(Guid fileId, string eventType, Guid? userId, string? clientIp, string? detail, CancellationToken ct = default)
        {
            Events.Add((fileId, eventType, userId));
            return Task.CompletedTask;
        }

        public Task UpsertPolicyAsync(string fileClass, Guid? ownerId, int? c, int? d, Guid? userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteOwnerPolicyAsync(string fileClass, Guid ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RecomputeDatesAsync(string fileClass, Guid? ownerId, int? c, int? d, bool only, DateTime notBefore, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int Files, long Bytes)> CountWouldPurgeAsync(string fileClass, Guid? ownerId, int d, DateTime now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Guid> AddHoldAsync(string scope, Guid? fileId, string? et, string? eid, Guid? ownerId, string reason, Guid? userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> ReleaseHoldAsync(Guid holdId, Guid? userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LegalHoldRow>> GetActiveHoldsAsync(string? et, string? eid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RefreshHoldFlagsAsync(Guid? fileId, string? et, string? eid, Guid? ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEventRow>> GetEventsAsync(Guid fileId, int take, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OwnerStorageUsageRow>> GetUsageAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DocumentFile?> GetFileAsync(Guid fileId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileOwnerRow>> GetOwnersAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileClassStatRow>> GetClassStatsAsync(Guid? ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FileUpcomingRow> GetUpcomingAsync(Guid? ownerId, DateTime now, DateTime until, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LegalHoldListRow>> GetHoldListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PackTaskRef>> FindPackTasksAsync(string orderOrPackNumber, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
