namespace WMS.Common.Inventory;

// Lot attributes captured at receive, driven by the product's lot attribute template
// (master.LotAttributeTemplates via master.InventoryPolicies). Attr01..10 are the
// tenant-defined "lottable" fields (label/type set per template).
public sealed record LotAttributeValues(
    DateOnly? ExpiryDate = null,
    DateOnly? ManufactureDate = null,
    string? SupplierLotNumber = null,
    string? Attr01 = null, string? Attr02 = null, string? Attr03 = null, string? Attr04 = null,
    string? Attr05 = null, string? Attr06 = null, string? Attr07 = null, string? Attr08 = null,
    string? Attr09 = null, string? Attr10 = null)
{
    public static readonly LotAttributeValues Empty = new();

    // Value by FieldKey (same keys as master.LotAttributeFields.FieldKey).
    public string? Get(string fieldKey) => fieldKey switch
    {
        "ExpiryDate" => ExpiryDate?.ToString("yyyy-MM-dd"),
        "ManufactureDate" => ManufactureDate?.ToString("yyyy-MM-dd"),
        "SupplierLotNumber" => SupplierLotNumber,
        "Attr01" => Attr01, "Attr02" => Attr02, "Attr03" => Attr03, "Attr04" => Attr04,
        "Attr05" => Attr05, "Attr06" => Attr06, "Attr07" => Attr07, "Attr08" => Attr08,
        "Attr09" => Attr09, "Attr10" => Attr10,
        _ => null,
    };
}

public static class LotStatuses
{
    public const string Active = "Active";
    public const string Quarantine = "Quarantine";
    public const string Hold = "Hold";
    public const string Expired = "Expired";
    public static readonly string[] All = { Active, Quarantine, Hold, Expired };
}
