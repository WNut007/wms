using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.BLL.Strategies.Outbound;

// One planned pick job: the orders it takes, how they are picked, and the strategy it was built with.
public sealed record WavePlan(string Method, ResolvedStrategy<PickStrategySettings> Strategy, IReadOnlyList<WaveCandidate> Orders,
    string? Carrier, string? Zone)
{
    public decimal Qty => Orders.Sum(o => o.Qty);
    public int Lines => Orders.Sum(o => o.Lines);
}

// Groups allocated orders into pick jobs following a Picking Strategy. Pure: same input, same output.
//   single  - one order per job
//   batch   - fill a job up to max orders / pieces / pick points, split by carrier (and by zone set when
//             "no cross zone"), and only orders whose ship-by is within the time window of the job's first
//   zone    - like batch, always split by zone set
//   auto    - orders of at most SmallMax pieces go to batch jobs, the rest one per job
public static class WaveBuilder
{
    public static IReadOnlyList<WavePlan> Build(IEnumerable<WaveCandidate> orders, ResolvedStrategy<PickStrategySettings> st, string? methodOverride = null)
    {
        var s = st.Settings;
        var method = string.IsNullOrEmpty(methodOverride) ? s.Method : methodOverride;
        var list = orders.OrderBy(o => o.ShipBy ?? DateTime.MaxValue).ThenBy(o => o.SoNumber, StringComparer.Ordinal).ToList();
        if (method == "single")
            return list.Select(o => new WavePlan("single", st, new[] { o }, o.Carrier, null)).ToList();
        if (method == "auto")
        {
            var small = list.Where(o => o.Qty <= Math.Max(1, s.SmallMax)).ToList();
            var big = list.Except(small).Select(o => new WavePlan("single", st, new[] { o }, o.Carrier, null));
            return Group(small, s, "batch", st).Concat(big).ToList();
        }
        return Group(list, s, method == "zone" ? "zone" : "batch", st);
    }

    private static List<WavePlan> Group(List<WaveCandidate> list, PickStrategySettings s, string method, ResolvedStrategy<PickStrategySettings> st)
    {
        var byZone = method == "zone" || s.NoCross;
        var maxOrders = Math.Max(1, s.MaxOrders);
        var plans = new List<WavePlan>();
        foreach (var part in list.GroupBy(o => (Carrier: s.ByCarrier ? o.Carrier ?? "" : "", Zone: byZone ? o.Zones ?? "" : "")))
        {
            // First fit in ship-by order: each order goes into the first job of this carrier / zone set that still
            // has room (orders, pieces, pick points, ship-by window), else starts a new job. A big order no
            // longer cuts a run of small ones into many half-empty jobs.
            var jobs = new List<List<WaveCandidate>>();
            foreach (var o in part)
            {
                var job = jobs.FirstOrDefault(cur => cur.Count < maxOrders
                    && (s.MaxQty <= 0 || cur.Sum(x => x.Qty) + o.Qty <= s.MaxQty)
                    && (s.MaxLines <= 0 || cur.Sum(x => x.Lines) + o.Lines <= s.MaxLines)
                    && !(s.Window > 0 && cur[0].ShipBy is { } f && o.ShipBy is { } b && (b - f).TotalMinutes > s.Window));
                if (job is null) jobs.Add(job = new List<WaveCandidate>());
                job.Add(o);
            }
            foreach (var cur in jobs)
                plans.Add(new WavePlan(method, st, cur, s.ByCarrier ? NullIfEmpty(part.Key.Carrier) : Common(cur.Select(o => o.Carrier)),
                    byZone ? NullIfEmpty(part.Key.Zone) : Common(cur.Select(o => o.Zones))));
        }
        return plans;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
    private static string? Common(IEnumerable<string?> v) { var d = v.Distinct().ToList(); return d.Count == 1 ? d[0] : null; }

    // Walking order of a pick line: route "sequence" = PickSequence then bin code; "zone" = zone first;
    // "snake" = aisle by aisle, every second aisle walked back (S-shape). Aisle falls back to the code's first segment.
    public static IOrderedEnumerable<WaveLineRow> Route(IEnumerable<WaveLineRow> lines, string route)
    {
        var rows = lines.ToList();
        if (route == "snake")
        {
            var aisles = rows.Select(AisleOf).Distinct().OrderBy(a => a, StringComparer.Ordinal).ToList();
            return rows.OrderBy(l => aisles.IndexOf(AisleOf(l)))
                .ThenBy(l => aisles.IndexOf(AisleOf(l)) % 2 == 0 ? SeqKey(l) : -SeqKey(l))
                .ThenBy(l => aisles.IndexOf(AisleOf(l)) % 2 == 0 ? l.LocationCode : "", StringComparer.Ordinal)
                .ThenByDescending(l => aisles.IndexOf(AisleOf(l)) % 2 == 1 ? l.LocationCode : "", StringComparer.Ordinal)
                .ThenBy(l => l.ProductCode, StringComparer.Ordinal);
        }
        var q = route == "zone" ? rows.OrderBy(l => l.ZoneCode ?? "", StringComparer.Ordinal).ThenBy(SeqKey) : rows.OrderBy(SeqKey);
        return q.ThenBy(l => l.LocationCode, StringComparer.Ordinal).ThenBy(l => l.ProductCode, StringComparer.Ordinal);
    }

    private static long SeqKey(WaveLineRow l) => l.PickSequence ?? int.MaxValue;
    private static string AisleOf(WaveLineRow l) => !string.IsNullOrEmpty(l.Aisle) ? l.Aisle! : l.LocationCode.Split('-')[0];
}
