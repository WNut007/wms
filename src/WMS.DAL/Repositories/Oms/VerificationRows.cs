namespace WMS.DAL.Repositories.Oms;

// Item 9 - slip + order verification rows. Classes (not positional records) so Dapper binds by name.

public sealed class VerificationRuleRow
{
    public Guid Id { get; set; }
    public Guid? OwnerId { get; set; }
    public Guid? ShopId { get; set; }
    public string? ShopName { get; set; }
    public string Name { get; set; } = "";
    public string RuleType { get; set; } = "";
    public string? ParamsJson { get; set; }
    public string? ConditionText { get; set; }
    public string OnFail { get; set; } = "Hold";
    public bool OnPassAutoRelease { get; set; }
    public decimal MinConfidencePct { get; set; }
    public int Priority { get; set; }
    public bool IsActive { get; set; }
    public int Version { get; set; }
}

public sealed record NewVerificationRule(
    Guid Id, Guid? OwnerId, Guid? ShopId, string Name, string RuleType, string? ParamsJson, string? ConditionText,
    string OnFail, bool OnPassAutoRelease, decimal MinConfidencePct, int Priority);

public sealed record VerificationRuleUpdate(
    Guid Id, string Name, string? ParamsJson, string? ConditionText, string OnFail, bool OnPassAutoRelease,
    decimal MinConfidencePct, bool IsActive, int Version);

public sealed class OwnerBankAccountRow
{
    public Guid Id { get; set; }
    public string BankCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public byte[] AccountNumberEncrypted { get; set; } = Array.Empty<byte>();
    public string AccountLast4 { get; set; } = "";
    public bool IsActive { get; set; }
}

public sealed class PaymentSlipRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ChannelOrderId { get; set; }
    public string OrderNumber { get; set; } = "";
    public string OrderStatus { get; set; } = "";
    public string PaymentStatus { get; set; } = "";
    public decimal OrderTotal { get; set; }
    public Guid FileId { get; set; }
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public string Source { get; set; } = "Upload";
    public decimal? ExtractedAmount { get; set; }
    public DateTime? ExtractedPaidAt { get; set; }
    public string? ExtractedRef { get; set; }
    public string? ExtractedBank { get; set; }
    public string? ReceiverAccountLast4 { get; set; }
    public string? ReceiverAccountMasked { get; set; }
    public string? ReceiverName { get; set; }
    public string? SenderNameMasked { get; set; }
    public decimal? ConfidencePct { get; set; }
    public Guid? DuplicateOfSlipId { get; set; }
    public string? DuplicateOrderNumber { get; set; }
    public string MatchStatus { get; set; } = "Pending";
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewNote { get; set; }
    public string? ReadBy { get; set; }
    public DateTime? ReadAt { get; set; }
    public string? ReadError { get; set; }
    public byte[]? FileSha256 { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
    public int Version { get; set; }
}

public sealed record NewPaymentSlip(Guid Id, Guid OwnerId, Guid ChannelOrderId, Guid FileId, string Source, byte[] FileSha256, Guid? DuplicateOfSlipId);

// What was read off the slip (by the AI or typed by staff).
public sealed record SlipReadingInput(
    decimal? Amount, DateTime? PaidAtUtc, string? Reference, string? Bank, string? ReceiverName, string? ReceiverAccountMasked,
    string? SenderNameMasked, decimal? ConfidencePct, string ReadBy, string? ReadError);

public sealed record SlipFilter(string? Search, string View, int Page, int PageSize);

public sealed class VerificationResultRow
{
    public long Id { get; set; }
    public Guid VerificationRuleId { get; set; }
    public string RuleName { get; set; } = "";
    public string RuleType { get; set; } = "";
    public Guid? PaymentSlipId { get; set; }
    public string Result { get; set; } = "";
    public string? Detail { get; set; }
    public decimal? ConfidencePct { get; set; }
    public string? ModelName { get; set; }
    public DateTime CheckedAt { get; set; }
    public string? OverriddenByName { get; set; }
    public DateTime? OverriddenAt { get; set; }
    public string? OverrideNote { get; set; }
}

public sealed record NewVerificationResult(Guid RuleId, Guid? PaymentSlipId, string Result, string? Detail, decimal? ConfidencePct, string? ModelName);

public sealed class OrderVerifyFactsRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ShopId { get; set; }
    public string OrderNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public int Version { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTime OrderedAt { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? PostalCode { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string DeliveryMethod { get; set; } = "";
    public string PaymentMethod { get; set; } = "";
    public string PaymentStatus { get; set; } = "";
    public string VerificationStatus { get; set; } = "";
    public DateTime? VerificationCheckedAt { get; set; }
    public string? BuyerNote { get; set; }
}

public sealed class FlaggedOrderRow
{
    public Guid Id { get; set; }
    public string OrderNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public string VerificationStatus { get; set; } = "";
    public decimal TotalAmount { get; set; }
    public DateTime? VerificationCheckedAt { get; set; }
    public string? Reasons { get; set; }
    public bool HasOpenHold { get; set; }
}

public sealed record VerifyCounts(int SlipsWaiting, int SlipsAll, int OrdersFlagged);

public sealed record OwnerOrderRef(Guid OwnerId, Guid OrderId);
public sealed record OwnerSlipRef(Guid OwnerId, Guid SlipId);

public sealed class VerifyLineRow
{
    public string? SellerSku { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}
