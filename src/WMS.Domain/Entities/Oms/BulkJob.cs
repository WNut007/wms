namespace WMS.Domain.Entities.Oms;

// integration.BulkJobs — one Excel import / update job. The file is validated
// first; nothing is written until the user confirms, then a Hangfire job applies it.
public sealed class BulkJob : BaseEntity
{
    public Guid? OwnerId { get; set; }
    public string JobType { get; set; } = "";     // OrderImport | OrderUpdate
    public string Mode { get; set; } = "Import";  // Import | Update | Export
    public string FileName { get; set; } = "";
    public string? FileUrl { get; set; }
    public string? ErrorFileUrl { get; set; }
    public string Status { get; set; } = "Uploaded";
    public string OnError { get; set; } = "SkipBadRows";
    public int TotalRows { get; set; }
    public int OkRows { get; set; }
    public int WarningRows { get; set; }
    public int ErrorRows { get; set; }
    public int AppliedRows { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed record BulkJobRow(
    int RowNo, string Severity, string? ColumnName, string? RawValue, string ReasonCode, string Message);
