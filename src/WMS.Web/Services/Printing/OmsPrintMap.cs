using WMS.DAL.Repositories.Oms;
using WMS.DAL.Repositories.Printing;

namespace WMS.Web.Services.Printing;

// OMS financial records -> MoneyDoc for Views/Print/Money.cshtml. Same figures as the screen pages (nothing recomputed
// except "correct value" on credit notes, which the old pages also derived).
public static class OmsPrintMap
{
    public static string Branch(string? b) => string.IsNullOrEmpty(b) || b == "00000" ? "สำนักงานใหญ่" : "สาขา " + b;
    private static string D(DateTime x) => x.ToString("dd/MM/yyyy");

    public static MoneyParty? Issuer(IssuerProfileRow? i) => i is null ? null :
        new(i.LegalName, null, i.Address, i.TaxId, string.IsNullOrWhiteSpace(i.TaxId) ? null : Branch(i.BranchCode), i.Phone, i.Email);

    private static MoneyParty Owner(InvoiceRow i) => new(i.OwnerLegalName ?? i.OwnerName, i.OwnerCode, i.OwnerAddress, i.OwnerTaxId);

    public static MoneyDoc Invoice(InvoiceDetail doc, IssuerProfileRow? issuer, string? qrUrl)
    {
        var i = doc.Invoice;
        var after = new List<MoneyRow>();
        if (i.WhtAmount != 0) { after.Add(new($"หัก ณ ที่จ่าย {i.WhtRate:0.##}%", i.WhtAmount, true)); after.Add(new("ยอดชำระสุทธิ", i.NetPayable)); }
        return new MoneyDoc
        {
            No = i.InvoiceNumber, Date = i.InvoiceDate, Issuer = Issuer(issuer), Party = Owner(i),
            Meta = new List<(string, string)> { ("period", $"{D(i.PeriodFrom)} – {D(i.PeriodTo)}"), ("run", i.RunNumber) }
                .Concat(i.DueDate is { } due ? new[] { ("due", D(due)) } : Array.Empty<(string, string)>()).ToList(),
            Status = i.Status switch { "Draft" => "ร่าง (ยังไม่ออก)", "Void" => "ยกเลิก", "Paid" => "ชำระแล้ว", _ => null },
            Void = i.Status == "Void",
            Lines = doc.Lines.Select(l => new MoneyLine(l.LineNumber, l.Description, Qty: l.Quantity, Price: l.UnitPrice, Amount: l.Amount)).ToList(),
            Facts = new() { ("จำนวนรายการ", doc.Lines.Count + " รายการ"), ("รอบบริการ", $"{i.PeriodFrom:MM/yyyy}") },
            Totals = new() { new("รวมเป็นเงิน", i.SubTotal), new($"ภาษีมูลค่าเพิ่ม {i.VatRate:0.##}%", i.VatAmount) },
            HeroLabel = "รวมทั้งสิ้น", Hero = i.GrandTotal, AfterHero = after,
            Bank = issuer?.BankDetails, QrUrl = qrUrl,
            SignKeys = new[] { "sIssuer", "sReceiver", "sApprover" },
        };
    }

