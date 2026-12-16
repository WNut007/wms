namespace WMS.Domain.Entities.Documents;

// Maps to documents.Files. Bytes live on disk under
// Storage.Local.RootPath / StorageKey — this row is metadata only.
// EntityType + EntityId form a loose, string-typed reference so a single
// table covers Product / Warehouse / Customer / future entities without
// per-table joins.
public sealed class DocumentFile : BaseEntity
{
    public string EntityType { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long FileSize { get; set; }
    public string Extension { get; set; } = "";
    public string Category { get; set; } = "Document";
    public string StorageProvider { get; set; } = "Local";
    public string StorageKey { get; set; } = "";
    public bool IsArchived { get; set; }

    // File lifecycle (migration 20261216_070). See WMS.BLL.Services.Files.FileClasses.
    public string FileClass { get; set; } = "Attachment";
    public Guid? OwnerId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string Tier { get; set; } = "Hot";          // Hot / Cold / Purged
    public short StoreId { get; set; } = 1;            // FileStorage:Stores[].Id
    public byte[]? Sha256 { get; set; }
    public DateTime CapturedAt { get; set; }
    public int? DurationSec { get; set; }
    public bool HasPersonalData { get; set; }
    public DateTime? MoveToColdAt { get; set; }
    public DateTime? RetainUntil { get; set; }
    public bool LegalHold { get; set; }
    public DateTime? PurgedAt { get; set; }
    public Guid? PurgedBy { get; set; }
    public string? PurgeReason { get; set; }
}
