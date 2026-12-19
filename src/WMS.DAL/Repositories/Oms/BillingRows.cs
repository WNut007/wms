namespace WMS.DAL.Repositories.Oms;

// 3PL billing read/write shapes. DATE columns come back as DateTime (Dapper records need exact types).

public sealed record RateCardRow(
    Guid Id, Guid OwnerId, string Code, string Name, DateTime EffectiveFrom, DateTime? EffectiveTo,
    string Currency, decimal? MinimumMonthlyCharge, string Status, int Version, int LineCount);

public sealed record RateCardLineRow(
    Guid Id, Guid RateCardId, string ActivityType, string Basis, decimal? UnitPrice, string? TierMeasure,
    string? StorageUnit, decimal? MarkupPct, string? Description, bool IsActive);

public sealed record RateCardTierRow(Guid Id, Guid RateCardLineId, decimal RangeFrom, decimal? RangeTo, decimal Price);

public sealed record SurchargeRuleRow(
    Guid Id, Guid RateCardId, string Code, string Name, string? AppliesToActivityType, string Measure,
    string WeightBasis, string Scope, decimal? RangeFrom, decimal? RangeTo, string? MatchText,
    string AmountType, decimal Amount, bool IsActive);

public sealed record RateCardSet(
    RateCardRow Card, IReadOnlyList<RateCardLineRow> Lines, IReadOnlyList<RateCardTierRow> Tiers,
    IReadOnlyList<SurchargeRuleRow> Surcharges);

public sealed record RateCardHeaderInput(
    Guid? Id, string Code, string Name, DateTime EffectiveFrom, DateTime? EffectiveTo, decimal? MinimumMonthlyCharge, int Version);

public sealed record RateCardLineInput(
    string ActivityType, string Basis, decimal? UnitPrice, string? TierMeasure, string? StorageUnit,
    decimal? MarkupPct, string? Description, IReadOnlyList<RateTierInput> Tiers);

public sealed record RateTierInput(decimal RangeFrom, decimal? RangeTo, decimal Price);

public sealed record SurchargeInput(
    string Code, string Name, string? AppliesToActivityType, string Measure, string WeightBasis, string Scope,
    decimal? RangeFrom, decimal? RangeTo, string? MatchText, string AmountType, decimal Amount);

public sealed record BillableActivityRow(
    long Id, Guid OwnerId, Guid? WarehouseId, string ActivityType, DateTime ActivityDate, decimal Quantity,
    string? Unit, decimal? PieceCount, int? LineCount, int? ParcelCount, decimal? WeightKg, decimal? VolumetricWeightKg,
    decimal? LongestSideCm, decimal? CodAmount, string? Province, decimal? PassThroughCost,
    string SourceType, string? SourceNumber, bool IsManual, string? Note);

// A priced line before it is stored. BillableActivityId null = not tied to one activity (minimum, flat fee, manual).
public sealed record ChargeLineDraft(
    long? BillableActivityId, string ChargeType, Guid? RateCardLineId, Guid? RateCardTierId, Guid? SurchargeRuleId,
    string Description, decimal Quantity, decimal UnitPrice, decimal Amount);

public sealed record BillingCollectResult(int Added, int Updated, int Dropped);

public sealed record BillingRunRow(
    Guid Id, string RunNumber, Guid OwnerId, DateTime PeriodFrom, DateTime PeriodTo, string Status,
    DateTime? CalculatedAt, DateTime? ConfirmedAt, int Version, decimal Total, int ActivityCount,
    Guid? InvoiceId, string? InvoiceNumber, string? InvoiceStatus);

public sealed record BillingTypeTotal(string ActivityType, int Activities, decimal Quantity, int Unpriced, decimal Amount);

public sealed record ChargeLineRow(
    long Id, long? BillableActivityId, string ChargeType, string? ActivityType, DateTime? ActivityDate,
    string? SourceNumber, string Description, decimal Quantity, decimal UnitPrice, decimal Amount, string? SurchargeName);

public sealed record BillingRunDetail(
    BillingRunRow Run, IReadOnlyList<BillingTypeTotal> Types, IReadOnlyList<ChargeLineRow> Charges, int ChargeCount);

public sealed record UnbilledSummaryRow(string ActivityType, int Activities, decimal Quantity, DateTime FirstDate, DateTime LastDate);

public sealed record InvoiceLineDraft(string? ActivityType, string Description, decimal? Quantity, decimal? UnitPrice,
    decimal Amount, IReadOnlyList<long> ChargeLineIds);

public sealed record InvoiceInput(DateTime InvoiceDate, DateTime? DueDate, decimal VatRate, decimal WhtRate);

public sealed record InvoiceRow(
    Guid Id, string InvoiceNumber, Guid OwnerId, Guid BillingRunId, DateTime InvoiceDate, DateTime? DueDate,
    decimal SubTotal, decimal VatRate, decimal VatAmount, decimal WhtRate, decimal WhtAmount, decimal GrandTotal,
    decimal NetPayable, string Status, string RunNumber, DateTime PeriodFrom, DateTime PeriodTo,
    string OwnerCode, string OwnerName, string? OwnerLegalName, string? OwnerTaxId, string? OwnerAddress, string? IssuerJson = null);

// Our own company (the 3PL running this tenant), printed on billing invoices. One row per tenant.
public sealed record IssuerProfileRow(string LegalName, string? TaxId, string? BranchCode, string? Address, string? Phone,
    string? Email, string? BankDetails, int Version);

public sealed record InvoiceLineRow(int LineNumber, string? ActivityType, string Description, decimal? Quantity,
    decimal? UnitPrice, decimal Amount);

public sealed record InvoiceDetail(InvoiceRow Invoice, IReadOnlyList<InvoiceLineRow> Lines);

// Credit note to the owner against an issued service invoice (amount before VAT; VAT and withholding follow the invoice's rates).
public sealed record BillingCreditNoteRow(
    Guid Id, string CreditNoteNumber, Guid InvoiceId, string InvoiceNumber, DateTime? IssueDate, int? InvoiceLineNumber,
    string Reason, decimal Amount, decimal VatAmount, decimal WhtAmount, string Status, string? VoidReason, DateTime CreatedAt)
{
    public decimal GrandTotal => Amount + VatAmount;
    public decimal NetPayable => Amount + VatAmount - WhtAmount;
}

public sealed record NewBillingCreditNote(DateTime IssueDate, int? InvoiceLineNumber, string Reason, decimal Amount, decimal VatAmount,
    decimal WhtAmount);
