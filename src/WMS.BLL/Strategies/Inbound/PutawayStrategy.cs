using System.Text.Json.Serialization;
using WMS.BLL.Strategies.Outbound;
using WMS.DAL.Repositories.Inventory.Putaway;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.BLL.Strategies.Inbound;

// Settings of a Putaway Strategy (outbound.Strategies.SettingsJson, Kind = put).
public sealed class PutStrategySettings
{
    public List<string> Steps { get; set; } = new() { "same", "empty", "mixed" };  // bin kinds in the order tried
    public string Pickface { get; set; } = "last";      // last | first | never
    public string Tie { get; set; } = "rank";           // rank | sequence | code
    public bool PickZone { get; set; }                   // also suggest bins in Picking zones
    public bool Reason { get; set; } = true;             // a bin other than the suggestion needs a reason (desk)
    public int LateHours { get; set; } = 4;              // "late" card / red age after N hours in the receiving zone
    public int Alts { get; set; } = 2;                   // alternatives shown next to the best bin

    [JsonIgnore] public PutRule Rule => new(Steps ?? new(), Pickface is "first" or "never" ? Pickface : "last",
        Tie is "sequence" or "code" ? Tie : "rank", PickZone);
    [JsonIgnore] public int LateMins => Math.Clamp(LateHours, 1, 168) * 60;
    [JsonIgnore] public int Take => Math.Clamp(Alts, 0, 5) + 1;
}

// Putaway strategy per stock row: most specific assignment in the warehouse (product > category > Storer > whole warehouse),
// else the built-in rule (same as PUT-STD). One instance per request: bindings + product categories read once.
public sealed class PutawayStrategyResolver
{
    public static readonly ResolvedStrategy<PutStrategySettings> BuiltIn = new(null, "", "ค่าตั้งต้นระบบ", new PutStrategySettings());
    private readonly IReadOnlyList<StrategyBinding> _bindings;
    private readonly IReadOnlyDictionary<Guid, Guid?> _cats;
    private readonly Dictionary<(Guid, Guid), ResolvedStrategy<PutStrategySettings>> _memo = new();

    private PutawayStrategyResolver(IReadOnlyList<StrategyBinding> b, IReadOnlyDictionary<Guid, Guid?> c) { _bindings = b; _cats = c; }

    public static async Task<PutawayStrategyResolver> LoadAsync(IStrategyRepository repo, Guid warehouseId, IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        var b = await repo.GetBindingsAsync("put", warehouseId, ct);
        var c = b.Any(x => x.CategoryId is not null) && productIds.Count > 0
            ? await repo.GetProductCategoriesAsync(productIds, ct) : new Dictionary<Guid, Guid?>();
        return new PutawayStrategyResolver(b, c);
    }

    public ResolvedStrategy<PutStrategySettings> For(Guid ownerId, Guid productId)
    {
        if (_memo.TryGetValue((ownerId, productId), out var r)) return r;
        var best = StrategyMatcher.Best(_bindings, ownerId, null, productId, _cats.GetValueOrDefault(productId));
        r = StrategyMatcher.ToResolved<PutStrategySettings>(best) ?? BuiltIn;
        return _memo[(ownerId, productId)] = r;
    }

    // Movement-note tail so the strategy pane can list the putaways that used it.
    public static string Tag(ResolvedStrategy<PutStrategySettings> s) => s.Id is null ? "" : " · กลยุทธ์ " + s.Code;
}
