namespace WMS.Domain.Entities.Oms;

// oms.Shops — one sales channel account of one Owner. Off-platform intake
// (manual entry, Excel import) uses one shop per Owner on the MANUAL / IMPORT
// channels, created on first use. Only the columns the OMS slice reads are mapped.
public sealed class Shop : BaseEntity
{
    public Guid OwnerId { get; set; }
    public Guid ChannelId { get; set; }
    public string ChannelCode { get; set; } = "";
    public string ShopCode { get; set; } = "";
    public string ShopName { get; set; } = "";
    public string? ExternalShopId { get; set; }
    public string Status { get; set; } = "PendingAuth";

    // Placeholder customer used as the sales-order header customer (Part C3a).
    public Guid? DefaultCustomerId { get; set; }
}
