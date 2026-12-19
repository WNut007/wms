using WMS.BLL.Services.Oms;

namespace WMS.Web.ViewModels.Oms;

// JSON body of POST /Oms/Orders/Create. The Owner never comes from the
// client: the controller stamps the Owner picked in the top bar.
public sealed class OmsCreateOrderInput
{
    public DateTime? OrderDate { get; set; }       // local (Bangkok) calendar date
    public DateTime? ShipBy { get; set; }
    public string? ReferenceNo { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? PostalCode { get; set; }
    public Guid? SubDistrictId { get; set; }
    public string? AddressLine { get; set; }
    public string? DeliveryMethod { get; set; }
    public string? PaymentMethod { get; set; }
    public decimal ShippingFee { get; set; }
    public decimal OrderDiscount { get; set; }
    public string? Note { get; set; }
    public List<Line> Lines { get; set; } = new();

    public sealed class Line
    {
        public Guid? ProductId { get; set; }
        public string? ProductCode { get; set; }
        public Guid? UomId { get; set; }
        public decimal Quantity { get; set; }
        public decimal? UnitPrice { get; set; }
        public decimal LineDiscount { get; set; }
    }

    public OffPlatformOrderRequest ToRequest(Guid ownerId, DateTime nowUtc)
    {
        var today = OmsText.Local(nowUtc).Date;
        DateTime ToUtc(DateTime localDate, TimeSpan at) => TimeZoneInfo.ConvertTimeToUtc(localDate.Date + at, OmsText.Bangkok);

        return new OffPlatformOrderRequest
        {
            OwnerId = ownerId,
            // Today keeps the real time of keying; a back-dated order gets noon.
            OrderedAt = OrderDate is null ? default : OrderDate.Value.Date == today ? nowUtc : ToUtc(OrderDate.Value, TimeSpan.FromHours(12)),
            ShipByDeadline = ShipBy is null ? null : ToUtc(ShipBy.Value, new TimeSpan(23, 59, 0)),
            ReferenceNo = ReferenceNo,
            RecipientName = RecipientName ?? "",
            RecipientPhone = RecipientPhone,
            PostalCode = PostalCode ?? "",
            SubDistrictId = SubDistrictId,
            AddressLine = AddressLine ?? "",
            DeliveryMethod = DeliveryMethod ?? "Carrier",
            PaymentMethod = PaymentMethod ?? "Prepaid",
            ShippingFee = ShippingFee,
            OrderDiscount = OrderDiscount,
            Note = Note,
            Lines = Lines.Select(l => new OffPlatformOrderLineRequest
            {
                ProductId = l.ProductId, ProductCode = l.ProductCode, UomId = l.UomId,
                Quantity = l.Quantity, UnitPrice = l.UnitPrice, LineDiscount = l.LineDiscount,
            }).ToList(),
        };
    }
}
