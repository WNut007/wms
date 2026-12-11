using System.Data;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Buyer tax documents + the 3PL's own issuer profile. Every query filters by OwnerId except the public QR
// lookup, where the random token itself is the key (the form shows nothing personal).
internal sealed class TaxDocRepository : ITaxDocRepository
{
    private readonly IDbConnection _db;
    public TaxDocRepository(IDbConnection db) => _db = db;

    // ── Owner doc profile ───────────────────────────────────────────────

    public Task<OwnerDocProfileRow?> GetProfileAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<OwnerDocProfileRow?>(new CommandDefinition(
            @"SELECT OwnerId, IsVatRegistered, SellerLegalName, SellerTaxId, SellerBranchCode, SellerAddress, BoxDocumentType, PrintRequestQr,
                     QrRequiresDelivered, AutoIssueFromPlatformRequest, VatIncludedInPrice, Version
              FROM taxdoc.OwnerDocProfiles WHERE OwnerId = @ownerId", new { ownerId }, cancellationToken: ct));

    public async Task<bool> SaveProfileAsync(Guid ownerId, OwnerDocProfileInput p, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF EXISTS (SELECT 1 FROM taxdoc.OwnerDocProfiles WHERE OwnerId = @ownerId)
                  UPDATE taxdoc.OwnerDocProfiles SET IsVatRegistered = @IsVatRegistered, SellerLegalName = @SellerLegalName, SellerTaxId = @SellerTaxId,
                         SellerBranchCode = @SellerBranchCode, SellerAddress = @SellerAddress, BoxDocumentType = @BoxDocumentType,
                         PrintRequestQr = @PrintRequestQr, QrRequiresDelivered = @QrRequiresDelivered,
                         AutoIssueFromPlatformRequest = @AutoIssueFromPlatformRequest, VatIncludedInPrice = @VatIncludedInPrice,
                         UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE OwnerId = @ownerId AND Version = @Version;
              ELSE
                  INSERT INTO taxdoc.OwnerDocProfiles (OwnerId, IsVatRegistered, SellerLegalName, SellerTaxId, SellerBranchCode, SellerAddress,
                         BoxDocumentType, PrintRequestQr, QrRequiresDelivered, AutoIssueFromPlatformRequest, VatIncludedInPrice, CreatedBy)
                  VALUES (@ownerId, @IsVatRegistered, @SellerLegalName, @SellerTaxId, @SellerBranchCode, @SellerAddress,
                         @BoxDocumentType, @PrintRequestQr, @QrRequiresDelivered, @AutoIssueFromPlatformRequest, @VatIncludedInPrice, @userId);
              SELECT @@ROWCOUNT;",
            new
            {
                ownerId, userId, p.IsVatRegistered, p.SellerLegalName, p.SellerTaxId, p.SellerBranchCode, p.SellerAddress, p.BoxDocumentType,
                p.PrintRequestQr, p.QrRequiresDelivered, p.AutoIssueFromPlatformRequest, p.VatIncludedInPrice, p.Version,
            }, cancellationToken: ct)) == 1;

    // ── Issuer (our company, for billing invoices) ──────────────────────

    public Task<IssuerProfileRow?> GetIssuerAsync(CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<IssuerProfileRow?>(new CommandDefinition(
            "SELECT LegalName, TaxId, BranchCode, Address, Phone, Email, BankDetails, Version FROM billing.IssuerProfile WHERE Id = 1",
            cancellationToken: ct));

    public async Task<bool> SaveIssuerAsync(IssuerProfileRow p, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF EXISTS (SELECT 1 FROM billing.IssuerProfile WHERE Id = 1)
                  UPDATE billing.IssuerProfile SET LegalName = @LegalName, TaxId = @TaxId, BranchCode = @BranchCode, Address = @Address,
                         Phone = @Phone, Email = @Email, BankDetails = @BankDetails, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                         Version = Version + 1
                  WHERE Id = 1 AND Version = @Version;
              ELSE
                  INSERT INTO billing.IssuerProfile (Id, LegalName, TaxId, BranchCode, Address, Phone, Email, BankDetails, UpdatedAt, UpdatedBy)
                  VALUES (1, @LegalName, @TaxId, @BranchCode, @Address, @Phone, @Email, @BankDetails, SYSUTCDATETIME(), @userId);
              SELECT @@ROWCOUNT;",
            new { p.LegalName, p.TaxId, p.BranchCode, p.Address, p.Phone, p.Email, p.BankDetails, p.Version, userId }, cancellationToken: ct)) == 1;

    // ── Orders → documents ──────────────────────────────────────────────

    public async Task<DocOrder?> GetOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            @"SELECT o.Id, o.OwnerId, o.ExternalOrderNumber, o.ExternalOrderId, o.Status, o.OrderedAt, o.Currency,
                     o.ShippingFeeBuyer, o.SellerDiscount, o.VoucherSeller, o.TotalAmount,
                     o.RecipientName, o.RecipientPhone, o.AddressLine, COALESCE(sd.NameTh, o.SubDistrict) AS SubDistrict,
                     COALESCE(d.NameTh, o.District) AS District, COALESCE(pv.NameTh, o.Province) AS Province, o.PostalCode, s.ShopName
              FROM oms.ChannelOrders o
              JOIN oms.Shops s ON s.Id = o.ShopId
              LEFT JOIN master.GeoSubDistricts sd ON sd.Id = o.SubDistrictId
              LEFT JOIN master.GeoDistricts d ON d.Id = o.DistrictId
              LEFT JOIN master.GeoProvinces pv ON pv.Id = o.ProvinceId
              WHERE o.Id = @orderId AND o.OwnerId = @ownerId;
              SELECT l.LineNumber, l.SellerSku, l.ItemName, l.Quantity - l.CancelledQty AS Quantity, l.UnitPrice, l.LineDiscount
              FROM oms.ChannelOrderLines l JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId
              WHERE l.ChannelOrderId = @orderId AND o.OwnerId = @ownerId AND l.Status = 'Active' AND l.Quantity - l.CancelledQty > 0
              ORDER BY l.LineNumber;",
            new { ownerId, orderId }, cancellationToken: ct));
        var h = await grid.ReadSingleOrDefaultAsync<DocOrderHeader>();
        return h is null ? null : new DocOrder(h, (await grid.ReadAsync<DocOrderLine>()).ToList());
    }

    private const string DocCols = @"
        b.Id, b.ChannelOrderId, b.DocType, b.DocNumber, b.IssueDate, b.SubTotal, b.VatAmount, b.GrandTotal, b.Status, b.ReplacesDocumentId,
        b.BuyerInvoiceRequestId, b.QrToken, b.CancelledAt, b.CancelReason, b.Reason,
        COALESCE(o.ExternalOrderNumber, o.ExternalOrderId) AS OrderNumber, COALESCE(r.BuyerName, o.RecipientName) AS BuyerName, b.CreatedAt";

    private const string DocFrom = @"
        FROM taxdoc.BuyerDocuments b
        JOIN oms.ChannelOrders o ON o.Id = b.ChannelOrderId
        LEFT JOIN taxdoc.BuyerDocuments rp ON rp.Id = b.ReplacesDocumentId AND rp.OwnerId = b.OwnerId
        LEFT JOIN taxdoc.BuyerInvoiceRequests r ON r.Id = COALESCE(b.BuyerInvoiceRequestId, rp.BuyerInvoiceRequestId)";

    public async Task<IReadOnlyList<BuyerDocumentRow>> GetForOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<BuyerDocumentRow>(new CommandDefinition(
            $"SELECT {DocCols} {DocFrom} WHERE b.OwnerId = @ownerId AND b.ChannelOrderId = @orderId ORDER BY b.CreatedAt",
            new { ownerId, orderId }, cancellationToken: ct))).ToList();

    public async Task<(IReadOnlyList<BuyerDocumentRow> Rows, int Total)> GetPagedAsync(Guid ownerId, TaxDocFilter f, CancellationToken ct = default)
    {
        var where = "b.OwnerId = @ownerId";
        if (!string.IsNullOrWhiteSpace(f.DocType)) where += " AND b.DocType = @DocType";
        if (!string.IsNullOrWhiteSpace(f.Status)) where += " AND b.Status = @Status";
        string? like = null;
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            like = f.Search.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
            where += " AND (b.DocNumber LIKE @like OR o.ExternalOrderNumber LIKE @like OR o.ExternalOrderId LIKE @like)";
        }
        var size = Math.Clamp(f.PageSize, 10, 200);
        var skip = (Math.Max(1, f.Page) - 1) * size;
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            $@"SELECT {DocCols} {DocFrom} WHERE {where} ORDER BY b.IssueDate DESC, b.CreatedAt DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;
               SELECT COUNT(*) {DocFrom} WHERE {where};",
            new { ownerId, f.DocType, f.Status, like, skip, size }, cancellationToken: ct));
        var rows = (await grid.ReadAsync<BuyerDocumentRow>()).ToList();
        return (rows, await grid.ReadSingleAsync<int>());
    }

    public async Task<BuyerDocumentDetail?> GetDocumentAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            @"SELECT b.Id, b.OwnerId, b.ChannelOrderId, b.DocType, b.DocNumber, b.IssueDate, b.SubTotal, b.VatAmount, b.GrandTotal, b.VatRate,
                     b.ShippingFee, b.Discount, b.Status, b.CancelReason, b.Reason, b.QrToken,
                     b.SellerLegalName, b.SellerTaxId, b.SellerBranchCode, b.SellerAddress,
                     COALESCE(o.ExternalOrderNumber, o.ExternalOrderId) AS OrderNumber, o.OrderedAt, o.RecipientName,
                     CONCAT_WS(' ', o.AddressLine, COALESCE(sd.NameTh, o.SubDistrict), COALESCE(d.NameTh, o.District), COALESCE(pv.NameTh, o.Province), o.PostalCode) AS RecipientAddress,
                     r.BuyerType, r.BuyerName, r.BuyerTaxIdLast4, r.BuyerTaxIdEncrypted, r.BuyerBranchCode, r.BuyerAddress,
                     rp.DocNumber AS ReplacesNumber, rp.DocType AS ReplacesDocType, b.ReplacesDocumentId
              FROM taxdoc.BuyerDocuments b
              JOIN oms.ChannelOrders o ON o.Id = b.ChannelOrderId
              LEFT JOIN master.GeoSubDistricts sd ON sd.Id = o.SubDistrictId
              LEFT JOIN master.GeoDistricts d ON d.Id = o.DistrictId
              LEFT JOIN master.GeoProvinces pv ON pv.Id = o.ProvinceId
              LEFT JOIN taxdoc.BuyerDocuments rp ON rp.Id = b.ReplacesDocumentId AND rp.OwnerId = b.OwnerId
              -- a credit note shows the buyer of the invoice it credits
              LEFT JOIN taxdoc.BuyerInvoiceRequests r ON r.Id = COALESCE(b.BuyerInvoiceRequestId, rp.BuyerInvoiceRequestId)
              WHERE b.Id = @documentId AND b.OwnerId = @ownerId;
              SELECT l.[LineNo], l.Sku, l.Description, l.Quantity, l.UnitPrice, l.Discount, l.Amount
              FROM taxdoc.BuyerDocumentLines l JOIN taxdoc.BuyerDocuments b ON b.Id = l.DocumentId
              WHERE l.DocumentId = @documentId AND b.OwnerId = @ownerId ORDER BY l.[LineNo];",
            new { ownerId, documentId }, cancellationToken: ct));
        var doc = await grid.ReadSingleOrDefaultAsync<BuyerDocumentFull>();
        return doc is null ? null : new BuyerDocumentDetail(doc, (await grid.ReadAsync<BuyerDocumentLineRow>()).ToList());
    }

    // Next number + document + lines (+ replaced document / request status) in one transaction. The sequence row
    // is read with UPDLOCK so two issuers never get the same number; numbers have no gaps unless a tx rolls back.
    public Task<(Guid Id, string Number)> IssueAsync(Guid ownerId, NewBuyerDocument d, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var n = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"DECLARE @n INT;
                  SELECT @n = NextNumber FROM taxdoc.DocumentSequences WITH (UPDLOCK, HOLDLOCK)
                  WHERE OwnerId = @ownerId AND DocType = @DocType AND PeriodKey = @PeriodKey;
                  IF @n IS NULL
                  BEGIN
                      SET @n = 1;
                      INSERT INTO taxdoc.DocumentSequences (OwnerId, DocType, Prefix, PeriodKey, NextNumber) VALUES (@ownerId, @DocType, @Prefix, @PeriodKey, 2);
                  END
                  ELSE UPDATE taxdoc.DocumentSequences SET NextNumber = @n + 1 WHERE OwnerId = @ownerId AND DocType = @DocType AND PeriodKey = @PeriodKey;
                  SELECT @n;",
                new { ownerId, d.DocType, d.Prefix, d.PeriodKey }, tx, cancellationToken: ct));
            if (d.DocType == "CreditNote" && d.ReplacesDocumentId is { } credited)
            {
                // Lock the invoice, then make sure all its credit notes together stay within it (line quantities and money).
                var over = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                    @"DECLARE @grand DECIMAL(18,2) = (SELECT GrandTotal FROM taxdoc.BuyerDocuments WITH (UPDLOCK, HOLDLOCK)
                                                      WHERE Id = @credited AND OwnerId = @ownerId AND Status = 'Issued');
                      IF @grand IS NULL SELECT 1;
                      ELSE IF (SELECT COALESCE(SUM(GrandTotal), 0) FROM taxdoc.BuyerDocuments
                               WHERE ReplacesDocumentId = @credited AND DocType = 'CreditNote' AND Status = 'Issued') + @GrandTotal > @grand SELECT 1;
                      ELSE IF EXISTS (
                          SELECT 1 FROM taxdoc.BuyerDocumentLines ol
                          JOIN OPENJSON(@lines) WITH (N INT '$.n', Qty DECIMAL(18,4) '$.q') x ON x.N = ol.[LineNo]
                          WHERE ol.DocumentId = @credited
                            AND x.Qty + COALESCE((SELECT SUM(cl.Quantity) FROM taxdoc.BuyerDocumentLines cl
                                                  JOIN taxdoc.BuyerDocuments c ON c.Id = cl.DocumentId
                                                  WHERE c.ReplacesDocumentId = @credited AND c.DocType = 'CreditNote' AND c.Status = 'Issued'
                                                    AND cl.[LineNo] = ol.[LineNo]), 0) > ol.Quantity) SELECT 1;
                      ELSE SELECT 0;",
                    new
                    {
                        credited, ownerId, d.GrandTotal,
                        lines = System.Text.Json.JsonSerializer.Serialize(d.Lines.Select(l => new { n = l.LineNo, q = l.Quantity })),
                    }, tx, cancellationToken: ct));
                if (over == 1) throw new DBConcurrencyException("credit notes would exceed the invoice");
            }
            var number = $"{d.Prefix}{d.PeriodKey[2..]}-{n:00000}";
            var id = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO taxdoc.BuyerDocuments (Id, OwnerId, ChannelOrderId, BuyerInvoiceRequestId, DocType, DocNumber, IssueDate, SubTotal, VatAmount,
                         GrandTotal, Status, ReplacesDocumentId, QrToken, VatRate, ShippingFee, Discount, SellerLegalName, SellerTaxId, SellerBranchCode,
                         SellerAddress, Reason, ETaxStatus, CreatedBy)
                  VALUES (@id, @ownerId, @ChannelOrderId, @BuyerInvoiceRequestId, @DocType, @number, @IssueDate, @SubTotal, @VatAmount,
                         @GrandTotal, 'Issued', @ReplacesDocumentId, @QrToken, @VatRate, @ShippingFee, @Discount, @SellerLegalName, @SellerTaxId, @SellerBranchCode,
                         @SellerAddress, @Reason, 'NotApplicable', @userId);",
                new
                {
                    id, ownerId, d.ChannelOrderId, d.BuyerInvoiceRequestId, d.DocType, number, d.IssueDate, d.SubTotal, d.VatAmount, d.GrandTotal,
                    d.ReplacesDocumentId, d.QrToken, d.VatRate, d.ShippingFee, d.Discount, d.SellerLegalName, d.SellerTaxId, d.SellerBranchCode,
                    d.SellerAddress, d.Reason, userId,
                }, tx, cancellationToken: ct));
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO taxdoc.BuyerDocumentLines (DocumentId, [LineNo], Sku, Description, Quantity, UnitPrice, Discount, Amount)
                  VALUES (@id, @LineNo, @Sku, @Description, @Quantity, @UnitPrice, @Discount, @Amount)",
                d.Lines.Select(l => new { id, l.LineNo, l.Sku, l.Description, l.Quantity, l.UnitPrice, l.Discount, l.Amount }), tx, cancellationToken: ct));
            if (d.ReplacesDocumentId is { } old && d.ReplaceStatus is { } st)
            {
                var changed = await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE taxdoc.BuyerDocuments SET Status = @st, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE Id = @old AND OwnerId = @ownerId AND Status = 'Issued'",
                    new { st, old, ownerId, userId }, tx, cancellationToken: ct));
                if (changed != 1) throw new DBConcurrencyException("replaced document is no longer issued");
            }
            if (d.BuyerInvoiceRequestId is { } req)
                await _db.ExecuteAsync(new CommandDefinition(
                    @"UPDATE taxdoc.BuyerInvoiceRequests SET Status = 'Issued', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE Id = @req AND OwnerId = @ownerId",
                    new { req, ownerId, userId }, tx, cancellationToken: ct));
            return (id, number);
        }, ct);

    public async Task<bool> CancelAsync(Guid ownerId, Guid documentId, string reason, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE taxdoc.BuyerDocuments SET Status = 'Cancelled', CancelledAt = SYSUTCDATETIME(), CancelReason = @reason,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @documentId AND OwnerId = @ownerId AND Status = 'Issued'",
            new { ownerId, documentId, reason, userId }, cancellationToken: ct)) == 1;

    public async Task<TaxDocCounts> GetCountsAsync(Guid ownerId, CancellationToken ct = default) =>
        await _db.QuerySingleAsync<TaxDocCounts>(new CommandDefinition(
            @"SELECT (SELECT COUNT(*) FROM taxdoc.BuyerDocuments WHERE OwnerId = @ownerId) AS Documents,
                     (SELECT COUNT(*) FROM taxdoc.BuyerInvoiceRequests WHERE OwnerId = @ownerId AND Status = 'Pending') AS PendingRequests",
            new { ownerId }, cancellationToken: ct));

    // ── Buyer requests for a full tax invoice ───────────────────────────

    private const string ReqCols = @"
        r.Id, r.OwnerId, r.ChannelOrderId, r.Source, r.RequestToken, r.BuyerType, r.BuyerName, r.BuyerTaxIdLast4, r.BuyerBranchCode,
        r.BuyerAddress, r.BuyerEmail, r.BuyerPhone, r.Status, r.SubmittedAt, COALESCE(o.ExternalOrderNumber, o.ExternalOrderId) AS OrderNumber, r.Version";

    public async Task<IReadOnlyList<BuyerInvoiceRequestRow>> GetRequestsAsync(Guid ownerId, string? status, Guid? orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<BuyerInvoiceRequestRow>(new CommandDefinition(
            $@"SELECT TOP 200 {ReqCols} FROM taxdoc.BuyerInvoiceRequests r JOIN oms.ChannelOrders o ON o.Id = r.ChannelOrderId
               WHERE r.OwnerId = @ownerId AND (@status IS NULL OR r.Status = @status) AND (@orderId IS NULL OR r.ChannelOrderId = @orderId)
               ORDER BY r.SubmittedAt DESC",
            new { ownerId, status, orderId }, cancellationToken: ct))).ToList();

    public Task<BuyerInvoiceRequestRow?> GetRequestAsync(Guid ownerId, Guid requestId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<BuyerInvoiceRequestRow?>(new CommandDefinition(
            $"SELECT {ReqCols} FROM taxdoc.BuyerInvoiceRequests r JOIN oms.ChannelOrders o ON o.Id = r.ChannelOrderId WHERE r.Id = @requestId AND r.OwnerId = @ownerId",
            new { ownerId, requestId }, cancellationToken: ct));

    // One request per QR token: a buyer who submits again replaces their own Pending request.
    public Task<Guid> SaveRequestAsync(Guid ownerId, BuyerInvoiceRequestInput r, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<Guid>(new CommandDefinition(
            @"DECLARE @id UNIQUEIDENTIFIER = (SELECT Id FROM taxdoc.BuyerInvoiceRequests WITH (UPDLOCK)
                                              WHERE RequestToken = @RequestToken AND @RequestToken IS NOT NULL AND OwnerId = @ownerId AND Status = 'Pending');
              IF @id IS NULL
              BEGIN
                  SET @id = NEWID();
                  INSERT INTO taxdoc.BuyerInvoiceRequests (Id, OwnerId, ChannelOrderId, Source, RequestToken, BuyerType, BuyerName, BuyerTaxIdEncrypted,
                         BuyerTaxIdLast4, BuyerBranchCode, BuyerAddress, IsHeadOffice, BuyerEmail, BuyerPhone, CreatedBy)
                  VALUES (@id, @ownerId, @ChannelOrderId, @Source, @RequestToken, @BuyerType, @BuyerName, @BuyerTaxIdEncrypted,
                         @BuyerTaxIdLast4, @BuyerBranchCode, @BuyerAddress, @IsHeadOffice, @BuyerEmail, @BuyerPhone, @userId);
              END
              ELSE
                  UPDATE taxdoc.BuyerInvoiceRequests SET BuyerType = @BuyerType, BuyerName = @BuyerName, BuyerTaxIdEncrypted = @BuyerTaxIdEncrypted,
                         BuyerTaxIdLast4 = @BuyerTaxIdLast4, BuyerBranchCode = @BuyerBranchCode, BuyerAddress = @BuyerAddress, IsHeadOffice = @IsHeadOffice,
                         BuyerEmail = @BuyerEmail, BuyerPhone = @BuyerPhone, SubmittedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
                  WHERE Id = @id;
              SELECT @id;",
            new
            {
                ownerId, userId, r.ChannelOrderId, r.Source, r.RequestToken, r.BuyerType, r.BuyerName, r.BuyerTaxIdEncrypted, r.BuyerTaxIdLast4,
                r.BuyerBranchCode, r.BuyerAddress, r.IsHeadOffice, r.BuyerEmail, r.BuyerPhone,
            }, tx, cancellationToken: ct)), ct);

    public async Task<bool> SetRequestStatusAsync(Guid ownerId, Guid requestId, string from, string to, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE taxdoc.BuyerInvoiceRequests SET Status = @to, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @requestId AND OwnerId = @ownerId AND Status = @from",
            new { ownerId, requestId, from, to, userId }, cancellationToken: ct)) == 1;

    public Task<byte[]?> GetRequestTaxIdAsync(Guid ownerId, Guid requestId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<byte[]?>(new CommandDefinition(
            "SELECT BuyerTaxIdEncrypted FROM taxdoc.BuyerInvoiceRequests WHERE Id = @requestId AND OwnerId = @ownerId",
            new { ownerId, requestId }, cancellationToken: ct));

    public Task<TaxQrTarget?> FindQrAsync(string token, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<TaxQrTarget?>(new CommandDefinition(
            @"SELECT b.OwnerId, b.ChannelOrderId, b.Id AS DocumentId, b.DocNumber, COALESCE(o.ExternalOrderNumber, o.ExternalOrderId) AS OrderNumber,
                     o.Status AS OrderStatus, b.GrandTotal, b.SellerLegalName,
                     CAST(CASE WHEN EXISTS (SELECT 1 FROM taxdoc.BuyerDocuments f WHERE f.ChannelOrderId = b.ChannelOrderId AND f.DocType = 'FullTaxInvoice'
                                            AND f.Status = 'Issued') THEN 1 ELSE 0 END AS BIT) AS HasFullInvoice,
                     (SELECT TOP 1 r.Status FROM taxdoc.BuyerInvoiceRequests r WHERE r.RequestToken = b.QrToken ORDER BY r.SubmittedAt DESC) AS RequestStatus
              FROM taxdoc.BuyerDocuments b JOIN oms.ChannelOrders o ON o.Id = b.ChannelOrderId
              WHERE b.QrToken = @token",
            new { token }, cancellationToken: ct));

    private async Task<T> InTxAsync<T>(Func<IDbTransaction?, Task<T>> work, CancellationToken ct)
    {
        var opened = false;
        if (_db.State != ConnectionState.Open) { _db.Open(); opened = true; }
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            var result = await work(tx);
            tx?.Commit();
            return result;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            if (opened && !hasAmbient) _db.Close();
        }
    }
}

// Our own company (the tenant's operator), printed on Billing invoices and buyer tax documents. One row per tenant.
public sealed record IssuerProfileRow(string LegalName, string? TaxId, string? BranchCode, string? Address, string? Phone,
    string? Email, string? BankDetails, int Version);
