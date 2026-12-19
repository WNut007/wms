namespace WMS.DAL.Repositories.Inventory.Putaway;

// The bin-choice rule of a Putaway Strategy, turned into SQL (whitelisted values only, never user text).
//   Steps     order of bin kinds tried: same (bin already holds this SKU), empty (empty bin), mixed (bin with other SKUs that
//             allows mixing). A kind left out is never suggested.
//   Pickface  last (avoid pick faces) | first | never.
//   Tie       rank (BinRank, then code) | sequence (walking order) | code.
//   PickZone  also allow bins in Picking zones (default: Storage zones only).
// Callers alias the per-bin counts as x.Same / x.Items / x.Lpns and the bin as l, its zone as z.
public sealed record PutRule(IReadOnlyList<string> Steps, string Pickface, string Tie, bool PickZone)
{
    public static readonly PutRule Default = new(new[] { "same", "empty", "mixed" }, "last", "rank", false);
    private static readonly string[] Kinds = { "same", "empty", "mixed" };

    public IReadOnlyList<string> CleanSteps => Steps.Where(Kinds.Contains).Distinct().DefaultIfEmpty("same").ToList();
    public string Key => string.Join(",", CleanSteps) + "|" + Pickface + "|" + Tie + "|" + PickZone;

    private static string Cond(string k) => k switch
    {
        "same" => "ISNULL(x.Same, 0) > 0",
        "empty" => "ISNULL(x.Items, 0) = 0",
        _ => "(ISNULL(x.Items, 0) > 0 AND ISNULL(x.Same, 0) = 0 AND l.AllowMultipleItems = 1)",
    };

    internal string Where =>
        "z.Type IN (" + (PickZone ? "'Storage','Picking'" : "'Storage'") + ")"
        + (Pickface == "never" ? " AND l.IsPickface = 0" : "")
        + " AND (" + string.Join(" OR ", CleanSteps.Select(Cond)) + ")";

    internal string OrderBy
    {
        get
        {
            var s = CleanSteps;
            var step = "CASE " + string.Join(" ", s.Select((k, i) => $"WHEN {Cond(k)} THEN {i}")) + $" ELSE {s.Count} END";
            var pf = Pickface == "first" ? "l.IsPickface DESC" : "l.IsPickface";
            var tie = Tie switch { "sequence" => "ISNULL(l.PickSequence, 2147483647), l.Code", "code" => "l.Code", _ => "ISNULL(l.BinRank, 999), l.Code" };
            return $"{step}, {pf}, {tie}";
        }
    }
}
