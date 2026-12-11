namespace WMS.Domain.Entities.Oms;

// oms.ChannelOrderStatusHistory row (append-only, BIGINT identity).
public sealed class ChannelOrderStatusChange
{
    public long Id { get; set; }
    public Guid ChannelOrderId { get; set; }
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = "";
    public string Source { get; set; } = "User";            // Platform | System | User
    public string? Note { get; set; }
    public DateTime ChangedAt { get; set; }
    public Guid? ChangedBy { get; set; }
    public string? ChangedByName { get; set; }
}
