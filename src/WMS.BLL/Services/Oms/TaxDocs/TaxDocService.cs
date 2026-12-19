using System.Security.Cryptography;
using WMS.BLL.Services.Oms.Platforms;
using WMS.DAL.Repositories.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms.TaxDocs;

public sealed record BuyerForm(string BuyerType, string BuyerName, string? TaxId, string? BranchCode, string Address, string? Email, string? Phone);

// A rule the person can fix (shown as-is, in Thai).
public sealed class TaxDocException(string message) : InvalidOperationException(message);

public interface ITaxDocService
{
    Task SaveProfileAsync(Guid tenantId, Guid ownerId, OwnerDocProfileInput profile, Guid? userId, CancellationToken ct = default);
    Task SaveIssuerAsync(Guid tenantId, IssuerProfileRow issuer, Guid? userId, CancellationToken ct = default);
    // Receipt / abbreviated tax invoice for the box, or a full tax invoice against a buyer request.
    Task<(Guid Id, string Number)> IssueAsync(Guid tenantId, Guid ownerId, Guid orderId, string docType, Guid? requestId, Guid? userId, CancellationToken ct = default);
    // Credit note for what is still open on a tax invoice: lines null = everything left; otherwise the chosen
    // lines / quantities and shipping. Several partial notes may follow one invoice until it is fully credited.
    Task<(Guid Id, string Number)> CreditNoteAsync(Guid tenantId, Guid ownerId, Guid documentId, string reason, Guid? userId,
        IReadOnlyList<CreditLineInput>? lines = null, decimal? shipping = null, CancellationToken ct = default);
    Task<CreditBasis> GetCreditBasisAsync(Guid tenantId, Guid ownerId, Guid documentId, CancellationToken ct = default);
    Task CancelAsync(Guid tenantId, Guid ownerId, Guid documentId, string reason, Guid? userId, CancellationToken ct = default);
    Task<Guid> SaveStaffRequestAsync(Guid tenantId, Guid ownerId, Guid orderId, BuyerForm form, Guid? userId, CancellationToken ct = default);
    Task RejectRequestAsync(Guid tenantId, Guid ownerId, Guid requestId, Guid? userId, CancellationToken ct = default);
    // Anonymous buyer form behind the QR printed on the box document.
    Task<TaxQrTarget> FindQrAsync(Guid tenantId, string token, CancellationToken ct = default);
    Task SubmitPublicAsync(Guid tenantId, string token, BuyerForm form, CancellationToken ct = default);
    string? RevealTaxId(byte[]? encrypted);
}

public sealed class TaxDocService : ITaxDocService
{
    private static readonly string[] BoxTypes = { "Receipt", "AbbreviatedTaxInvoice" };
    private readonly IOmsRepositoryFactory _repos;
    private readonly ISecretProtector _protector;

    public TaxDocService(IOmsRepositoryFactory repos, ISecretProtector protector)
    {
        _repos = repos;
        _protector = protector;
    }

    public async Task SaveProfileAsync(Guid tenantId, Guid ownerId, OwnerDocProfileInput p, Guid? userId, CancellationToken ct = default)
    {
        if (p.BoxDocumentType is not ("None" or "PackingSlip" or "Receipt" or "AbbreviatedTaxInvoice"))
            throw new TaxDocException("เลือกเอกสารที่ใส่กล่อง");
        var taxId = TaxDocCalculator.NormalizeTaxId(p.SellerTaxId);
        if (string.IsNullOrWhiteSpace(p.SellerLegalName)) throw new TaxDocException("กรอกชื่อผู้ขายตามที่จดทะเบียน");
        if (string.IsNullOrWhiteSpace(p.SellerAddress)) throw new TaxDocException("กรอกที่อยู่ผู้ขาย");
        if (p.IsVatRegistered && !TaxDocCalculator.IsValidTaxId(taxId)) throw new TaxDocException("เลขประจำตัวผู้เสียภาษีผู้ขายไม่ถูกต้อง (13 หลัก)");
        if (!p.IsVatRegistered && p.BoxDocumentType == "AbbreviatedTaxInvoice")
            throw new TaxDocException("ผู้ขายที่ไม่ได้จดภาษีมูลค่าเพิ่ม ออกใบกำกับภาษีไม่ได้ เลือกใบเสร็จแทน");
        var clean = p with
        {
            SellerLegalName = p.SellerLegalName!.Trim(),
            SellerTaxId = taxId.Length == 0 ? null : taxId,
            SellerBranchCode = TaxDocCalculator.NormalizeBranch(p.SellerBranchCode),
            SellerAddress = p.SellerAddress!.Trim(),
        };
        if (!await _repos.TaxDocs(tenantId).SaveProfileAsync(ownerId, clean, userId, ct))
            throw new TaxDocException("มีคนแก้ข้อมูลนี้ไปก่อน โหลดหน้าใหม่แล้วลองอีกครั้ง");
    }

