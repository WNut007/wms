namespace WMS.DAL.Repositories.Oms;

// Buyer tax documents (schema taxdoc). The Owner is the legal issuer: its doc profile holds seller identity,
// VAT registration and what goes in the box. Documents copy seller identity and lines when issued.

public sealed record OwnerDocProfileRow(
    Guid OwnerId, bool IsVatRegistered, string? SellerLegalName, string? SellerTaxId, string? SellerBranchCode, string? SellerAddress,
    string BoxDocumentType, bool PrintRequestQr, bool QrRequiresDelivered, bool AutoIssueFromPlatformRequest, bool VatIncludedInPrice, int Version);

public sealed record OwnerDocProfileInput(
    bool IsVatRegistered, string? SellerLegalName, string? SellerTaxId, string? SellerBranchCode, string? SellerAddress,
    string BoxDocumentType, bool PrintRequestQr, bool QrRequiresDelivered, bool AutoIssueFromPlatformRequest, bool VatIncludedInPrice, int Version);

// What an order contributes to a document.
public sealed record DocOrderHeader(
    Guid Id, Guid OwnerId, string? ExternalOrderNumber, string ExternalOrderId, string Status, DateTime OrderedAt, string Currency,
    decimal ShippingFeeBuyer, decimal SellerDiscount, decimal VoucherSeller, decimal TotalAmount,
    string? RecipientName, string? RecipientPhone, string? AddressLine, string? SubDistrict, string? District, string? Province, string? PostalCode,
    string? ShopName);

public sealed record DocOrderLine(int LineNumber, string? SellerSku, string ItemName, decimal Quantity, decimal UnitPrice, decimal LineDiscount);

public sealed record DocOrder(DocOrderHeader Header, IReadOnlyList<DocOrderLine> Lines);

public sealed record BuyerDocumentRow(
    Guid Id, Guid ChannelOrderId, string DocType, string DocNumber, DateTime IssueDate, decimal SubTotal, decimal VatAmount, decimal GrandTotal,
    string Status, Guid? ReplacesDocumentId, Guid? BuyerInvoiceRequestId, string? QrToken, DateTime? CancelledAt, string? CancelReason,
    string? Reason, string? OrderNumber, string? BuyerName, DateTime CreatedAt);

public sealed record BuyerDocumentLineRow(int LineNo, string? Sku, string Description, decimal Quantity, decimal UnitPrice, decimal Discount, decimal Amount);

// Full view of one document for printing (seller identity as frozen at issue; buyer = request or order recipient).
public sealed record BuyerDocumentFull(
    Guid Id, Guid OwnerId, Guid ChannelOrderId, string DocType, string DocNumber, DateTime IssueDate,
    decimal SubTotal, decimal VatAmount, decimal GrandTotal, decimal VatRate, decimal ShippingFee, decimal Discount,
    string Status, string? CancelReason, string? Reason, string? QrToken,
    string? SellerLegalName, string? SellerTaxId, string? SellerBranchCode, string? SellerAddress,
    string? OrderNumber, DateTime OrderedAt, string? RecipientName, string? RecipientAddress,
    string? BuyerType, string? BuyerName, string? BuyerTaxIdLast4, byte[]? BuyerTaxIdEncrypted, string? BuyerBranchCode, string? BuyerAddress,
    string? ReplacesNumber, string? ReplacesDocType, Guid? ReplacesDocumentId);

public sealed record BuyerDocumentDetail(BuyerDocumentFull Doc, IReadOnlyList<BuyerDocumentLineRow> Lines);

public sealed record NewBuyerDocument(
    Guid ChannelOrderId, string DocType, string Prefix, string PeriodKey, DateTime IssueDate,
    decimal SubTotal, decimal VatAmount, decimal GrandTotal, decimal VatRate, decimal ShippingFee, decimal Discount,
    string? SellerLegalName, string? SellerTaxId, string? SellerBranchCode, string? SellerAddress,
    Guid? BuyerInvoiceRequestId, Guid? ReplacesDocumentId, string? ReplaceStatus, string? QrToken, string? Reason,
    IReadOnlyList<BuyerDocumentLineRow> Lines);

public sealed record BuyerInvoiceRequestRow(
    Guid Id, Guid OwnerId, Guid ChannelOrderId, string Source, string? RequestToken, string BuyerType, string BuyerName,
    string? BuyerTaxIdLast4, string? BuyerBranchCode, string BuyerAddress, string? BuyerEmail, string? BuyerPhone,
    string Status, DateTime SubmittedAt, string? OrderNumber, int Version);

public sealed record BuyerInvoiceRequestInput(
    Guid ChannelOrderId, string Source, string? RequestToken, string BuyerType, string BuyerName, byte[]? BuyerTaxIdEncrypted,
    string? BuyerTaxIdLast4, string? BuyerBranchCode, string BuyerAddress, string? BuyerEmail, string? BuyerPhone, bool? IsHeadOffice);

public sealed record TaxDocFilter(string? Search, string? DocType, string? Status, int Page = 1, int PageSize = 50);

public sealed record TaxDocCounts(int Documents, int PendingRequests);

// A QR token resolved for the public buyer form: which Owner and order, and whether a request was already sent.
public sealed record TaxQrTarget(Guid OwnerId, Guid ChannelOrderId, Guid DocumentId, string DocNumber, string? OrderNumber,
    string OrderStatus, decimal GrandTotal, string? SellerLegalName, bool HasFullInvoice, string? RequestStatus);
