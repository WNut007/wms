namespace WMS.BLL.Services.Files;

// Bytes only. Knows nothing about tenants, owners or retention — FileStore does that.
public interface IBlobStore
{
    short Id { get; }
    string Name { get; }
    string Kind { get; }
    // For the settings page: disk path, or host/bucket. Never contains secrets.
    string Location { get; }
    Task PutAsync(string key, Stream data, string contentType, CancellationToken ct);
    Task<Stream?> OpenReadAsync(string key, CancellationToken ct);
    // Null when the store can't sign (local disk) — the app streams the file itself.
    Task<Uri?> GetSignedUrlAsync(string key, TimeSpan ttl, string downloadName, string contentType, CancellationToken ct);
    Task<bool> DeleteAsync(string key, CancellationToken ct);
    Task<bool> ExistsAsync(string key, CancellationToken ct);
}

public interface IBlobStoreRegistry
{
    IBlobStore Hot { get; }
    IBlobStore? Cold { get; }
    IBlobStore Get(short id);
    IReadOnlyList<IBlobStore> All { get; }
}
