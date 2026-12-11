using Dapper;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Oms;
using WMS.BLL.Services.Oms.Platforms;
using WMS.BLL.Services.Oms.TaxDocs;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Buyer documents on a real database: monthly running numbers per type, one box document per
// order, a full tax invoice from a buyer request replaces the abbreviated one, credit notes copy
// the original, cancel rules, the public QR form, and the tax ID never stored in plain text.
[Collection("oms-db")]
public sealed class TaxDocTests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private const string BuyerTaxId = "0105536000313";
    private readonly OmsDbFixture _db;
    private readonly ChannelOrderService _orders;
    private readonly TaxDocService _docs;

    public TaxDocTests(OmsDbFixture db)
    {
        _db = db;
        _orders = new ChannelOrderService(db.Repos, new MemoryCache(new MemoryCacheOptions()));
        _docs = new TaxDocService(db.Repos, new ReverseProtector());
    }

    private async Task<Guid> NewOwnerAsync(bool vat = true, bool qrRequiresDelivered = false)
    {
        var owner = Guid.NewGuid();
        var tag = owner.ToString("N")[..6].ToUpperInvariant();
        using (var c = _db.Open())
            c.Execute(@"INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@owner, 'TX-' + @tag, N'Owner ' + @tag, 'Customer3PL');
                        INSERT master.ProductOwners (Id, ProductId, OwnerId, IsPreferred, IsActive, EffectiveFrom, CreatedAt)
                            VALUES (NEWID(), @product, @owner, 0, 1, '2026-01-01', SYSUTCDATETIME());",
                new { owner, tag, product = _db.ProductId });
        await _docs.SaveProfileAsync(T, owner, new OwnerDocProfileInput(vat, "บริษัท ทดสอบ จำกัด", vat ? "0105536000313" : null, "", "1 ถนนทดสอบ เชียงใหม่ 50200",
            vat ? "AbbreviatedTaxInvoice" : "Receipt", true, qrRequiresDelivered, false, true, 0), null);
        return owner;
    }

    private async Task<Guid> OrderAsync(Guid owner)
    {
        var r = await _orders.CreateManualAsync(T, new OffPlatformOrderRequest
        {
            OwnerId = owner, OrderedAt = DateTime.UtcNow, RecipientName = "ผู้ซื้อ", RecipientPhone = "0812345678",
            PostalCode = "50200", SubDistrictId = _db.SubDistrictId, AddressLine = "1 ถ.ทดสอบ", PaymentMethod = "Prepaid",
            Lines = { new OffPlatformOrderLineRequest { ProductId = _db.ProductId, ProductCode = "TEST-001", Quantity = 2, UnitPrice = 53.5m } },
        }, null);
        Assert.True(r.Ok, string.Join("; ", r.Problems.Select(p => p.Message)));
        return r.OrderId!.Value;
    }

    private static BuyerForm Buyer() => new("Company", "บริษัท ผู้ซื้อ จำกัด", "0-1055-36000-31-3", "1", "99 ถนนผู้ซื้อ กรุงเทพ 10110", null, null);

    [SqlFact]
    public async Task BoxDoc_Numbering_OnlyOnePerOrder_VatSplit()
    {
        var owner = await NewOwnerAsync();
        var o1 = await OrderAsync(owner);
        var o2 = await OrderAsync(owner);
        var period = TaxDocCalculator.PeriodKey(TaxDocCalculator.BangkokDate(DateTime.UtcNow))[2..];

        var (d1, n1) = await _docs.IssueAsync(T, owner, o1, "AbbreviatedTaxInvoice", null, null);
        var (_, n2) = await _docs.IssueAsync(T, owner, o2, "AbbreviatedTaxInvoice", null, null);
        var (_, r1) = await _docs.IssueAsync(T, owner, (await OrderAsync(owner)), "Receipt", null, null);
        Assert.Equal($"ABB{period}-00001", n1);
        Assert.Equal($"ABB{period}-00002", n2);
        Assert.Equal($"RE{period}-00001", r1);   // each type runs its own sequence

        await Assert.ThrowsAsync<TaxDocException>(() => _docs.IssueAsync(T, owner, o1, "Receipt", null, null));

        var doc = (await _db.Repos.TaxDocs(T).GetDocumentAsync(owner, d1))!;
        Assert.Equal(107m, doc.Doc.GrandTotal);
        Assert.Equal(7m, doc.Doc.VatAmount);
        Assert.Equal(100m, doc.Doc.SubTotal);
        Assert.Equal("บริษัท ทดสอบ จำกัด", doc.Doc.SellerLegalName);
        Assert.NotNull(doc.Doc.QrToken);
        Assert.Single(doc.Lines);
        // another owner sees nothing
        Assert.Null(await _db.Repos.TaxDocs(T).GetDocumentAsync(_db.OwnerB, d1));
    }

    [SqlFact]
    public async Task QrRequest_FullInvoiceReplacesAbbreviated_CreditNote_CancelRules()
    {
        var owner = await NewOwnerAsync();
        var order = await OrderAsync(owner);
        var (abb, _) = await _docs.IssueAsync(T, owner, order, "AbbreviatedTaxInvoice", null, null);
        var repo = _db.Repos.TaxDocs(T);
        var token = (await repo.GetDocumentAsync(owner, abb))!.Doc.QrToken!;

        await Assert.ThrowsAsync<TaxDocException>(() => _docs.SubmitPublicAsync(T, token, Buyer() with { TaxId = "1234567890123" }));
        await _docs.SubmitPublicAsync(T, token, Buyer());
        await _docs.SubmitPublicAsync(T, token, Buyer() with { BuyerName = "บริษัท ผู้ซื้อ (แก้)" });   // resubmit updates the same request
        var req = Assert.Single(await repo.GetRequestsAsync(owner, "Pending", order));
        Assert.Equal("บริษัท ผู้ซื้อ (แก้)", req.BuyerName);
        Assert.Equal("0313", req.BuyerTaxIdLast4);
        Assert.Equal("00001", req.BuyerBranchCode);
        using (var c = _db.Open())
        {
            var raw = c.ExecuteScalar<byte[]>("SELECT BuyerTaxIdEncrypted FROM taxdoc.BuyerInvoiceRequests WHERE Id = @id", new { id = req.Id })!;
            Assert.NotEqual(BuyerTaxId, System.Text.Encoding.UTF8.GetString(raw));
        }

        var (full, number) = await _docs.IssueAsync(T, owner, order, "FullTaxInvoice", req.Id, null);
        Assert.StartsWith("IV", number);
        var docs = await repo.GetForOrderAsync(owner, order);
        Assert.Equal("Replaced", docs.Single(d => d.Id == abb).Status);
        var fullDoc = (await repo.GetDocumentAsync(owner, full))!.Doc;
        Assert.Equal("บริษัท ผู้ซื้อ (แก้)", fullDoc.BuyerName);
        Assert.Equal(BuyerTaxId, _docs.RevealTaxId(fullDoc.BuyerTaxIdEncrypted));
        Assert.Equal("Issued", (await repo.GetRequestAsync(owner, req.Id))!.Status);
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.SubmitPublicAsync(T, token, Buyer()));

        var (cn, cnNo) = await _docs.CreditNoteAsync(T, owner, full, "ลูกค้าคืนสินค้า", null);
        Assert.StartsWith("CN", cnNo);
        var cnDoc = (await repo.GetDocumentAsync(owner, cn))!;
        Assert.Equal(fullDoc.GrandTotal, cnDoc.Doc.GrandTotal);
        Assert.Equal(number, cnDoc.Doc.ReplacesNumber);
        Assert.Equal("บริษัท ผู้ซื้อ (แก้)", cnDoc.Doc.BuyerName);   // buyer comes from the credited invoice
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.CreditNoteAsync(T, owner, full, "ซ้ำ", null));
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.CancelAsync(T, owner, full, "ยกเลิก", null));   // has a credit note
        await _docs.CancelAsync(T, owner, cn, "ออกผิด", null);
        await _docs.CancelAsync(T, owner, full, "ออกผิด", null);
        Assert.Equal("Cancelled", (await repo.GetDocumentAsync(owner, full))!.Doc.Status);
    }

    [SqlFact]
    public async Task PartialCreditNotes_UntilFullyCredited_DatabaseRefusesOverCredit()
    {
        var owner = await NewOwnerAsync();
        var order = await OrderAsync(owner);   // 2 × 53.50 = 107 incl. VAT
        var (abb, _) = await _docs.IssueAsync(T, owner, order, "AbbreviatedTaxInvoice", null, null);
        var repo = _db.Repos.TaxDocs(T);

        var (cn1, _) = await _docs.CreditNoteAsync(T, owner, abb, "คืน 1 ชิ้น", null, new[] { new CreditLineInput(1, 1) }, 0);
        var first = (await repo.GetDocumentAsync(owner, cn1))!;
        Assert.Equal(53.5m, first.Doc.GrandTotal);
        Assert.Equal(3.5m, first.Doc.VatAmount);
        Assert.Equal(abb, first.Doc.ReplacesDocumentId);
        Assert.Equal(1m, Assert.Single(first.Lines).Quantity);

        var basis = await _docs.GetCreditBasisAsync(T, owner, abb);
        Assert.Equal(1m, basis.Lines.Single().QuantityLeft);
        await Assert.ThrowsAsync<TaxDocException>(() =>
            _docs.CreditNoteAsync(T, owner, abb, "เกิน", null, new[] { new CreditLineInput(1, 2) }, 0));

        // Two people at once: the second note is computed from the same open amount; the database refuses it.
        var stale = CreditNoteCalculator.Compute(basis, null, null);
        var (cn2, _) = await _docs.CreditNoteAsync(T, owner, abb, "คืนอีก 1", null);
        Assert.Equal(53.5m, (await repo.GetDocumentAsync(owner, cn2))!.Doc.GrandTotal);
        var d = basis.Original.Doc;
        await Assert.ThrowsAsync<System.Data.DBConcurrencyException>(() => repo.IssueAsync(owner, new NewBuyerDocument(
            d.ChannelOrderId, "CreditNote", "CN", TaxDocCalculator.PeriodKey(DateTime.Today), DateTime.Today, stale.SubTotal, stale.VatAmount,
            stale.GrandTotal, 7, 0, 0, null, null, null, null, null, abb, null, null, "ซ้ำ", stale.Lines), null));

        Assert.True((await _docs.GetCreditBasisAsync(T, owner, abb)).FullyCredited);
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.CreditNoteAsync(T, owner, abb, "อีก", null));
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.CancelAsync(T, owner, abb, "ยกเลิก", null));
    }

    [SqlFact]
    public async Task NotVatRegistered_ReceiptOnly_QrNeedsDelivery()
    {
        var owner = await NewOwnerAsync(vat: false);
        var order = await OrderAsync(owner);
        await Assert.ThrowsAsync<TaxDocException>(() => _docs.IssueAsync(T, owner, order, "AbbreviatedTaxInvoice", null, null));
        var (id, _) = await _docs.IssueAsync(T, owner, order, "Receipt", null, null);
        var d = (await _db.Repos.TaxDocs(T).GetDocumentAsync(owner, id))!.Doc;
        Assert.Equal(0m, d.VatAmount);
        Assert.Null(d.QrToken);

        var vatOwner = await NewOwnerAsync(qrRequiresDelivered: true);
        var o2 = await OrderAsync(vatOwner);
        var (abb, _) = await _docs.IssueAsync(T, vatOwner, o2, "AbbreviatedTaxInvoice", null, null);
        var token = (await _db.Repos.TaxDocs(T).GetDocumentAsync(vatOwner, abb))!.Doc.QrToken!;
        var e = await Assert.ThrowsAsync<TaxDocException>(() => _docs.SubmitPublicAsync(T, token, Buyer()));
        Assert.Contains("ได้รับสินค้า", e.Message);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _docs.SubmitPublicAsync(T, "nope", Buyer()));
    }

    // Reversible stand-in for Data Protection: enough to prove the column is not plain text.
    private sealed class ReverseProtector : ISecretProtector
    {
        public byte[] Protect(string plaintext) => System.Text.Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray()) + "#");
        public string Unprotect(byte[] ciphertext) => new(System.Text.Encoding.UTF8.GetString(ciphertext).TrimEnd('#').Reverse().ToArray());
    }
}
