namespace WMS.BLL.Services.Oms;

// One spreadsheet row as text. The Web layer reads the workbook (ClosedXML)
// and hands rows over unparsed, so every format rule lives here and is
// unit-testable. Several rows with the same OrderNo form one order.
public sealed class OrderImportRow
{
    public int RowNo { get; set; }
    public string? OrderNo { get; set; }
    public string? OrderDate { get; set; }
    public string? ShipBy { get; set; }
    public string? RecipientName { get; set; }
    public string? Phone { get; set; }
    public string? AddressLine { get; set; }
    public string? SubDistrict { get; set; }
    public string? PostalCode { get; set; }
    public string? PaymentMethod { get; set; }
    public string? ShippingFee { get; set; }
    public string? Sku { get; set; }
    public string? Uom { get; set; }
    public string? Quantity { get; set; }
    public string? UnitPrice { get; set; }
    public string? Discount { get; set; }
    public string? Note { get; set; }
}

// Excel update mode: match by OrderNo, blank cell = leave as is.
public sealed class OrderUpdateRow
{
    public int RowNo { get; set; }
    public string? OrderNo { get; set; }
    public string? RecipientName { get; set; }
    public string? Phone { get; set; }
    public string? AddressLine { get; set; }
    public string? SubDistrict { get; set; }
    public string? PostalCode { get; set; }
    public string? ShipBy { get; set; }
    public string? Note { get; set; }
}

// Column headers of the templates. Thai header first, English alias second;
// the reader accepts either, case-insensitive.
public static class OrderImportColumns
{
    public static readonly (string Key, string Th, string En, bool Required)[] Import =
    {
        ("OrderNo", "เลขออเดอร์", "OrderNo", false),
        ("OrderDate", "วันที่สั่ง", "OrderDate", true),
        ("ShipBy", "ส่งภายใน", "ShipBy", false),
        ("RecipientName", "ผู้รับ", "RecipientName", true),
        ("Phone", "เบอร์โทร", "Phone", false),
        ("AddressLine", "ที่อยู่", "AddressLine", true),
        ("SubDistrict", "ตำบล", "SubDistrict", false),
        ("PostalCode", "รหัสไปรษณีย์", "PostalCode", true),
        ("PaymentMethod", "การชำระเงิน", "PaymentMethod", false),
        ("ShippingFee", "ค่าส่ง", "ShippingFee", false),
        ("Sku", "SKU", "Sku", true),
        ("Uom", "หน่วย", "Uom", false),
        ("Quantity", "จำนวน", "Quantity", true),
        ("UnitPrice", "ราคาต่อหน่วย", "UnitPrice", false),
        ("Discount", "ส่วนลด", "Discount", false),
        ("Note", "หมายเหตุ", "Note", false),
    };

    public static readonly (string Key, string Th, string En, bool Required)[] Update =
    {
        ("OrderNo", "เลขออเดอร์", "OrderNo", true),
        ("RecipientName", "ผู้รับ", "RecipientName", false),
        ("Phone", "เบอร์โทร", "Phone", false),
        ("AddressLine", "ที่อยู่", "AddressLine", false),
        ("SubDistrict", "ตำบล", "SubDistrict", false),
        ("PostalCode", "รหัสไปรษณีย์", "PostalCode", false),
        ("ShipBy", "ส่งภายใน", "ShipBy", false),
        ("Note", "หมายเหตุ", "Note", false),
    };
}
