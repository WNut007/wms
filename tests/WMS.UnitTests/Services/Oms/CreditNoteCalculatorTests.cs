using WMS.BLL.Services.Oms.TaxDocs;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

public class CreditNoteCalculatorTests
{
    // Invoice: 3 × 100 (line 1) + 1 × 50 (line 2) + shipping 30 − end-of-bill discount 35 = 345 gross incl. 7% VAT.
    private static BuyerDocumentDetail Invoice(decimal discount = 35, decimal shipping = 30)
    {
        var grand = 350 + shipping - discount;
        var vat = Math.Round(grand * 7 / 107, 2, MidpointRounding.AwayFromZero);
        return Doc("IV2612-00001", grand - vat, vat, grand, shipping, discount,
            new BuyerDocumentLineRow(1, "A", "สินค้า A", 3, 100, 0, 300),
            new BuyerDocumentLineRow(2, "B", "สินค้า B", 1, 50, 0, 50));
    }

    private static BuyerDocumentDetail Doc(string number, decimal sub, decimal vat, decimal grand, decimal shipping, decimal discount,
        params BuyerDocumentLineRow[] lines) =>
        new(new BuyerDocumentFull(Guid.NewGuid(), Guid.Empty, Guid.Empty, number.StartsWith("CN") ? "CreditNote" : "FullTaxInvoice", number,
            DateTime.Today, sub, vat, grand, 7, shipping, discount, "Issued", null, null, null, null, null, null, null, null, DateTime.Today,
            null, null, null, null, null, null, null, null, null, null, null), lines);

    private static BuyerDocumentDetail AsNote(string number, CreditNoteAmounts a) =>
        Doc(number, a.SubTotal, a.VatAmount, a.GrandTotal, a.ShippingFee, a.Discount, a.Lines.ToArray());

    [Fact]
    public void Everything_EqualsInvoice()
    {
        var inv = Invoice();
        var a = CreditNoteCalculator.Compute(CreditNoteCalculator.Basis(inv, Array.Empty<BuyerDocumentDetail>()), null, null);
        Assert.Equal(inv.Doc.GrandTotal, a.GrandTotal);
        Assert.Equal(inv.Doc.VatAmount, a.VatAmount);
        Assert.Equal(30, a.ShippingFee);
        Assert.Equal(2, a.Lines.Count);
    }

    [Fact]
    public void OneUnit_ProRataWithDiscountShare()
    {
        var inv = Invoice();
        var a = CreditNoteCalculator.Compute(CreditNoteCalculator.Basis(inv, Array.Empty<BuyerDocumentDetail>()),
            new[] { new CreditLineInput(1, 1) }, 0);
        // line 100, discount share 35 × 100/350 = 10 → base 90 of 345 → grand 90.00
        Assert.Equal(10m, a.Discount);
        Assert.Equal(90m, a.GrandTotal);
        Assert.Equal(5.89m, a.VatAmount);
        Assert.Equal(84.11m, a.SubTotal);
        Assert.Equal(100m, Assert.Single(a.Lines).Amount);
    }

    [Fact]
    public void PartialNotes_AddUpExactlyToTheInvoice()
    {
        var inv = Invoice(discount: 10, shipping: 33.33m);
        var notes = new List<BuyerDocumentDetail>();
        var steps = new (CreditLineInput[] Lines, decimal Ship)[]
        {
            (new[] { new CreditLineInput(1, 1) }, 0), (new[] { new CreditLineInput(1, 1) }, 11.11m),
            (new[] { new CreditLineInput(2, 1) }, 0), (new[] { new CreditLineInput(1, 1) }, 22.22m),
        };
        var i = 0;
        foreach (var (lines, ship) in steps)
            notes.Add(AsNote($"CN2612-0000{++i}", CreditNoteCalculator.Compute(CreditNoteCalculator.Basis(inv, notes), lines, ship)));

        Assert.True(CreditNoteCalculator.Basis(inv, notes).FullyCredited);
        Assert.Equal(inv.Doc.GrandTotal, notes.Sum(n => n.Doc.GrandTotal));
        Assert.Equal(inv.Doc.VatAmount, notes.Sum(n => n.Doc.VatAmount));
        Assert.Equal(inv.Doc.SubTotal, notes.Sum(n => n.Doc.SubTotal));
        Assert.Throws<TaxDocException>(() => CreditNoteCalculator.Compute(CreditNoteCalculator.Basis(inv, notes), null, null));
    }

    [Theory]
    [InlineData(1, 4, 0)]     // more than invoiced
    [InlineData(9, 1, 0)]     // no such line
    [InlineData(1, -1, 0)]    // negative
    [InlineData(1, 0, 31)]    // shipping above what is left
    [InlineData(1, 0, 0)]     // nothing chosen
    public void Refuses(int line, decimal qty, decimal ship) =>
        Assert.Throws<TaxDocException>(() => CreditNoteCalculator.Compute(
            CreditNoteCalculator.Basis(Invoice(), Array.Empty<BuyerDocumentDetail>()), new[] { new CreditLineInput(line, qty) }, ship));

    [Fact]
    public void NotVatRegistered_NoVat()
    {
        var inv = Doc("RE", 100, 0, 100, 0, 0, new BuyerDocumentLineRow(1, null, "x", 2, 50, 0, 100));
        inv = inv with { Doc = inv.Doc with { VatRate = 0 } };
        var a = CreditNoteCalculator.Compute(CreditNoteCalculator.Basis(inv, Array.Empty<BuyerDocumentDetail>()), new[] { new CreditLineInput(1, 1) }, 0);
        Assert.Equal(0, a.VatAmount);
        Assert.Equal(50, a.GrandTotal);
    }
}
