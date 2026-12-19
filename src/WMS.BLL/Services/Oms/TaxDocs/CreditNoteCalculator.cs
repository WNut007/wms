using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.TaxDocs;

public sealed record CreditLineInput(int LineNo, decimal Quantity);

public sealed record CreditLineLeft(BuyerDocumentLineRow Line, decimal QuantityLeft);

// What is still open on a tax invoice after the credit notes already issued against it.
public sealed record CreditBasis(
    BuyerDocumentDetail Original, IReadOnlyList<CreditLineLeft> Lines, decimal ShippingLeft,
    decimal SubTotalLeft, decimal VatLeft, decimal GrandLeft, IReadOnlyList<BuyerDocumentDetail> Credits)
{
    public bool FullyCredited => GrandLeft <= 0 || (Lines.All(l => l.QuantityLeft <= 0) && ShippingLeft <= 0);
}

public sealed record CreditNoteAmounts(decimal SubTotal, decimal VatAmount, decimal GrandTotal, decimal ShippingFee, decimal Discount,
    IReadOnlyList<BuyerDocumentLineRow> Lines);

// Credit notes can cover part of an invoice (some lines, some quantity, some of the shipping fee).
// Line amounts and the end-of-bill discount are credited pro rata; the money is a share of the original
// grand total, with VAT split out at the original rate. The note that closes the invoice takes exactly
// what is left, so all notes together never differ from the invoice by rounding.
public static class CreditNoteCalculator
{
    public static CreditBasis Basis(BuyerDocumentDetail original, IReadOnlyList<BuyerDocumentDetail> credits)
    {
        var lines = original.Lines.Select(l => new CreditLineLeft(l,
            l.Quantity - credits.SelectMany(c => c.Lines).Where(c => c.LineNo == l.LineNo).Sum(c => c.Quantity))).ToList();
        var d = original.Doc;
        return new CreditBasis(original, lines,
            d.ShippingFee - credits.Sum(c => c.Doc.ShippingFee),
            d.SubTotal - credits.Sum(c => c.Doc.SubTotal),
            d.VatAmount - credits.Sum(c => c.Doc.VatAmount),
            d.GrandTotal - credits.Sum(c => c.Doc.GrandTotal),
            credits);
    }

    // lines null = everything still open.
    public static CreditNoteAmounts Compute(CreditBasis basis, IReadOnlyList<CreditLineInput>? lines, decimal? shipping)
    {
        if (basis.FullyCredited) throw new TaxDocException("ใบกำกับนี้ลดหนี้ครบแล้ว");
        var picks = lines is null
            ? basis.Lines.Where(l => l.QuantityLeft > 0).Select(l => new CreditLineInput(l.Line.LineNo, l.QuantityLeft)).ToList()
            : lines.Where(l => l.Quantity != 0).ToList();
        var ship = shipping ?? (lines is null ? basis.ShippingLeft : 0);

        if (ship < 0 || ship > basis.ShippingLeft) throw new TaxDocException($"ลดหนี้ค่าส่งได้ไม่เกิน {basis.ShippingLeft:#,0.00}");
        if (picks.GroupBy(p => p.LineNo).Any(g => g.Count() > 1)) throw new TaxDocException("เลือกรายการซ้ำ");
        if (picks.Count == 0 && ship == 0) throw new TaxDocException("เลือกรายการหรือค่าส่งที่จะลดหนี้");

        var d = basis.Original.Doc;
        var credited = new List<BuyerDocumentLineRow>();
        foreach (var p in picks)
        {
            var left = basis.Lines.FirstOrDefault(l => l.Line.LineNo == p.LineNo) ?? throw new TaxDocException("ไม่พบรายการในใบกำกับเดิม");
            if (p.Quantity < 0 || p.Quantity > left.QuantityLeft)
                throw new TaxDocException($"รายการที่ {p.LineNo} ลดหนี้ได้ไม่เกิน {left.QuantityLeft:#,0.##}");
            var l = left.Line;
            var share = l.Quantity == 0 ? 0 : p.Quantity / l.Quantity;
            credited.Add(new BuyerDocumentLineRow(l.LineNo, l.Sku, l.Description, p.Quantity, l.UnitPrice,
                Money(l.Discount * share), Money(l.Amount * share)));
        }

        var closes = basis.Lines.All(l => l.QuantityLeft - (picks.FirstOrDefault(p => p.LineNo == l.Line.LineNo)?.Quantity ?? 0) <= 0)
                     && basis.ShippingLeft - ship <= 0;
        var allLines = basis.Original.Lines.Sum(l => l.Amount);
        var lineAmount = credited.Sum(l => l.Amount);
        var discount = allLines == 0 ? 0 : Money(d.Discount * lineAmount / allLines);
        if (closes)
        {
            // The last note takes the remainder, including any rounding left by earlier notes.
            var priorDiscount = basis.Credits.Sum(c => c.Doc.Discount);
            return new CreditNoteAmounts(basis.SubTotalLeft, basis.VatLeft, basis.GrandLeft, ship, d.Discount - priorDiscount, credited);
        }

        var originalBase = allLines + d.ShippingFee - d.Discount;
        var creditBase = lineAmount + ship - discount;
        if (originalBase <= 0 || creditBase <= 0) throw new TaxDocException("ยอดที่จะลดหนี้ต้องมากกว่า 0");
        var grand = Math.Min(Money(d.GrandTotal * creditBase / originalBase), basis.GrandLeft);
        var vat = d.VatRate > 0 ? Math.Min(Money(grand * d.VatRate / (100 + d.VatRate)), basis.VatLeft) : 0;
        return new CreditNoteAmounts(grand - vat, vat, grand, ship, discount, credited);
    }

    private static decimal Money(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
