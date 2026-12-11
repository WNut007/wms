using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsTaxDocsViewModel
{
    public required LookupItem Owner { get; init; }
    public required TaxDocCounts Counts { get; init; }
    public required string Tab { get; init; }   // docs | requests
    public string? Search { get; init; }
    public string? DocType { get; init; }
    public string? Status { get; init; }
    public bool HasProfile { get; init; }
    public IReadOnlyList<BuyerInvoiceRequestRow> Requests { get; init; } = Array.Empty<BuyerInvoiceRequestRow>();
    public bool CanEdit { get; init; }

    public static (string Label, string Kind) DocStatus(string s) => s switch
    {
        "Issued" => ("ใช้อยู่", "ok"), "Cancelled" => ("ยกเลิก", "mute"), "Replaced" => ("ถูกแทนด้วยเต็มรูป", "info"), _ => (s, ""),
    };

    public static (string Label, string Kind) RequestStatus(string s) => s switch
    {
        "Pending" => ("รอออก", "warn"), "Issued" => ("ออกแล้ว", "ok"), "Rejected" => ("ปฏิเสธ", "mute"), "Cancelled" => ("ยกเลิก", "mute"), _ => (s, ""),
    };

    public static string Source(string s) => s switch
    {
        "PlatformApi" => "แพลตฟอร์ม", "BuyerForm" => "ผู้ซื้อกรอกเอง (QR)", "StaffEntry" => "พนักงานกรอก", _ => s,
    };
}

public sealed class OmsTaxDocGridViewModel
{
    public required IReadOnlyList<BuyerDocumentRow> Rows { get; init; }
    public required int Total { get; init; }
    public required int Page { get; init; }
    public required int PageSize { get; init; }
    public string? Search { get; init; }
    public string? DocType { get; init; }
    public string? Status { get; init; }
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);
}

public sealed class OmsTaxProfileViewModel
{
    public required LookupItem Owner { get; init; }
    public required OwnerDocProfileRow Profile { get; init; }
    public bool IsNew { get; init; }
    public string? Error { get; init; }
}

public sealed class OmsTaxOrderViewModel
{
    public required LookupItem Owner { get; init; }
    public required DocOrder Order { get; init; }
    public OwnerDocProfileRow? Profile { get; init; }
    public required IReadOnlyList<BuyerDocumentRow> Documents { get; init; }
    public required IReadOnlyList<BuyerInvoiceRequestRow> Requests { get; init; }
    public required string QrBaseUrl { get; init; }   // …/tax/{tenantCode}/
    public bool CanAdd { get; init; }
    public bool CanEdit { get; init; }
    public bool CanApprove { get; init; }

    public bool HasActiveBoxDoc => Documents.Any(d => d.Status == "Issued" && d.DocType is "Receipt" or "AbbreviatedTaxInvoice" or "FullTaxInvoice");
    public bool HasFullInvoice => Documents.Any(d => d.Status == "Issued" && d.DocType == "FullTaxInvoice");
    public bool HasCreditNote(Guid docId) => Documents.Any(d => d.Status == "Issued" && d.DocType == "CreditNote" && d.ReplacesDocumentId == docId);
}

public sealed class OmsTaxDocPrintViewModel
{
    public required BuyerDocumentDetail Detail { get; init; }
    public string? BuyerTaxId { get; init; }
    public string? QrUrl { get; init; }
    public bool CanApprove { get; init; }
    // Credit notes only: the credited invoice's value before VAT, and what earlier notes on it took off.
    public decimal? CreditOriginalSubTotal { get; init; }
    public decimal? CreditBeforeSubTotal { get; init; }
}

public sealed class OmsCreditNoteViewModel
{
    public required WMS.BLL.Services.Oms.TaxDocs.CreditBasis Basis { get; init; }
}

public sealed class TaxRequestFormViewModel
{
    public required TaxQrTarget Target { get; init; }
    public required string TenantCode { get; init; }
    public required string Token { get; init; }
    public string? Error { get; init; }
    public bool Sent { get; init; }
    public string BuyerType { get; init; } = "Individual";
    public string? BuyerName { get; init; }
    public string? TaxId { get; init; }
    public string? BranchCode { get; init; }
    public string? Address { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
}