    public static MoneyDoc CreditNote(BillingCreditNoteRow c, InvoiceDetail inv, decimal creditedBefore, IssuerProfileRow? issuer, string? qrUrl)
    {
        var i = inv.Invoice;
        var line = c.InvoiceLineNumber is { } ln ? inv.Lines.FirstOrDefault(l => l.LineNumber == ln) : null;
        var correct = i.SubTotal - creditedBefore - c.Amount;
        var totals = new List<MoneyRow> { new("มูลค่าตามใบแจ้งหนี้เดิม", i.SubTotal) };
        if (creditedBefore != 0) totals.Add(new("ลดหนี้ไปก่อนหน้า", creditedBefore, true));
        totals.Add(new("มูลค่าที่ถูกต้อง", correct));
        totals.Add(new("ผลต่าง", c.Amount));
        totals.Add(new($"ภาษีมูลค่าเพิ่ม {i.VatRate:0.##}%", c.VatAmount));
        var after = new List<MoneyRow>();
        if (c.WhtAmount != 0) { after.Add(new($"หัก ณ ที่จ่ายที่ลดลง {i.WhtRate:0.##}%", c.WhtAmount, true)); after.Add(new("ยอดชำระที่ลดลงสุทธิ", c.NetPayable)); }
        var notes = new List<(string, string)>();
        if (c.Status == "Void") notes.Add(("ยกเลิก", c.VoidReason ?? ""));
        return new MoneyDoc
        {
            No = c.CreditNoteNumber, Date = c.IssueDate ?? c.CreatedAt, Issuer = Issuer(issuer), Party = Owner(i),
            Meta = new() { ("refdoc", $"{i.InvoiceNumber} ({D(i.InvoiceDate)})"), ("reason", c.Reason) },
            Status = c.Status == "Void" ? "ยกเลิก" : null, Void = c.Status == "Void",
            Lines = new() { new(1, "ลดหนี้ค่าบริการ" + (line is null ? " ตามใบแจ้งหนี้ " + i.InvoiceNumber : " รายการที่ " + line.LineNumber + " " + line.Description), Amount: c.Amount) },
            Totals = totals, HeroLabel = "รวมลดหนี้", Hero = c.GrandTotal, AfterHero = after, Notes = notes, QrUrl = qrUrl,
            SignKeys = new[] { "sIssuer", "sReceiver", "sApprover" },
        };
    }

    public static MoneyDoc TaxDoc(BuyerDocumentFull d, IReadOnlyList<BuyerDocumentLineRow> lines, string? buyerTaxId, string? requestQr,
        decimal? creditOriginal, decimal? creditBefore)
    {
        var isCn = d.DocType == "CreditNote"; var isTax = d.DocType != "Receipt";
        var hasBuyer = d.BuyerName is not null;
        MoneyParty? party = hasBuyer
            ? new(d.BuyerName!, null, d.BuyerAddress, buyerTaxId ?? (d.BuyerTaxIdLast4 is null ? null : "•••••••••" + d.BuyerTaxIdLast4), d.BuyerType == "Company" ? Branch(d.BuyerBranchCode) : null)
            : d.RecipientName is null ? null : new(d.RecipientName, null, d.RecipientAddress);
        var meta = new List<(string, string)>();
        if (d.OrderNumber is not null) meta.Add(("order", d.OrderNumber));
        if (d.ReplacesNumber is not null) meta.Add(("refdoc", WMS.BLL.Services.Oms.TaxDocs.TaxDocCalculator.Label(d.ReplacesDocType ?? "") + " " + d.ReplacesNumber));
        if (isCn && !string.IsNullOrEmpty(d.Reason)) meta.Add(("reason", d.Reason!));
        var totals = new List<MoneyRow>();
        if (d.ShippingFee != 0) totals.Add(new("ค่าส่ง", d.ShippingFee));
        if (d.Discount != 0) totals.Add(new("ส่วนลดท้ายบิล", d.Discount, true));
        if (isCn)
        {
            var orig = creditOriginal ?? d.SubTotal; var earlier = creditBefore ?? 0;
            totals.Add(new("มูลค่าตามเอกสารเดิม", orig));
            if (earlier != 0) totals.Add(new("ลดหนี้ไปก่อนหน้า", earlier, true));
            totals.Add(new("มูลค่าที่ถูกต้อง", orig - earlier - d.SubTotal));
            totals.Add(new("ผลต่าง", d.SubTotal));
        }
        else if (isTax) totals.Add(new("มูลค่าสินค้า/บริการ (ไม่รวม VAT)", d.SubTotal));
        if (isTax) totals.Add(new($"ภาษีมูลค่าเพิ่ม {d.VatRate:0.##}%", d.VatAmount));
        var notes = new List<(string, string)>();
        if (d.DocType == "AbbreviatedTaxInvoice") notes.Add(("", "ราคารวมภาษีมูลค่าเพิ่มแล้ว (VAT included)"));
        if (d.Status == "Cancelled") notes.Add(("ยกเลิก", d.CancelReason ?? ""));
        return new MoneyDoc
        {
            No = d.DocNumber, Date = d.IssueDate,
            TitleKey = d.DocType switch { "Receipt" => "tReceipt", "AbbreviatedTaxInvoice" => "tAbbr", "FullTaxInvoice" => "tFull", _ => "tCn" },
            Subtitle = d.DocType switch { "Receipt" => "RECEIPT", "AbbreviatedTaxInvoice" => "ABBREVIATED TAX INVOICE", "FullTaxInvoice" => "TAX INVOICE / RECEIPT", _ => "CREDIT NOTE" },
            Issuer = d.SellerLegalName is null ? null : new(d.SellerLegalName, null, d.SellerAddress, d.SellerTaxId, string.IsNullOrWhiteSpace(d.SellerTaxId) ? null : Branch(d.SellerBranchCode)),
            Party = party, Meta = meta,
            Status = d.Status == "Cancelled" ? "ยกเลิก" : null, Void = d.Status == "Cancelled",
            Lines = lines.Select(l => new MoneyLine(l.LineNo, l.Description, l.Sku, Qty: l.Quantity, Price: l.UnitPrice, Discount: l.Discount, Amount: l.Amount)).ToList(),
            Facts = new() { ("จำนวนรายการ", lines.Count + " รายการ") },
            Totals = totals, HeroLabel = isCn ? "รวมลดหนี้" : "รวมทั้งสิ้น", Hero = d.GrandTotal, Notes = notes,
            QrUrl = requestQr, QrText = requestQr is null ? null : "ต้องการใบกำกับภาษีเต็มรูป สแกน QR นี้แล้วกรอกชื่อ ที่อยู่ และเลขประจำตัวผู้เสียภาษี",
            SignKeys = new[] { "sIssuer" },
        };
    }

