using WMS.Domain.Entities.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms;

// Allowed oms.ChannelOrders status moves. The repository enforces the
// from-status atomically (UPDATE … WHERE Status = @from AND Version = @v);
// this table decides which moves a caller may ask for at all.
public static class ChannelOrderStateMachine
{
    private static readonly IReadOnlyDictionary<string, string[]> Next = new Dictionary<string, string[]>
    {
        [S.Received] = new[] { S.OnHold, S.Routed, S.CancelRequested, S.Cancelled },
        [S.OnHold] = new[] { S.Received, S.Routed, S.Cancelled },
        [S.Routed] = new[] { S.InFulfillment, S.OnHold, S.CancelRequested },
        [S.InFulfillment] = new[] { S.PartiallyShipped, S.Shipped, S.CancelRequested },
        [S.PartiallyShipped] = new[] { S.Shipped },
        [S.Shipped] = new[] { S.Delivered, S.ReturnRequested },
        [S.Delivered] = new[] { S.ReturnRequested },
        [S.CancelRequested] = new[] { S.Cancelled, S.Routed, S.InFulfillment },
        [S.ReturnRequested] = new[] { S.Returned, S.Shipped, S.Delivered },   // back when the return is cancelled
        [S.Cancelled] = Array.Empty<string>(),
        [S.Returned] = Array.Empty<string>(),
    };

    public static bool CanMove(string from, string to) =>
        Next.TryGetValue(from, out var allowed) && allowed.Contains(to, StringComparer.Ordinal);

    public static IReadOnlyList<string> AllowedFrom(string from) =>
        Next.TryGetValue(from, out var allowed) ? allowed : Array.Empty<string>();

    public static bool IsTerminal(string status) => status is S.Cancelled or S.Returned;

    // Before the order reaches the warehouse the OMS can cancel it outright;
    // after that it has to ask (CancelRequested) and the warehouse confirms.
    public static bool CanCancelDirectly(string status) => status is S.Received or S.OnHold;

    // Header fields (recipient, address, notes) stay editable until routed.
    public static bool IsEditable(string status) => status is S.Received or S.OnHold;

    public static void EnsureMove(string from, string to)
    {
        if (!CanMove(from, to))
            throw new InvalidOperationException($"Order cannot move from {from} to {to}.");
    }

    // Status tabs on the order list → the statuses each tab covers.
    public static readonly IReadOnlyDictionary<string, string[]> Tabs = new Dictionary<string, string[]>
    {
        ["new"] = new[] { S.Received },
        ["hold"] = new[] { S.OnHold },
        ["wip"] = new[] { S.Routed, S.InFulfillment, S.PartiallyShipped },
        ["ship"] = new[] { S.Shipped, S.Delivered },
        ["cancel"] = new[] { S.CancelRequested, S.Cancelled },
        ["ret"] = new[] { S.ReturnRequested, S.Returned },
    };
}
