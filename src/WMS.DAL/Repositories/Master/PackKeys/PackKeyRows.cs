namespace WMS.DAL.Repositories.Master.PackKeys;

// Pack Key read/write shapes (migration 040). Classes, not positional records, so Dapper
// binds by column name and new columns do not break materialisation.

public sealed class PackKeyListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string? OwnerName { get; set; }
    public string BaseUomCode { get; set; } = "";
    public string Status { get; set; } = "Active";
    public int LevelCount { get; set; }
    // "EA 1 · BOX 12 · CTN 144" — one line for the list.
    public string? LevelSummary { get; set; }
    public int SkuCount { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed record PackKeyFilter(
    string? Search = null,
    Guid? OwnerId = null,
    bool SharedOnly = false,
    string? Status = null,
    int Page = 1,
    int PageSize = 50);

public sealed class PackKeyHeader
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public Guid BaseUomId { get; set; }
    public string Status { get; set; } = "Active";
    public string? Notes { get; set; }
    public int SkuCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class PackKeyLevelRow
{
    public Guid Id { get; set; }
    public byte LevelNo { get; set; }
    public string LevelType { get; set; } = "Piece";
    public Guid UomId { get; set; }
    public string? UomCode { get; set; }
    public decimal QtyPerBase { get; set; }
    public string? Label { get; set; }
    public decimal? LengthCm { get; set; }
    public decimal? WidthCm { get; set; }
    public decimal? HeightCm { get; set; }
    public decimal? WeightKg { get; set; }
    public short? Ti { get; set; }
    public short? Hi { get; set; }
    public bool UseReceive { get; set; } = true;
    public bool UsePick { get; set; } = true;
    public bool UsePack { get; set; } = true;
    public bool IsActive { get; set; } = true;
}

public sealed record PackKeyDetail(PackKeyHeader Header, IReadOnlyList<PackKeyLevelRow> Levels);

public sealed record PackKeySave(
    Guid? Id,
    string Code,
    string Name,
    Guid? OwnerId,
    string Status,
    string? Notes,
    IReadOnlyList<PackKeyLevelRow> Levels);

// One unit a product can be keyed in: base first. Feeds every unit picker (OMS grid,
// transfer, receive, PO).
public sealed class ProductUnitRow
{
    public Guid ProductId { get; set; }
    public Guid UomId { get; set; }
    public string UomCode { get; set; } = "";
    public string? Label { get; set; }
    public decimal QtyPerBase { get; set; }
    public bool IsBase { get; set; }
    public bool UseReceive { get; set; }
    public bool UsePick { get; set; }
}

public sealed class ProductBarcodeRow
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string Barcode { get; set; } = "";
    public string BarcodeType { get; set; } = "EAN-13";
    public bool IsPrimary { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Note { get; set; }
}

public sealed record PackKeyPickItem(Guid Id, string Code, string Name, Guid? OwnerId, Guid BaseUomId, string? LevelSummary);