    public static MoneyDoc CodPayout(CodPayoutRow p, IReadOnlyList<CodPayoutLine> lines, PrintParty? owner, string ownerName, string ownerCode,
        IssuerProfileRow? issuer, string? qrUrl)
    {
        var meta = new List<(string, string)> { ("period", $"{D(p.PeriodFrom)} – {D(p.PeriodTo)}") };
        if (p.PaidAt is { } paid) meta.Add(("paid", D(paid)));
        if (p.PaymentRef is not null) meta.Add(("payref", p.PaymentRef));
        var totals = new List<MoneyRow> { new($"ยอด COD {p.ItemCount:#,0} พัสดุ", p.GrossCod) };
        if (p.Deductions > 0) totals.Add(new("หัก " + p.DeductionNote, p.Deductions, true));
        var notes = new List<(string, string)>();
        if (p.Notes is not null) notes.Add(("หมายเหตุ", p.Notes));
        if (p.Status == "Void") notes.Add(("ยกเลิก", p.VoidReason ?? ""));
        var n = 0;
        return new MoneyDoc
        {
            No = p.PayoutNumber, Date = p.CreatedAt.AddHours(7), Issuer = Issuer(issuer),
            Party = owner is null ? new(ownerName, ownerCode) : new(owner.Name, owner.Code, owner.Address, owner.TaxId, owner.Branch, owner.Phone, owner.Email),
            Meta = meta,
            Status = p.Status switch { "Draft" => "ร่าง (รออนุมัติ)", "Approved" => "อนุมัติแล้ว รอโอน", "Void" => "ยกเลิก", _ => null },
            Void = p.Status == "Void", LinesOptional = true, AmountCap = "ยอด COD",
            Lines = lines.Select(l => new MoneyLine(++n, l.RecipientName, l.OrderNumber, l.TrackingNumber is null ? null : "พัสดุ " + l.TrackingNumber + (l.CarrierName is null ? "" : " · " + l.CarrierName),
                Date: l.RemittedAt, Amount: l.Amount)).ToList(),
            Facts = new() { ("จำนวนพัสดุ", $"{p.ItemCount:#,0} ชิ้น"), ("ช่วงเงินเข้า", $"{D(p.PeriodFrom)} – {D(p.PeriodTo)}") },
            Totals = totals, HeroLabel = "ยอดโอนสุทธิ", Hero = p.NetAmount, Notes = notes, QrUrl = qrUrl,
            SignKeys = new[] { "sIssuer", "sApprover", "sReceiver" },
        };
    }
}
