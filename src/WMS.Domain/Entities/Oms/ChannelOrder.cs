namespace WMS.Domain.Entities.Oms;

// oms.ChannelOrders — one order as the channel sent it (or as keyed / imported
// for off-platform orders). Maps the columns the OMS order slice reads and
// writes; platform-only columns stay on their defaults until the platform
// adapters land.
public sealed class ChannelOrder : BaseEntity
{
    public Guid OwnerId { get; set; }
    public Guid ShopId { get; set; }
    public Guid ChannelId { get; set; }
    public string ExternalOrderId { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public string IntakeSource { get; set; } = "Manual";   // Platform | Manual | Import | Api
    public string? IdempotencyKey { get; set; }
    public string Status { get; set; } = ChannelOrderStatus.Received;
    public DateTime OrderedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string PaymentMethod { get; set; } = "Prepaid";  // Prepaid | COD | Transfer
    public string PaymentStatus { get; set; } = "NotRequired";
    public decimal CodAmount { get; set; }
    public string Currency { get; set; } = "THB";
    public decimal ItemsSubtotal { get; set; }
    public decimal ShippingFeeBuyer { get; set; }
    public decimal SellerDiscount { get; set; }
    public decimal TotalAmount { get; set; }
    public string DeliveryMethod { get; set; } = "Carrier"; // PlatformLogistics | Carrier | SelfPickup
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? AddressLine { get; set; }
    public string? PostalCode { get; set; }
    public Guid? SubDistrictId { get; set; }
    public Guid? DistrictId { get; set; }
    public Guid? ProvinceId { get; set; }
    public string? SubDistrict { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string AddressQuality { get; set; } = "Raw";     // Structured | Parsed | Raw | Masked
    public string? BuyerNote { get; set; }
    public string? SellerNote { get; set; }
    public DateTime? CancelRequestedAt { get; set; }
    public string? CancelReason { get; set; }
    public string? CancelledBy { get; set; }
}
