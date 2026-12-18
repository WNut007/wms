using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Master.PackKeys;

namespace WMS.DAL.Repositories.Master.Skus;

// SKU master page (list -> side pane). Classes so Dapper binds by column name.

public sealed class SkuListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public Guid OwnerId { get; set; }
    public string OwnerCode { get; set; } = "";
    public Guid PackKeyId { get; set; }
    public string PackKeyCode { get; set; } = "";
    public string BaseUomCode { get; set; } = "";
    public string TrackingMethod { get; set; } = "None";
    public int BarcodeCount { get; set; }
    public string Status { get; set; } = "Active";
    public string KitType { get; set; } = "None";
}

public sealed record SkuFilter(
    string? Search = null,         // code / name prefix-contains, or exact barcode
    Guid? OwnerId = null,
    Guid? PackKeyId = null,
    string? Status = null,
    int Page = 1,
    int PageSize = 50);

public sealed class SkuEdit
{
    public Guid? Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public Guid OwnerId { get; set; }
    public Guid CategoryId { get; set; }
    public string? Brand { get; set; }
    public decimal? SellPrice { get; set; }
    public decimal? CostPrice { get; set; }
    public string? VelocityClass { get; set; }
    public string Status { get; set; } = "Active";
    public string TrackingMethod { get; set; } = "None";
    public bool UseCatchWeight { get; set; }
    public int? ShelfLifeDays { get; set; }
    // Product-level row of master.InventoryPolicies (OwnerId NULL, ProductId = this SKU).
    public Guid? LotTemplateId { get; set; }
    public int? MinRemainingShelfLifeDays { get; set; }
    // Serial rule set on this SKU (NULL = follow the Storer / warehouse default). Saved via IInventoryPolicyRepository.SaveSerialAsync.
    public string? SerialInbound { get; set; }
    public string? SerialOutbound { get; set; }
    public string? SerialCheck { get; set; }
    public bool? SerialCheckLocation { get; set; }
    public bool? SerialCheckLot { get; set; }
    public string? SerialPerLevel { get; set; }
    public string? SerialPattern { get; set; }
    public byte? SerialMinLen { get; set; }
    public byte? SerialMaxLen { get; set; }
    public string? SerialLegacy { get; set; }
    // Read only: what the Storer / default gives when the SKU leaves a field blank.
    public SerialPolicy? SerialInherit { get; set; }
    // Base-unit qty on hand (for the "turn on Required with stock" question).
    public decimal StockQty { get; set; }
    public Guid PackKeyId { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
    public bool HasStock { get; set; }
    public List<ProductBarcodeRow> Barcodes { get; set; } = new();
    // Kit / BOM (tab ชุดสินค้า). KitType None | Virtual | Assembled; Bom = the active version.
    public string KitType { get; set; } = "None";
    public SkuBom? Bom { get; set; }
    public bool NewBomVersion { get; set; }                  // save: retire the active BOM and add the next version
    public List<BomVersionRow> BomVersions { get; set; } = new();
    public List<BomWhereUsedRow> WhereUsed { get; set; } = new();
    public List<BomUnit> BomUnits { get; set; } = new();      // Pack Key units of the parts (entry unit select)
    public decimal Available { get; set; }                   // this SKU: on hand - allocated, all warehouses
}

public sealed record SkuLookupItem(Guid Id, string Code, string Name);

public sealed record SkuLookups(
    IReadOnlyList<SkuLookupItem> Owners,
    IReadOnlyList<SkuLookupItem> Categories,
    IReadOnlyList<SkuLookupItem> LotTemplates);
