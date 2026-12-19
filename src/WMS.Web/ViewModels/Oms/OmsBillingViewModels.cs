using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsBillingViewModel
{
    public required LookupItem Owner { get; init; }
    public required int Year { get; init; }
    public required int Month { get; init; }
    public required IReadOnlyList<UnbilledSummaryRow> Unbilled { get; init; }
    public required IReadOnlyList<BillingRunRow> Runs { get; init; }
    public bool HasActiveCard { get; init; }
    public bool CanCalculate { get; init; }

    public static string MonthName(int month) => new[]
    {
        "", "มกราคม", "กุมภาพันธ์", "มีนาคม", "เมษายน", "พฤษภาคม", "มิถุนายน",
        "กรกฎาคม", "สิงหาคม", "กันยายน", "ตุลาคม", "พฤศจิกายน", "ธันวาคม",
    }[month];

    public static string Period(DateTime from) => $"{MonthName(from.Month)} {from.Year + 543}";

    public static string RunChip(string status) => status switch
    {
        "Calculated" => "warn", "Confirmed" => "info", "Invoiced" => "ok", "Voided" => "", _ => "",
    };
}

public sealed class OmsBillingRunViewModel
{
    public required LookupItem Owner { get; init; }
    public required BillingRunDetail Detail { get; init; }
    public bool CanAuthor { get; init; }    // calculate, manual charges, invoice, void
    public bool CanApprove { get; init; }   // confirm, issue, paid
    public BillingRunRow Run => Detail.Run;
    public bool Editable => Run.Status is "Draft" or "Calculated";
}

public sealed class OmsChargeGridViewModel
{
    public required Guid RunId { get; init; }
    public required IReadOnlyList<ChargeLineRow> Rows { get; init; }
    public required int Total { get; init; }
    public required int Page { get; init; }
    public required int PageSize { get; init; }
    public bool CanDeleteManual { get; init; }
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);

    public static string ChargeType(string t) => t switch
    {
        "Base" => "ค่าบริการ", "Surcharge" => "บวกเพิ่ม", "PassThrough" => "ตามจริง", "MinimumTopUp" => "ขั้นต่ำ", "Manual" => "เพิ่มเอง", _ => t,
    };
}

public sealed class OmsRateCardsViewModel
{
    public required LookupItem Owner { get; init; }
    public required IReadOnlyList<RateCardRow> Cards { get; init; }
    public bool CanEdit { get; init; }

    public static (string Label, string Kind) Status(string s) => s switch
    {
        "Active" => ("ใช้งาน", "ok"), "Draft" => ("ร่าง", "warn"), "Expired" => ("หมดอายุ", ""), _ => (s, ""),
    };
}

public sealed class OmsRateCardViewModel
{
    public required LookupItem Owner { get; init; }
    public required RateCardSet Card { get; init; }
    public bool CanEdit { get; init; }
    public bool Editable => CanEdit && Card.Card.Status != "Expired";
}

public sealed class OmsBillingCreditNoteViewModel
{
    public required BillingCreditNoteRow Note { get; init; }
    public required InvoiceDetail Invoice { get; init; }
    public decimal CreditedBefore { get; init; }
}
