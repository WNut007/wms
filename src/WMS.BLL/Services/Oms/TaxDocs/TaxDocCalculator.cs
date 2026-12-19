using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.TaxDocs;

public sealed record TaxDocTotals(decimal SubTotal, decimal VatAmount, decimal GrandTotal, decimal VatRate, decimal ShippingFee, decimal Discount,
    IReadOnlyList<BuyerDocumentLineRow> Lines);

// Pure money + numbering rules for buyer documents. Thai VAT is 7%. Platform prices include VAT,
// so the default splits VAT out of the gross (gross × 7/107); an Owner whose prices exclude VAT
// gets VAT added on top. A seller who is not VAT-registered may only issue receipts, with no VAT.
public static class TaxDocCalculator
{
    public const decimal ThaiVatRate = 7m;

    public static readonly string[] DocTypes = { "Receipt", "AbbreviatedTaxInvoice", "FullTaxInvoice", "CreditNote" };

    public static string Prefix(string docType) => docType switch
    {
        "Receipt" => "RE",
        "AbbreviatedTaxInvoice" => "ABB",
        "FullTaxInvoice" => "IV",
        "CreditNote" => "CN",
        _ => throw new ArgumentOutOfRangeException(nameof(docType)),
    };

    public static string Label(string docType) => docType switch
    {
        "Receipt" => "ใบเสร็จรับเงิน",
        "AbbreviatedTaxInvoice" => "ใบกำกับภาษีอย่างย่อ",
        "FullTaxInvoice" => "ใบกำกับภาษีเต็มรูป",
        "CreditNote" => "ใบลดหนี้",
        _ => docType,
    };

    // Monthly running numbers: period = issue month in Bangkok time.
    public static DateTime BangkokDate(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).AddHours(7).Date;
    public static string PeriodKey(DateTime bangkokDate) => bangkokDate.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);

    public static TaxDocTotals Compute(DocOrder order, bool vatRegistered, bool vatIncluded)
    {
        var lines = new List<BuyerDocumentLineRow>();
        var no = 0;
        foreach (var l in order.Lines.Where(x => x.Quantity > 0).OrderBy(x => x.LineNumber))
        {
            var amount = Math.Round(l.Quantity * l.UnitPrice - l.LineDiscount, 2, MidpointRounding.AwayFromZero);
            lines.Add(new BuyerDocumentLineRow(++no, l.SellerSku, l.ItemName, l.Quantity, l.UnitPrice, l.LineDiscount, amount));
        }
        var h = order.Header;
        var discount = h.SellerDiscount + h.VoucherSeller;
        var gross = lines.Sum(x => x.Amount) + h.ShippingFeeBuyer - discount;
        if (gross < 0) gross = 0;

        if (!vatRegistered)
            return new TaxDocTotals(gross, 0, gross, 0, h.ShippingFeeBuyer, discount, lines);
        if (vatIncluded)
        {
            var vat = Math.Round(gross * ThaiVatRate / (100 + ThaiVatRate), 2, MidpointRounding.AwayFromZero);
            return new TaxDocTotals(gross - vat, vat, gross, ThaiVatRate, h.ShippingFeeBuyer, discount, lines);
        }
        var vatOnTop = Math.Round(gross * ThaiVatRate / 100, 2, MidpointRounding.AwayFromZero);
        return new TaxDocTotals(gross, vatOnTop, gross + vatOnTop, ThaiVatRate, h.ShippingFeeBuyer, discount, lines);
    }

    // Thai 13-digit tax ID: check digit = (11 − Σ d[i]×(13−i) mod 11) mod 10.
    public static bool IsValidTaxId(string? taxId)
    {
        if (taxId is null || taxId.Length != 13 || !taxId.All(char.IsAsciiDigit)) return false;
        var sum = 0;
        for (var i = 0; i < 12; i++) sum += (taxId[i] - '0') * (13 - i);
        return (11 - sum % 11) % 10 == taxId[12] - '0';
    }

    public static string NormalizeTaxId(string? s) => new((s ?? "").Where(char.IsAsciiDigit).ToArray());

    public static string NormalizeBranch(string? s)
    {
        var d = new string((s ?? "").Where(char.IsAsciiDigit).ToArray());
        return d.Length == 0 ? "00000" : d.PadLeft(5, '0');
    }
}
