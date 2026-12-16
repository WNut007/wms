namespace WMS.BLL.Services.Files;

// Local disk or a NAS share (UNC path). Keys are '/'-separated and always resolve under RootPath.
public sealed class LocalBlobStore : IBlobStore
{
    private readonly string _root;

    public LocalBlobStore(short id, string name, string rootPath)
    {
        Id = id;
        Name = name;
        _root = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(_root);
    }

    public short Id { get; }
    public string Name { get; }
    public string Kind => "Local";
    public string Location => _root;

    private string Resolve(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid storage key.");
        var abs = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!abs.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Storage key escapes the store root.");
        return abs;
    }

    public async Task PutAsync(string key, Stream data, string contentType, CancellationToken ct)
    {
        var abs = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        // Write to a temp name then move, so a half-written file never sits under the real key.
        var tmp = abs + ".part";
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await data.CopyToAsync(fs, ct);
            File.Move(tmp, abs, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct)
    {
        var abs = Resolve(key);
        if (!File.Exists(abs)) return Task.FromResult<Stream?>(null);
        Stream s = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        return Task.FromResult<Stream?>(s);
    }

    public Task<Uri?> GetSignedUrlAsync(string key, TimeSpan ttl, string downloadName, string contentType, CancellationToken ct) =>
        Task.FromResult<Uri?>(null);

    public Task<bool> DeleteAsync(string key, CancellationToken ct)
    {
        var abs = Resolve(key);
        if (!File.Exists(abs)) return Task.FromResult(false);
        File.Delete(abs);
        return Task.FromResult(true);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(File.Exists(Resolve(key)));
}
