namespace WMS.Domain.Entities.Oms;

// oms.ChannelOrderHolds — why an order is OnHold. An order leaves OnHold only
// when every Open hold is Resolved or Dismissed.
public sealed class ChannelOrderHold : BaseEntity
{
    public Guid ChannelOrderId { get; set; }
    public Guid? ChannelOrderLineId { get; set; }
    public string ReasonCode { get; set; } = "ManualHold";
    public string? Detail { get; set; }
    public string Status { get; set; } = "Open";            // Open | Resolved | Dismissed
    public string? ResolutionAction { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public Guid? ResolvedBy { get; set; }
}
