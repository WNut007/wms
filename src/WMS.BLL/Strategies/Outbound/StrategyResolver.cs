using System.Text.Json;
using WMS.DAL.Repositories.Outbound.Docs;

namespace WMS.BLL.Strategies.Outbound;

// Settings of an Allocation Strategy (outbound.Strategies.SettingsJson, Kind = alloc).
public sealed class AllocStrategySettings
{
    public string Rotation { get; set; } = "fifo";      // fifo | fefo | lifo -> IAllocationStrategy name
    public int ShelfDays { get; set; }                    // min remaining shelf life
    public bool LotMix { get; set; } = true;
    public string Loc { get; set; } = "pickface";        // saved; not applied yet
    public string Uom { get; set; } = "match";           // saved; not applied yet
    public bool KeepPallet { get; set; } = true;         // saved; not applied yet
    public string Order { get; set; } = "fifo";          // order of SOs when stock is short (rounds)
    public string Short { get; set; } = "config";       // config | full | partial
    public bool Backorder { get; set; } = true;
}

// Settings of a Picking Strategy (Kind = pick).
public sealed class PickStrategySettings
{
    public string Method { get; set; } = "batch";        // batch | single | zone | auto
    public int SmallMax { get; set; } = 3;
    public int MaxOrders { get; set; } = 12;
    public int MaxQty { get; set; } = 60;
    public int MaxLines { get; set; } = 40;
    public bool ByCarrier { get; set; } = true;
    public bool NoCross { get; set; }
    public int Window { get; set; }                       // minutes; 0 = any ship-by
    public string Route { get; set; } = "sequence";      // sequence | snake | zone
    public string Tote { get; set; } = "one";            // one | multi | none
    public string Scan { get; set; } = "loc_sku";
    public string Short { get; set; } = "supervisor";    // supervisor | auto | pack
    public bool AltBin { get; set; } = true;
    public string Assign { get; set; } = "queue";
    public string Release { get; set; } = "manual";
    public string Print { get; set; } = "batch";         // batch | order
    public bool BreakOrder { get; set; }
}

public sealed record ResolvedStrategy<T>(Guid? Id, string Code, string Name, T Settings);

public static class StrategyJson
{
    public static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);
    public static T Read<T>(string? json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json)) return new T();
        try { return JsonSerializer.Deserialize<T>(json, Opts) ?? new T(); } catch (JsonException) { return new T(); }
    }
    public static string Write<T>(T v) => JsonSerializer.Serialize(v, Opts);
}

// Which strategy a piece of work uses: the one the person picked -> the most specific assignment in the
// warehouse (product > category > Storer + channel > Storer or channel > whole warehouse) -> built-in default.
public static class StrategyMatcher
{
    public static int Level(StrategyBinding b) =>
        b.ProductId is not null ? 5 : b.CategoryId is not null ? 4 :
        b.OwnerId is not null && b.ChannelId is not null ? 3 : b.OwnerId is not null || b.ChannelId is not null ? 2 : 1;

    public static StrategyBinding? Best(IEnumerable<StrategyBinding> bindings, Guid? ownerId, Guid? channelId, Guid? productId, Guid? categoryId) =>
        bindings
            .Where(b => b.IsActive
                && (b.OwnerId is null || b.OwnerId == ownerId)
                && (b.ChannelId is null || b.ChannelId == channelId)
                && (b.ProductId is null || b.ProductId == productId)
                && (b.CategoryId is null || b.CategoryId == categoryId))
            .OrderByDescending(Level)
            .ThenByDescending(b => b.OwnerId is not null)   // Storer beats channel at the same level
            .FirstOrDefault();

    public static ResolvedStrategy<T>? ToResolved<T>(StrategyBinding? b) where T : new() =>
        b is null ? null : new ResolvedStrategy<T>(b.StrategyId, b.Code, b.Name, StrategyJson.Read<T>(b.SettingsJson));
}
