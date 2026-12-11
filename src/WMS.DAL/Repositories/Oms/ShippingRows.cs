namespace WMS.DAL.Repositories.Oms;

// Carriers for off-platform orders + COD (shipping.* tables).

public sealed class CarrierRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class CarrierAccountRow
{
    public Guid Id { get; set; }
    public Guid CarrierId { get; set; }
    public string CarrierCode { get; set; } = "";
    public string CarrierName { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public string? OwnerName { get; set; }
    public string AccountCode { get; set; } = "";
    public string AccountName { get; set; } = "";
    public bool HasCredentials { get; set; }
    public bool CodEnabled { get; set; }
    public string CodRemitTo { get; set; } = "None";
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    public int Version { get; set; }
}

public sealed record CarrierAccountSave(
    Guid? Id, Guid CarrierId, Guid? OwnerId, string AccountCode, string AccountName,
    bool CodEnabled, string CodRemitTo, bool IsDefault, bool IsActive,
    byte[]? CredentialsEncrypted, bool ClearCredentials);

public sealed class CarrierRuleRow
{
    public Guid Id { get; set; }
    public Guid? OwnerId { get; set; }
    public int Priority { get; set; }
    public string? Province { get; set; }
    public string? PostalCodeFrom { get; set; }
    public string? PostalCodeTo { get; set; }
    public decimal? WeightFromKg { get; set; }
    public decimal? WeightToKg { get; set; }
    public bool? IsCod { get; set; }
    public string Strategy { get; set; } = "FixedCarrier";
    public Guid? CarrierAccountId { get; set; }
    public string? AccountName { get; set; }
    public bool IsActive { get; set; }
}

public sealed record CarrierRuleSave(
    Guid? Id, Guid? OwnerId, int Priority, string? Province, string? PostalCodeFrom, string? PostalCodeTo,
    decimal? WeightFromKg, decimal? WeightToKg, bool? IsCod, Guid CarrierAccountId, bool IsActive);

// What booking a carrier for one fulfilment order needs.
public sealed class CarrierLabelContext
{
    public Guid FulfillmentOrderId { get; set; }
    public string FulfillmentNumber { get; set; } = "";
    public string FulfillmentStatus { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid ChannelOrderId { get; set; }
    public string ExternalOrderNumber { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public string? WarehouseAddress { get; set; }
    public decimal CodAmount { get; set; }
    public string RecipientName { get; set; } = "";
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string? PostalCode { get; set; }
    public decimal? WeightKg { get; set; }
    public int ItemCount { get; set; }
    public Guid? ParcelId { get; set; }
    public string? TrackingNumber { get; set; }
    public Guid? CarrierAccountId { get; set; }
}

public sealed class CarrierAccountSecret
{
    public Guid Id { get; set; }
    public string CarrierCode { get; set; } = "";
    public string CarrierName { get; set; } = "";
    public Guid CarrierId { get; set; }
    public byte[]? CredentialsEncrypted { get; set; }
    public string CodRemitTo { get; set; } = "None";
}

public sealed record CarrierParcelCreate(
    Guid FulfillmentOrderId, Guid CarrierAccountId, Guid CarrierId, string CarrierName,
    decimal CodAmount, string? CodRemitTo, decimal? WeightKg);

// Carrier parcels whose tracking the carrier API can be asked for.
public sealed class CarrierParcelToTrack
{
    public Guid Id { get; set; }
    public string TrackingNumber { get; set; } = "";
    public Guid CarrierAccountId { get; set; }
}

public sealed class CodRow
{
    public Guid Id { get; set; }
    public Guid ParcelId { get; set; }
    public string ParcelNumber { get; set; } = "";
    public string? TrackingNumber { get; set; }
    public string? CarrierName { get; set; }
    public string ParcelStatus { get; set; } = "";
    public Guid ChannelOrderId { get; set; }
    public string OrderNumber { get; set; } = "";
    public string RecipientName { get; set; } = "";
    public string RemitTo { get; set; } = "";
    public decimal AmountDue { get; set; }
    public decimal? AmountCollected { get; set; }
    public string Status { get; set; } = "";
    public DateTime? CollectedAt { get; set; }
    public DateTime? HandedOverAt { get; set; }
    public string? RemittanceRef { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed record CodFilter(Guid OwnerId, string? Status, string? Search, int Top = 300);

public sealed class CodSummary
{
    public int Pending { get; set; }
    public decimal PendingAmount { get; set; }
    public int Collected { get; set; }
    public decimal CollectedAmount { get; set; }
    public int Remitted { get; set; }
    public decimal RemittedAmount { get; set; }
    public int NotCollected { get; set; }
    public int Disputed { get; set; }
}

public sealed record RemittanceLineInput(string TrackingNumber, decimal Amount);

public sealed class RemittanceLineResult
{
    public string TrackingNumber { get; set; } = "";
    public decimal Amount { get; set; }
    public string MatchStatus { get; set; } = "";
    public decimal? AmountDue { get; set; }
    public string? OrderNumber { get; set; }
}

public sealed class RemittanceRow
{
    public Guid Id { get; set; }
    public string AccountName { get; set; } = "";
    public string RemittanceRef { get; set; } = "";
    public DateTime RemittedAt { get; set; }
    public decimal TotalAmount { get; set; }
    public string Status { get; set; } = "";
    public int Lines { get; set; }
    public int Matched { get; set; }
    public DateTime CreatedAt { get; set; }
}

// ---------------- Owner COD payouts ----------------

// COD the 3PL has received from carriers (account CodRemitTo = Operator, status Remitted) not yet on a payout.
public sealed class CodPayoutCandidate
{
    public int Items { get; set; }
    public decimal Amount { get; set; }
    public DateTime? FirstRemittedAt { get; set; }
    public DateTime? LastRemittedAt { get; set; }
    public int Disputed { get; set; }
}

public sealed class CodPayoutRow
{
    public Guid Id { get; set; }
    public string PayoutNumber { get; set; } = "";
    public Guid OwnerId { get; set; }
    public DateTime PeriodFrom { get; set; }
    public DateTime PeriodTo { get; set; }
    public int ItemCount { get; set; }
    public decimal GrossCod { get; set; }
    public decimal Deductions { get; set; }
    public string? DeductionNote { get; set; }
    public decimal NetAmount { get; set; }
    public string Status { get; set; } = "";
    public string? Notes { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public string? PaymentRef { get; set; }
    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedByName { get; set; }
}

public sealed class CodPayoutLine
{
    public Guid Id { get; set; }
    public string OrderNumber { get; set; } = "";
    public string RecipientName { get; set; } = "";
    public string? TrackingNumber { get; set; }
    public string? CarrierName { get; set; }
    public string? RemittanceRef { get; set; }
    public DateTime? RemittedAt { get; set; }
    public decimal Amount { get; set; }
}

public sealed record NewCodPayout(DateTime UpTo, decimal Deductions, string? DeductionNote, string? Notes);
