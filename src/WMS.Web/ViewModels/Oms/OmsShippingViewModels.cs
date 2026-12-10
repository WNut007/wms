using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsCarriersViewModel
{
    public LookupItem Owner { get; init; } = default!;
    public IReadOnlyList<CarrierRow> Carriers { get; init; } = Array.Empty<CarrierRow>();
    public IReadOnlyList<CarrierAccountRow> Accounts { get; init; } = Array.Empty<CarrierAccountRow>();
    public IReadOnlyList<CarrierRuleRow> Rules { get; init; } = Array.Empty<CarrierRuleRow>();
    public ISet<string> WithApi { get; init; } = new HashSet<string>();
    public bool CanEdit { get; init; }

    public static string RemitText(string remitTo) => remitTo switch
    {
        "Owner" => "ขนส่งโอนให้เจ้าของสินค้าเอง",
        "Operator" => "ขนส่งโอนให้คลัง แล้วคลังโอนต่อ",
        _ => "ไม่รับ COD",
    };
}

public sealed class OmsCarrierAccountForm
{
    public Guid? Id { get; set; }
    public Guid CarrierId { get; set; }
    public bool Shared { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public bool CodEnabled { get; set; }
    public string CodRemitTo { get; set; } = "None";
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    // "key=value" per line; blank keeps the stored keys.
    public string? Credentials { get; set; }
    public bool ClearCredentials { get; set; }
}

public sealed class OmsCarrierRuleForm
{
    public Guid? Id { get; set; }
    public bool Shared { get; set; }
    public int Priority { get; set; } = 100;
    public string? Province { get; set; }
    public string? PostalCodeFrom { get; set; }
    public string? PostalCodeTo { get; set; }
    public decimal? WeightFromKg { get; set; }
    public decimal? WeightToKg { get; set; }
    // "" = any, "true" = COD only, "false" = prepaid only
    public string? Cod { get; set; }
    public Guid CarrierAccountId { get; set; }
    public bool IsActive { get; set; }
}

public sealed class OmsCodViewModel
{
    public LookupItem Owner { get; init; } = default!;
    public CodSummary Summary { get; init; } = new();
    public IReadOnlyList<CodRow> Rows { get; init; } = Array.Empty<CodRow>();
    public IReadOnlyList<CarrierAccountRow> Accounts { get; init; } = Array.Empty<CarrierAccountRow>();
    public IReadOnlyList<RemittanceRow> Remittances { get; init; } = Array.Empty<RemittanceRow>();
    public string? Status { get; init; }
    public string? Search { get; init; }
    public bool CanEdit { get; init; }

    public static (string Label, string Kind) Cod(string status) => status switch
    {
        "Pending" => ("รอเก็บเงิน", "info"),
        "Collected" => ("เก็บเงินแล้ว รอขนส่งโอน", "warn"),
        "Remitted" => ("ขนส่งโอนแล้ว", "ok"),
        "PaidToOwner" => ("โอนให้เจ้าของแล้ว", "ok"),
        "NotCollected" => ("เก็บเงินไม่ได้", "mute"),
        "Disputed" => ("ยอดไม่ตรง", "error"),
        _ => (status, ""),
    };

    public static (string Label, string Kind) Match(string status) => status switch
    {
        "Matched" => ("ตรงกัน", "ok"),
        "AmountDiffers" => ("ยอดไม่ตรง", "error"),
        "NotFound" => ("ไม่พบพัสดุ", "warn"),
        "AlreadyRemitted" => ("เคยโอนแล้ว", "mute"),
        _ => (status, ""),
    };
}

public sealed class OmsRemittanceResultViewModel
{
    public string AccountName { get; init; } = "";
    public string RemittanceRef { get; init; } = "";
    public IReadOnlyList<RemittanceLineResult> Lines { get; init; } = Array.Empty<RemittanceLineResult>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class OmsParcelLabelViewModel
{
    public ParcelRow Parcel { get; init; } = default!;
    public CarrierLabelContext Context { get; init; } = default!;
    public string OwnerName { get; init; } = "";
}
