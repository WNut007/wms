using WMS.BLL.Services.Oms;
using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsSkuListQuery
{
    public string Tab { get; set; } = "Unmapped";   // Unmapped | Mapped | Ignored | all
    public Guid? Shop { get; set; }
    public string? Q { get; set; }
    public int Page { get; set; } = 1;

    public OmsSkuListQuery With(Action<OmsSkuListQuery> change)
    {
        var c = (OmsSkuListQuery)MemberwiseClone();
        change(c);
        return c;
    }

    public object Route() => new { tab = Tab, shop = Shop, q = Q, page = Page };
}

public sealed class OmsSkuListViewModel
{
    public LookupItem Owner { get; init; } = new(Guid.Empty, "", "");
    public OmsSkuListQuery Query { get; init; } = new();
    public SkuItemPage Page { get; init; } = new(Array.Empty<SkuItemRow>(), 0);
    public int PageSize { get; init; }
    public IReadOnlyDictionary<string, int> Counts { get; init; } = new Dictionary<string, int>();
    public IReadOnlyList<ShopOption> Shops { get; init; } = Array.Empty<ShopOption>();

    public static readonly (string Key, string Label)[] Tabs =
    {
        ("Unmapped", "รอจับคู่"),
        ("Mapped", "จับคู่แล้ว"),
        ("Ignored", "ไม่ต้องจับคู่"),
        ("all", "ทั้งหมด"),
    };

    // "PROD-1 × 2 PCS" / "ชุด 3 รายการ" / "—"
    public static string Summary(SkuItemRow r) => r.MappingType switch
    {
        "Bundle" => $"ชุด {r.ComponentCount} รายการ",
        "Single" => $"{r.ProductCode} × {r.QuantityPerUnit:0.####} {r.UomCode}",
        _ => "—",
    };

    public static (string Label, string Kind) Status(string status) => status switch
    {
        "Mapped" => ("จับคู่แล้ว", "ok"),
        "Ignored" => ("ไม่ต้องจับคู่", "mute"),
        "Suggested" => ("มีคำแนะนำ", "warn"),
        _ => ("รอจับคู่", "warn"),
    };

    public static string Match(string? method) => method switch
    {
        "AutoSku" => "อัตโนมัติจาก SKU",
        "Import" => "จากไฟล์",
        "Manual" => "จับคู่เอง",
        _ => "",
    };
}

// JSON body of POST /Oms/Skus/Save/{id}.
public sealed class OmsSkuMappingInput
{
    public int Version { get; set; }
    public string MappingType { get; set; } = "Single";
    public Guid? ProductId { get; set; }
    public Guid? UomId { get; set; }
    public decimal? QuantityPerUnit { get; set; }
    public List<Component> Components { get; set; } = new();

    public sealed class Component
    {
        public Guid ProductId { get; set; }
        public Guid UomId { get; set; }
        public decimal Quantity { get; set; }
        public bool IsGift { get; set; }
    }

    public SkuMappingInput ToInput() => new(
        MappingType, ProductId, UomId, QuantityPerUnit,
        Components.Select(c => new SkuComponentInput(c.ProductId, c.UomId, c.Quantity, c.IsGift)).ToList());
}
