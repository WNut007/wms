namespace WMS.DAL.Repositories.Master.Skus;

// BOM tab of the SKU pane (kit products). Classes so Dapper binds by column name.

public static class KitTypes
{
    public const string None = "None", Virtual = "Virtual", Assembled = "Assembled";
    public static readonly string[] All = { None, Virtual, Assembled };
}

public sealed class SkuBom
{
    public Guid? Id { get; set; }                 // active BOM version (null = none yet)
    public int VersionNo { get; set; }
    public string Status { get; set; } = "Active";
    public DateTime? EffectiveFrom { get; set; }
    // Virtual kit
    public bool AllowPartialKit { get; set; }
    public string InboundMode { get; set; } = "Partial";   // Partial | WholeKit
    public string PriceSplit { get; set; } = "ByCost";     // ByCost | ByPrice | Equal | Manual
    public bool SameLotPerComponent { get; set; }
    // Assembled kit
    public string OutputLotRule { get; set; } = "NewLot";  // NewLot | MainComponent | Manual
    public string ExpiryRule { get; set; } = "MinComponent"; // MinComponent | ShelfLife | Manual
    public string OnShortage { get; set; } = "None";       // None | AutoWorkOrder | ShipComponents
    public string? Notes { get; set; }
    public List<SkuBomLine> Lines { get; set; } = new();
}

public sealed class SkuBomLine
{
    public Guid? Id { get; set; }
    public int LineNumber { get; set; }
    public Guid ComponentProductId { get; set; }
    public decimal QtyBase { get; set; }
    public Guid? EntryUomId { get; set; }
    public decimal? EntryQty { get; set; }
    public bool IsGift { get; set; }
    public bool IsPackaging { get; set; }
    public decimal ScrapPct { get; set; }
    public decimal? PricePct { get; set; }
    public string? Notes { get; set; }
    // read side (display only, ignored on save)
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? PackKeyCode { get; set; }
    public Guid BaseUomId { get; set; }
    public string? BaseUomCode { get; set; }
    public string? TrackingMethod { get; set; }
    public string? KitType { get; set; }
    public decimal? CostPrice { get; set; }
    public decimal? SellPrice { get; set; }
    public decimal Available { get; set; }        // on hand - allocated, all warehouses, base unit
    public List<SkuBomSubstitute> Substitutes { get; set; } = new();
}

public sealed class SkuBomSubstitute
{
    public Guid? BomLineId { get; set; }
    public Guid SubstituteProductId { get; set; }
    public byte Priority { get; set; }
    public decimal QtyBase { get; set; }
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? BaseUomCode { get; set; }
    public decimal Available { get; set; }
}

public sealed class BomVersionRow
{
    public Guid Id { get; set; }
    public int VersionNo { get; set; }
    public string Status { get; set; } = "";
    public DateTime? EffectiveFrom { get; set; }
    public DateTime CreatedAt { get; set; }
    public int LineCount { get; set; }
}

// "ใช้เป็นชิ้นส่วนในชุด": kits whose active BOM uses this SKU.
public sealed class BomWhereUsedRow
{
    public Guid KitProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string KitType { get; set; } = "";
    public int VersionNo { get; set; }
    public decimal QtyBase { get; set; }
    public bool IsGift { get; set; }
}

// Component search for the BOM entry row (Storer's active SKUs, not the kit itself).
public sealed class BomComponentHit
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PackKeyCode { get; set; }
    public Guid BaseUomId { get; set; }
    public string BaseUomCode { get; set; } = "";
    public string? MatchedBarcode { get; set; }
    public string? Barcode { get; set; }
    public string TrackingMethod { get; set; } = "None";
    public string KitType { get; set; } = "None";
    public decimal? CostPrice { get; set; }
    public decimal? SellPrice { get; set; }
    public decimal Available { get; set; }
}

public sealed record BomUnit(Guid ProductId, Guid UomId, string Code, decimal QtyPerBase, byte LevelNo, string LevelType, bool UseReceive, bool UsePick);
