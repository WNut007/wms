namespace WMS.Contracts.V1;

/// <summary>A product (SKU) as the warehouse knows it. SKU codes are unique across Storers.</summary>
public sealed record ProductDto(
    string Owner, string Sku, string Name, string? NameEn, string? Category, string? Brand,
    string PackKey, string BaseUom, string TrackingMethod, int? ShelfLifeDays, string Status,
    IReadOnlyList<BarcodeDto> Barcodes, IReadOnlyList<UnitDto> Units, DateTime UpdatedAt);

public sealed record BarcodeDto(string Code, string? Type, bool IsPrimary);

/// <summary>One Pack Key level: e.g. EA = 1, BOX = 12, CTN = 48 base units.</summary>
public sealed record UnitDto(string Level, string Uom, decimal QtyPerBase,
    decimal? LengthCm, decimal? WidthCm, decimal? HeightCm, decimal? WeightKg);

/// <summary>PUT /wms/v1/products body. <c>owner</c> may be left out when the client has one Storer.</summary>
public sealed class ProductUpsertRequest
{
    public string? Owner { get; set; }
    public List<ProductUpsert> Items { get; set; } = new();
}

/// <summary>
/// Create or update by <c>sku</c>. Fields left out (null) keep their current value on update;
/// <c>barcodes</c>, when sent, replaces the whole barcode list.
/// </summary>
public sealed class ProductUpsert
{
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public string? NameEn { get; set; }
    /// <summary>Product category code. Defaults to the tenant's first active category on create.</summary>
    public string? Category { get; set; }
    public string? Brand { get; set; }
    /// <summary>Pack Key code (unit levels). Required on create.</summary>
    public string? PackKey { get; set; }
    /// <summary>None | Lot | LotAndSerial</summary>
    public string? TrackingMethod { get; set; }
    public int? ShelfLifeDays { get; set; }
    /// <summary>Active | Draft | Inactive | Discontinued</summary>
    public string? Status { get; set; }
    public decimal? SellPrice { get; set; }
    public decimal? CostPrice { get; set; }
    public List<BarcodeDto>? Barcodes { get; set; }
}
