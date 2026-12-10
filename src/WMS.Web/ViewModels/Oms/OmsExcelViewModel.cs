using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsExcelViewModel
{
    public string Mode { get; set; } = "import";          // import | update
    public bool IsUpdate => Mode == "update";
    public OmsExcelJobViewModel? Job { get; set; }
    public IReadOnlyList<BulkJob> Recent { get; set; } = Array.Empty<BulkJob>();
}

public sealed class OmsExcelJobViewModel
{
    public required BulkJob Job { get; init; }
    public IReadOnlyList<BulkJobRowView> Rows { get; init; } = Array.Empty<BulkJobRowView>();
    public string? Error { get; init; }                   // file-level problem (unreadable / missing columns)
    public bool IsUpdate => Job.Mode == "Update";

    public static string StatusLabel(string s) => s switch
    {
        "Uploaded" or "Validating" => "กำลังตรวจ",
        "Validated" => "ตรวจแล้ว รอยืนยัน",
        "Applying" => "กำลังบันทึก",
        "Completed" => "เสร็จแล้ว",
        "Failed" => "ไม่สำเร็จ",
        "Cancelled" => "ยกเลิก",
        _ => s,
    };

    public static string StatusKind(string s) => s switch
    {
        "Completed" => "ok",
        "Failed" => "error",
        "Validated" => "info",
        "Applying" or "Validating" or "Uploaded" => "warn",
        _ => "mute",
    };
}