    public async Task SaveIssuerAsync(Guid tenantId, IssuerProfileRow i, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(i.LegalName)) throw new TaxDocException("กรอกชื่อบริษัท");
        var taxId = TaxDocCalculator.NormalizeTaxId(i.TaxId);
        if (taxId.Length > 0 && !TaxDocCalculator.IsValidTaxId(taxId)) throw new TaxDocException("เลขประจำตัวผู้เสียภาษีไม่ถูกต้อง (13 หลัก)");
        var clean = i with
        {
            LegalName = i.LegalName.Trim(), TaxId = taxId.Length == 0 ? null : taxId,
            BranchCode = TaxDocCalculator.NormalizeBranch(i.BranchCode),
        };
        if (!await _repos.TaxDocs(tenantId).SaveIssuerAsync(clean, userId, ct))
            throw new TaxDocException("มีคนแก้ข้อมูลนี้ไปก่อน โหลดหน้าใหม่แล้วลองอีกครั้ง");
    }

    public async Task<(Guid Id, string Number)> IssueAsync(Guid tenantId, Guid ownerId, Guid orderId, string docType, Guid? requestId, Guid? userId,
        CancellationToken ct = default)
    {
        var repo = _repos.TaxDocs(tenantId);
        var profile = await repo.GetProfileAsync(ownerId, ct) ?? throw new TaxDocException("ตั้งค่าผู้ออกเอกสารของเจ้าของสินค้านี้ก่อน");
        var order = await repo.GetOrderAsync(ownerId, orderId, ct) ?? throw new KeyNotFoundException();
        if (order.Header.Status is S.Cancelled) throw new TaxDocException("ออเดอร์ถูกยกเลิกแล้ว ออกเอกสารไม่ได้");
        if (docType is not ("Receipt" or "AbbreviatedTaxInvoice" or "FullTaxInvoice")) throw new TaxDocException("เลือกชนิดเอกสาร");
        if (!profile.IsVatRegistered && docType != "Receipt")
            throw new TaxDocException("ผู้ขายไม่ได้จดภาษีมูลค่าเพิ่ม ออกได้เฉพาะใบเสร็จรับเงิน");

        var existing = await repo.GetForOrderAsync(ownerId, orderId, ct);
        Guid? replaces = null;
        string? replaceStatus = null;
        if (BoxTypes.Contains(docType))
        {
            if (requestId is not null) throw new TaxDocException("คำขอใบกำกับใช้กับใบกำกับเต็มรูปเท่านั้น");
            if (existing.Any(d => d.Status == "Issued" && d.DocType is "Receipt" or "AbbreviatedTaxInvoice" or "FullTaxInvoice"))
                throw new TaxDocException("ออเดอร์นี้มีเอกสารที่ใช้อยู่แล้ว ยกเลิกใบเดิมก่อนถ้าต้องการออกใหม่");
        }
        else
        {
            if (requestId is null) throw new TaxDocException("ใบกำกับเต็มรูปต้องมีข้อมูลผู้ซื้อ (คำขอ)");
            var req = await repo.GetRequestAsync(ownerId, requestId.Value, ct) ?? throw new KeyNotFoundException();
            if (req.ChannelOrderId != orderId || req.Status != "Pending") throw new TaxDocException("คำขอนี้ไม่ได้รอออกเอกสารแล้ว");
            if (existing.Any(d => d.Status == "Issued" && d.DocType == "FullTaxInvoice"))
                throw new TaxDocException("ออเดอร์นี้ออกใบกำกับเต็มรูปไปแล้ว");
            // A full invoice takes the place of the abbreviated one in the box (Revenue Code s.86/4 vs 86/6).
            var abb = existing.FirstOrDefault(d => d.Status == "Issued" && d.DocType == "AbbreviatedTaxInvoice");
            if (abb is not null)
            {
                if (existing.Any(d => d.Status == "Issued" && d.DocType == "CreditNote" && d.ReplacesDocumentId == abb.Id))
                    throw new TaxDocException("ใบกำกับอย่างย่อของออเดอร์นี้ออกใบลดหนี้ไปแล้ว");
                replaces = abb.Id;
                replaceStatus = "Replaced";
            }
        }

        var totals = TaxDocCalculator.Compute(order, profile.IsVatRegistered, profile.VatIncludedInPrice);
        if (totals.Lines.Count == 0) throw new TaxDocException("ออเดอร์นี้ไม่มีรายการสินค้าที่ออกเอกสารได้");
        var issueDate = TaxDocCalculator.BangkokDate(DateTime.UtcNow);
        var qr = BoxTypes.Contains(docType) && profile.PrintRequestQr && profile.IsVatRegistered ? NewToken() : null;
        var doc = new NewBuyerDocument(orderId, docType, TaxDocCalculator.Prefix(docType), TaxDocCalculator.PeriodKey(issueDate), issueDate,
            totals.SubTotal, totals.VatAmount, totals.GrandTotal, totals.VatRate, totals.ShippingFee, totals.Discount,
            profile.SellerLegalName, profile.SellerTaxId, profile.SellerBranchCode, profile.SellerAddress,
            requestId, replaces, replaceStatus, qr, null, totals.Lines);
        return await repo.IssueAsync(ownerId, doc, userId, ct);
    }

    public async Task<(Guid Id, string Number)> CreditNoteAsync(Guid tenantId, Guid ownerId, Guid documentId, string reason, Guid? userId,
        IReadOnlyList<CreditLineInput>? lines = null, decimal? shipping = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new TaxDocException("ระบุเหตุผลของใบลดหนี้");
        var basis = await GetCreditBasisAsync(tenantId, ownerId, documentId, ct);
        var d = basis.Original.Doc;
        if (d.Status != "Issued" || d.DocType is not ("AbbreviatedTaxInvoice" or "FullTaxInvoice"))
            throw new TaxDocException("ออกใบลดหนี้ได้เฉพาะใบกำกับภาษีที่ยังใช้อยู่");
        var a = CreditNoteCalculator.Compute(basis, lines, shipping);
        var issueDate = TaxDocCalculator.BangkokDate(DateTime.UtcNow);
        // Seller identity is copied from the original, not today's profile.
        var doc = new NewBuyerDocument(d.ChannelOrderId, "CreditNote", TaxDocCalculator.Prefix("CreditNote"), TaxDocCalculator.PeriodKey(issueDate),
            issueDate, a.SubTotal, a.VatAmount, a.GrandTotal, d.VatRate, a.ShippingFee, a.Discount,
            d.SellerLegalName, d.SellerTaxId, d.SellerBranchCode, d.SellerAddress,
            null, d.Id, null, null, reason.Trim(), a.Lines);
        try { return await _repos.TaxDocs(tenantId).IssueAsync(ownerId, doc, userId, ct); }
        catch (System.Data.DBConcurrencyException) { throw new TaxDocException("มีคนออกใบลดหนี้ของใบกำกับนี้ไปพร้อมกัน โหลดหน้าใหม่แล้วลองอีกครั้ง"); }
    }

    public async Task<CreditBasis> GetCreditBasisAsync(Guid tenantId, Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        var repo = _repos.TaxDocs(tenantId);
        var orig = await repo.GetDocumentAsync(ownerId, documentId, ct) ?? throw new KeyNotFoundException();
        var credits = new List<BuyerDocumentDetail>();
        foreach (var x in (await repo.GetForOrderAsync(ownerId, orig.Doc.ChannelOrderId, ct))
                     .Where(x => x.Status == "Issued" && x.DocType == "CreditNote" && x.ReplacesDocumentId == documentId))
            credits.Add(await repo.GetDocumentAsync(ownerId, x.Id, ct) ?? throw new KeyNotFoundException());
        return CreditNoteCalculator.Basis(orig, credits);
    }

    public async Task CancelAsync(Guid tenantId, Guid ownerId, Guid documentId, string reason, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new TaxDocException("ระบุเหตุผลที่ยกเลิก");
        var repo = _repos.TaxDocs(tenantId);
        var doc = await repo.GetDocumentAsync(ownerId, documentId, ct) ?? throw new KeyNotFoundException();
        var siblings = await repo.GetForOrderAsync(ownerId, doc.Doc.ChannelOrderId, ct);
        if (siblings.Any(x => x.Status == "Issued" && x.DocType == "CreditNote" && x.ReplacesDocumentId == documentId))
            throw new TaxDocException("เอกสารนี้มีใบลดหนี้อ้างอิงอยู่ ยกเลิกไม่ได้");
        if (!await repo.CancelAsync(ownerId, documentId, reason.Trim(), userId, ct))
            throw new TaxDocException("เอกสารนี้ถูกยกเลิกหรือแทนที่ไปแล้ว");
    }

    public async Task<Guid> SaveStaffRequestAsync(Guid tenantId, Guid ownerId, Guid orderId, BuyerForm form, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.TaxDocs(tenantId);
        _ = await repo.GetOrderAsync(ownerId, orderId, ct) ?? throw new KeyNotFoundException();
        return await repo.SaveRequestAsync(ownerId, ToInput(orderId, "StaffEntry", null, form), userId, ct);
    }

    public async Task RejectRequestAsync(Guid tenantId, Guid ownerId, Guid requestId, Guid? userId, CancellationToken ct = default)
    {
        if (!await _repos.TaxDocs(tenantId).SetRequestStatusAsync(ownerId, requestId, "Pending", "Rejected", userId, ct))
            throw new TaxDocException("คำขอนี้ไม่ได้รออยู่แล้ว");
    }

    public async Task<TaxQrTarget> FindQrAsync(Guid tenantId, string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) throw new KeyNotFoundException();
        return await _repos.TaxDocs(tenantId).FindQrAsync(token, ct) ?? throw new KeyNotFoundException();
    }

    public async Task SubmitPublicAsync(Guid tenantId, string token, BuyerForm form, CancellationToken ct = default)
    {
        var t = await FindQrAsync(tenantId, token, ct);
        var repo = _repos.TaxDocs(tenantId);
        if (t.HasFullInvoice) throw new TaxDocException("ออเดอร์นี้ออกใบกำกับภาษีเต็มรูปแล้ว");
        if (t.OrderStatus is S.Cancelled) throw new TaxDocException("ออเดอร์นี้ถูกยกเลิกแล้ว");
        if (t.RequestStatus is "Issued" or "Rejected" or "Cancelled") throw new TaxDocException("คำขอนี้ดำเนินการไปแล้ว ติดต่อร้านค้าหากต้องการแก้ไข");
        var profile = await repo.GetProfileAsync(t.OwnerId, ct);
        if (profile is { QrRequiresDelivered: true } && t.OrderStatus is not (S.Delivered or S.ReturnRequested or S.Returned))
            throw new TaxDocException("ขอใบกำกับภาษีได้หลังจากได้รับสินค้าแล้ว");
        await repo.SaveRequestAsync(t.OwnerId, ToInput(t.ChannelOrderId, "BuyerForm", token, form), null, ct);
    }

    public string? RevealTaxId(byte[]? encrypted)
    {
        if (encrypted is null || encrypted.Length == 0) return null;
        try { return _protector.Unprotect(encrypted); }
        catch (CryptographicException) { return null; }
    }

    private BuyerInvoiceRequestInput ToInput(Guid orderId, string source, string? token, BuyerForm f)
    {
        if (f.BuyerType is not ("Individual" or "Company")) throw new TaxDocException("เลือกประเภทผู้ซื้อ");
        if (string.IsNullOrWhiteSpace(f.BuyerName)) throw new TaxDocException("กรอกชื่อผู้ซื้อ");
        if (string.IsNullOrWhiteSpace(f.Address) || f.Address.Trim().Length < 10) throw new TaxDocException("กรอกที่อยู่ผู้ซื้อให้ครบ");
        var taxId = TaxDocCalculator.NormalizeTaxId(f.TaxId);
        if (!TaxDocCalculator.IsValidTaxId(taxId)) throw new TaxDocException("เลขประจำตัวผู้เสียภาษี / เลขบัตรประชาชนไม่ถูกต้อง (13 หลัก)");
        var branch = f.BuyerType == "Company" ? TaxDocCalculator.NormalizeBranch(f.BranchCode) : null;
        return new BuyerInvoiceRequestInput(orderId, source, token, f.BuyerType, Clip(f.BuyerName, 200)!, _protector.Protect(taxId), taxId[^4..],
            branch, Clip(f.Address, 500)!, Clip(f.Email, 200), Clip(f.Phone, 30), branch is null ? null : branch == "00000");
    }

    private static string? Clip(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length <= max ? s : s[..max];
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
