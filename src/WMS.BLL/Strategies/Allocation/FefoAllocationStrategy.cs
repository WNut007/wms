namespace WMS.BLL.Strategies.Allocation;

// Phase 1 — first-expired-first-out. Candidates with the earliest lot expiry go first;
// stock without a lot / without an expiry date goes last (it cannot expire), oldest
// received first within the same expiry (then FIFO by Stock.CreatedAt).
// Expired / short-dated lots never reach here: the repo filters them out with the
// policy's minimum remaining shelf life (master.InventoryPolicies).
public sealed class FefoAllocationStrategy : IAllocationStrategy
{
    public string Name => "FEFO";

    public bool NeedsLotDates => true;

    public AllocationDecision Allocate(AllocationContext context)
    {
        if (context.OutstandingQuantity <= 0m)
            return new AllocationDecision(Array.Empty<AllocationPick>(), 0m);

        var lots = context.Lots;
        var ordered = context.Candidates
            .Select(s =>
            {
                DateOnly? exp = null, rec = null;
                if (s.LotId is { } id && lots is not null && lots.TryGetValue(id, out var d))
                {
                    exp = d.ExpiryDate;
                    rec = d.ReceivedDate;
                }
                return (Stock: s, Expiry: exp, Received: rec);
            })
            .OrderBy(x => x.Expiry is null ? 1 : 0)
            .ThenBy(x => x.Expiry ?? DateOnly.MaxValue)
            .ThenBy(x => x.Received ?? DateOnly.MaxValue)
            .ThenBy(x => x.Stock.CreatedAt)
            .Select(x => x.Stock)
            .ToList();

        var picks = new List<AllocationPick>();
        var remaining = context.OutstandingQuantity;
        foreach (var stock in ordered)
        {
            if (remaining <= 0m) break;
            var available = stock.QuantityOnHand - stock.QuantityAllocated;
            if (available <= 0m) continue;
            var take = Math.Min(available, remaining);
            picks.Add(new AllocationPick(stock.Id, take));
            remaining -= take;
        }
        return new AllocationDecision(picks, remaining);
    }
}
