namespace WMS.Domain.Entities.Oms;

// oms.ChannelOrderLines. For off-platform orders every line points at a
// ChannelItem of the Owner's MANUAL / IMPORT shop (one per product + UOM) and
// the SkuMapping that resolves it to WMS stock, so platform and off-platform
// lines are read the same way downstream.
public sealed class ChannelOrderLine : BaseEntity
{
    public Guid ChannelOrderId { get; set; }
    public int LineNumber { get; set; }
    public Guid? ChannelItemId { get; set; }
    public Guid? SkuMappingId { get; set; }
    public string? SellerSku { get; set; }
    public string ItemName { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineDiscount { get; set; }
    public decimal LineTotal { get; set; }
    public string Status { get; set; } = "Active";
}
