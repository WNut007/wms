using Microsoft.Extensions.Options;

namespace WMS.BLL.Services.Files;

// Built once at startup from FileStorage:Stores. Store 1 always exists: when it is not
// configured (or is a Local store with an empty RootPath) it is the legacy
// Storage:Local:RootPath, so files written before migration 070 (StoreId = 1) keep working
// and Storage__Local__RootPath env overrides still apply.
public sealed class BlobStoreRegistry : IBlobStoreRegistry
{
    private readonly Dictionary<short, IBlobStore> _stores;

    public BlobStoreRegistry(IOptions<FileStorageOptions> options, string contentRoot, string legacyRootPath)
    {
        var o = options.Value;
        var defs = o.Stores.Select(d => d.Kind.Equals("Local", StringComparison.OrdinalIgnoreCase)
                                       && string.IsNullOrWhiteSpace(d.RootPath)
                ? new BlobStoreOptions { Id = d.Id, Name = d.Name, Kind = "Local", RootPath = legacyRootPath }
                : d).ToList();
        if (defs.All(d => d.Id != 1))
            defs.Insert(0, new BlobStoreOptions { Id = 1, Name = "Local disk", Kind = "Local", RootPath = legacyRootPath });

        _stores = new Dictionary<short, IBlobStore>();
        foreach (var d in defs)
        {
            if (_stores.ContainsKey(d.Id))
                throw new InvalidOperationException($"FileStorage: store id {d.Id} is defined twice.");
            _stores[d.Id] = d.Kind.ToUpperInvariant() switch
            {
                "LOCAL" => new LocalBlobStore(d.Id, d.Name, Path.IsPathRooted(d.RootPath)
                    ? d.RootPath : Path.GetFullPath(Path.Combine(contentRoot, d.RootPath))),
                "S3" => new S3BlobStore(d),
                _ => throw new InvalidOperationException($"FileStorage: unknown store kind '{d.Kind}' (use Local or S3)."),
            };
        }

        Hot = Get(o.HotStoreId);
        Cold = o.ColdStoreId is { } c && c != o.HotStoreId ? Get(c) : null;
    }

    public IBlobStore Hot { get; }
    public IBlobStore? Cold { get; }
    public IReadOnlyList<IBlobStore> All => _stores.Values.ToList();

    public IBlobStore Get(short id) =>
        _stores.TryGetValue(id, out var s) ? s
            : throw new InvalidOperationException($"FileStorage: no store with id {id} is configured.");
}
