using WMS.Common.Multitenancy;

namespace WMS.BLL.Services.Files;

// One entry per kind of file the system keeps. FileClass drives the folder, the default
// retention, the licence gate and whether the file holds personal data (PDPA). Defaults
// here mirror the seed rows of documents.RetentionPolicies (migration 20261216_070);
// the table wins at run time, these are the fallback + the legal minimums.
public sealed record FileClassInfo(
    string Name,
    string LabelTh,
    ProductModule Module,
    int? ColdAfterDays,
    int? DeleteAfterDays,
    int? MinKeepDays,          // legal minimum: owners can't set DeleteAfterDays below this
    bool HasPersonalData);

public static class FileClasses
{
    public const string PackVideo = "PackVideo";
    public const string PackPhoto = "PackPhoto";
    public const string ReceivingPhoto = "ReceivingPhoto";
    public const string ReturnPhoto = "ReturnPhoto";
    public const string PaymentSlip = "PaymentSlip";
    public const string ShippingLabel = "ShippingLabel";
    public const string CartonDoc = "CartonDoc";
    public const string Signature = "Signature";
    public const string AccountingDoc = "AccountingDoc";
    public const string ProductImage = "ProductImage";
    public const string Attachment = "Attachment";
    public const string ApiPayload = "ApiPayload";
    public const string Export = "Export";

    // ProductModule.Both here means "either module" for the licence gate (see IsLicensed).
    public static readonly IReadOnlyList<FileClassInfo> All = new FileClassInfo[]
    {
        new(PackVideo,      "วิดีโอแพ็กสินค้า",          ProductModule.Wms,  14,  180,  null, true),
        new(PackPhoto,      "รูปยืนยันการแพ็ก",          ProductModule.Wms,  90,  730,  null, false),
        new(ReceivingPhoto, "รูปรับสินค้า / QC",          ProductModule.Wms,  90,  730,  null, false),
        new(ReturnPhoto,    "รูปตรวจสินค้าคืน",          ProductModule.Both, 90,  730,  null, false),
        new(PaymentSlip,    "สลิปโอนเงิน",               ProductModule.Oms,  30,  365,  null, true),
        new(ShippingLabel,  "ใบปะหน้าพัสดุ",             ProductModule.Both, 30,  180,  null, true),
        new(CartonDoc,      "Carton manifest / case mark", ProductModule.Wms, 30, 365,  null, false),
        new(Signature,      "ลายเซ็นใบส่งมอบ",           ProductModule.Wms,  365, 1825, null, true),
        new(AccountingDoc,  "เอกสารบัญชี / ภาษี",         ProductModule.Both, 365, null, 1825, true),
        new(ProductImage,   "รูปสินค้า",                 ProductModule.Oms,  null, null, null, false),
        new(Attachment,     "ไฟล์แนบทั่วไป",             ProductModule.Both, 365, 1825, null, false),
        new(ApiPayload,     "ข้อมูล API (JSON)",          ProductModule.Both, 14,  365,  null, true),
        new(Export,         "ไฟล์ Export รายงาน",         ProductModule.Both, null, 7,   null, false),
    };

    private static readonly Dictionary<string, FileClassInfo> ByName =
        All.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

    public static FileClassInfo Get(string name) =>
        ByName.TryGetValue(name, out var c) ? c : ByName[Attachment];

    public static bool IsKnown(string name) => ByName.ContainsKey(name);

    // Either-module classes are visible with OMS or WMS; module-specific ones need that module.
    public static bool IsLicensed(FileClassInfo c, TenantModules modules) =>
        c.Module == ProductModule.Both ? (modules.Wms || modules.Oms) : modules.Has(c.Module);

    // Legacy callers pass a free-text Category ("PackVideo", "Label", "Document"...). Map it.
    public static string FromCategory(string? category, string? entityType)
    {
        if (!string.IsNullOrWhiteSpace(category) && IsKnown(category)) return Get(category).Name;
        if (string.Equals(category, "Label", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entityType, "Parcel", StringComparison.OrdinalIgnoreCase)) return ShippingLabel;
        if (entityType is not null && entityType.StartsWith("Return", StringComparison.OrdinalIgnoreCase)) return ReturnPhoto;
        return Attachment;
    }
}
