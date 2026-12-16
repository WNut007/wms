namespace WMS.BLL.Services.Files;

// "FileStorage" section. Every store is configured here; secrets (S3 keys) come from env vars
// (FileStorage__Stores__1__SecretKey) — never from the DB or appsettings in production.
//
//   "FileStorage": {
//     "HotStoreId": 1,
//     "ColdStoreId": 2,              // null / missing = no Cold move; files stay Hot until deleted
//     "Stores": [
//       { "Id": 1, "Name": "Local disk", "Kind": "Local", "RootPath": "App_Data/storage" },
//       { "Id": 2, "Name": "Cloudflare R2", "Kind": "S3", "ServiceUrl": "https://<acct>.r2.cloudflarestorage.com",
//         "Bucket": "wms-cold", "Region": "auto", "AccessKey": "", "SecretKey": "", "ForcePathStyle": true },
//       { "Id": 3, "Name": "NAS", "Kind": "Local", "RootPath": "\\\\nas01\\wms-archive" }
//     ]
//   }
//
// Store ids are written on every documents.Files row: never re-use or renumber an id.
public sealed class FileStorageOptions
{
    public const string SectionName = "FileStorage";

    public short HotStoreId { get; set; } = 1;
    public short? ColdStoreId { get; set; }
    public List<BlobStoreOptions> Stores { get; set; } = new();
    public int MaxFileSizeMB { get; set; } = 50;
    public string[] AllowedExtensions { get; set; } =
    {
        ".pdf", ".docx", ".doc", ".xlsx", ".xls", ".csv", ".txt",
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".webm", ".mp4", ".json", ".gz",
    };

    // Nightly lifecycle job (Asia/Bangkok). Batch = rows per query round.
    public string LifecycleCron { get; set; } = "0 1 * * *";
    public int LifecycleBatchSize { get; set; } = 500;
    // A shortened policy never deletes a file sooner than this many days after the change.
    public int ShortenGraceDays { get; set; } = 7;
    // Signed URL lifetime when the store supports it (S3).
    public int SignedUrlMinutes { get; set; } = 5;
}

public sealed class BlobStoreOptions
{
    public short Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "Local";     // Local / S3
    // Local / NAS
    public string RootPath { get; set; } = "";
    // S3-compatible (AWS S3, Cloudflare R2, Wasabi, MinIO)
    public string ServiceUrl { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Region { get; set; } = "us-east-1";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public bool ForcePathStyle { get; set; } = true;
    public string? StorageClass { get; set; }       // e.g. STANDARD_IA / GLACIER_IR on AWS; null = bucket default
}
