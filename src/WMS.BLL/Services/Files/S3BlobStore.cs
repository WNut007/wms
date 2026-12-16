using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace WMS.BLL.Services.Files;

// Any S3-compatible service: AWS S3, Cloudflare R2, Wasabi, MinIO on a NAS.
// Bucket stays private; reads go through short-lived presigned URLs or the app.
public sealed class S3BlobStore : IBlobStore, IDisposable
{
    private readonly AmazonS3Client _s3;
    private readonly string _bucket;
    private readonly string? _storageClass;
    private readonly bool _compat;   // custom endpoint (R2 / Wasabi / MinIO) rather than AWS itself

    public S3BlobStore(BlobStoreOptions o)
    {
        Id = o.Id;
        Name = o.Name;
        _bucket = o.Bucket;
        Location = (string.IsNullOrWhiteSpace(o.ServiceUrl) ? $"s3://{o.Region}" : new Uri(o.ServiceUrl).Host) + "/" + o.Bucket;
        _storageClass = o.StorageClass;
        var cfg = new AmazonS3Config
        {
            ForcePathStyle = o.ForcePathStyle,
            // Non-AWS S3 services don't accept the newer default checksum headers.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        _compat = !string.IsNullOrWhiteSpace(o.ServiceUrl);
        if (_compat) { cfg.ServiceURL = o.ServiceUrl; cfg.AuthenticationRegion = o.Region; }
        else cfg.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(o.Region);
        _s3 = new AmazonS3Client(new BasicAWSCredentials(o.AccessKey, o.SecretKey), cfg);
    }

    public short Id { get; }
    public string Name { get; }
    public string Kind => "S3";
    public string Location { get; }

    public async Task PutAsync(string key, Stream data, string contentType, CancellationToken ct)
    {
        // S3 needs the length up front; spool non-seekable input (hashing wrapper, uploads) to a temp file.
        Stream body = data;
        string? tmp = null;
        if (!data.CanSeek)
        {
            tmp = Path.GetTempFileName();
            body = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            await data.CopyToAsync(body, ct);
            body.Position = 0;
        }
        try
        {
            var req = new PutObjectRequest
            {
                BucketName = _bucket, Key = key, InputStream = body, ContentType = contentType,
                AutoCloseStream = false, DisablePayloadSigning = _compat,
            };
            // R2 / Wasabi / MinIO reject or ignore SSE headers; they encrypt at rest by default.
            if (!_compat) req.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
            if (!string.IsNullOrWhiteSpace(_storageClass)) req.StorageClass = new S3StorageClass(_storageClass);
            await _s3.PutObjectAsync(req, ct);
        }
        finally
        {
            if (tmp is not null) await body.DisposeAsync();
        }
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct)
    {
        try
        {
            var r = await _s3.GetObjectAsync(_bucket, key, ct);
            return r.ResponseStream;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<Uri?> GetSignedUrlAsync(string key, TimeSpan ttl, string downloadName, string contentType, CancellationToken ct)
    {
        var url = _s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _bucket, Key = key, Verb = HttpVerb.GET, Expires = DateTime.UtcNow.Add(ttl),
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentType = contentType,
                ContentDisposition = $"inline; filename*=UTF-8''{Uri.EscapeDataString(downloadName)}",
            },
        });
        return Task.FromResult<Uri?>(new Uri(url));
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct)
    {
        await _s3.DeleteObjectAsync(_bucket, key, ct);
        return true;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try { await _s3.GetObjectMetadataAsync(_bucket, key, ct); return true; }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return false; }
    }

    public void Dispose() => _s3.Dispose();
}
