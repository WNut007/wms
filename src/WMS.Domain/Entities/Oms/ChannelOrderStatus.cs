namespace WMS.Domain.Entities.Oms;

// Values of CK_ChannelOrders_Status. Literals rather than an enum: the
// table's CHECK is the source of truth and repositories pass them straight
// through (same convention as SalesOrder.Status).
public static class ChannelOrderStatus
{
    public const string Received = "Received";
    public const string OnHold = "OnHold";
    public const string Routed = "Routed";
    public const string InFulfillment = "InFulfillment";
    public const string PartiallyShipped = "PartiallyShipped";
    public const string Shipped = "Shipped";
    public const string Delivered = "Delivered";
    public const string CancelRequested = "CancelRequested";
    public const string Cancelled = "Cancelled";
    public const string ReturnRequested = "ReturnRequested";
    public const string Returned = "Returned";

    public static readonly IReadOnlyList<string> All = new[]
    {
        Received, OnHold, Routed, InFulfillment, PartiallyShipped, Shipped,
        Delivered, CancelRequested, Cancelled, ReturnRequested, Returned,
    };
}
