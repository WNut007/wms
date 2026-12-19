using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsVerifyViewModel
{
    public LookupItem Owner { get; init; } = null!;
    public VerifyCounts Counts { get; init; } = new(0, 0, 0);
    public string Tab { get; init; } = "slips";
    public string View { get; init; } = "waiting";
    public string? Search { get; init; }
    public bool AiEnabled { get; init; }
    public bool HasAccounts { get; init; }

    public static (string Label, string Kind) SlipStatus(string s) => s switch
    {
        "Pending" => ("รออ่าน", "info"),
        "Matched" => ("ผ่าน", "ok"),
        "Mismatch" => ("ไม่ตรง", "error"),
        "Duplicate" => ("สลิปซ้ำ", "error"),
        "Unreadable" => ("อ่านไม่ได้", "warn"),
        "Approved" => ("อนุมัติแล้ว", "ok"),
        "Rejected" => ("ปฏิเสธ", "mute"),
        _ => (s, "mute"),
    };

    public static (string Label, string Kind) OrderStatus(string s) => s switch
    {
        "Passed" => ("ผ่าน", "ok"),
        "Flagged" => ("ควรตรวจ", "warn"),
        "Failed" => ("ไม่ผ่าน", "error"),
        _ => ("ยังไม่ตรวจ", "mute"),
    };

    public static string ResultLabel(string r) => r switch { "Pass" => "ผ่าน", "Flag" => "ควรตรวจ", "Fail" => "ไม่ผ่าน", _ => "ผิดพลาด" };
    public static string ResultKind(string r) => r switch { "Pass" => "ok", "Flag" => "warn", "Fail" => "error", _ => "mute" };

    public static string OnFailLabel(string v) => v switch { "Flag" => "แค่แจ้งให้ตรวจ", "Hold" => "พักออเดอร์", "Reject" => "พัก + ถือว่าไม่ผ่าน", _ => v };
}

public sealed class OmsSlipGridViewModel
{
    public IReadOnlyList<PaymentSlipRow> Rows { get; init; } = Array.Empty<PaymentSlipRow>();
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public string View { get; init; } = "waiting";
    public string? Search { get; init; }
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);
}

public sealed class OmsFlaggedGridViewModel
{
    public IReadOnlyList<FlaggedOrderRow> Rows { get; init; } = Array.Empty<FlaggedOrderRow>();
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public string? Search { get; init; }
    public bool CanDecide { get; init; }
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);
}

public sealed class OmsSlipViewModel
{
    public LookupItem Owner { get; init; } = null!;
    public PaymentSlipRow Slip { get; init; } = null!;
    public IReadOnlyList<VerificationResultRow> Checks { get; init; } = Array.Empty<VerificationResultRow>();
    public bool AiEnabled { get; init; }
    public bool CanEdit { get; init; }
    public bool CanDecide { get; init; }
    public bool IsDecided => Slip.MatchStatus is "Approved" or "Rejected";
}

public sealed class OmsVerifySettingsViewModel
{
    public LookupItem Owner { get; init; } = null!;
    public IReadOnlyList<VerificationRuleRow> Rules { get; init; } = Array.Empty<VerificationRuleRow>();
    public IReadOnlyList<OwnerBankAccountRow> Accounts { get; init; } = Array.Empty<OwnerBankAccountRow>();
    public bool AiEnabled { get; init; }
    public bool CanEdit { get; init; }
}
