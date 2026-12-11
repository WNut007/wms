using WMS.Domain.Entities.Oms;

namespace WMS.BLL.Services.Oms;

public sealed partial class OrderImportService
{
    private static OffPlatformOrderRequest ParseHeader(ImportCheck check, OrderImportRow row, Guid ownerId)
    {
        var r = new OffPlatformOrderRequest
        {
            OwnerId = ownerId,
            ReferenceNo = row.OrderNo?.Trim(),
            RecipientName = row.RecipientName?.Trim() ?? "",
            RecipientPhone = ImportValueParser.Phone(row.Phone),
            AddressLine = row.AddressLine?.Trim() ?? "",
            SubDistrictName = string.IsNullOrWhiteSpace(row.SubDistrict) ? null : row.SubDistrict.Trim(),
            PostalCode = ImportValueParser.PostalCode(row.PostalCode),
            Note = string.IsNullOrWhiteSpace(row.Note) ? null : row.Note.Trim(),
        };

        if (ImportValueParser.TryDate(row.OrderDate, out var ordered)) r.OrderedAt = ImportValueParser.OrderDateToUtc(ordered, DateTime.UtcNow);
        else if (!string.IsNullOrWhiteSpace(row.OrderDate)) Add(check, row.RowNo, "Error", "วันที่สั่ง", row.OrderDate, "Parse", $"อ่านวันที่ \"{row.OrderDate}\" ไม่ได้ ใช้ วว/ดด/ปปปป");

        if (!string.IsNullOrWhiteSpace(row.ShipBy))
        {
            if (ImportValueParser.TryDate(row.ShipBy, out var shipBy)) r.ShipByDeadline = ImportValueParser.ShipByToUtc(shipBy);
            else Add(check, row.RowNo, "Error", "ส่งภายใน", row.ShipBy, "Parse", $"อ่านวันที่ \"{row.ShipBy}\" ไม่ได้");
        }

        var pay = ImportValueParser.PaymentMethod(row.PaymentMethod);
        if (pay is null) Add(check, row.RowNo, "Error", "การชำระเงิน", row.PaymentMethod, "Parse", "ใช้ ชำระแล้ว / COD / โอน");
        else r.PaymentMethod = pay;

        if (!string.IsNullOrWhiteSpace(row.ShippingFee))
        {
            if (ImportValueParser.TryDecimal(row.ShippingFee, out var fee)) r.ShippingFee = fee;
            else Add(check, row.RowNo, "Error", "ค่าส่ง", row.ShippingFee, "Parse", "ค่าส่งต้องเป็นตัวเลข");
        }
        return r;
    }

    private static void AddLine(ImportCheck check, Group g, OrderImportRow row)
    {
        var line = new OffPlatformOrderLineRequest
        {
            ProductCode = row.Sku?.Trim(),
            UomCode = string.IsNullOrWhiteSpace(row.Uom) ? null : row.Uom.Trim(),
        };
        if (ImportValueParser.TryDecimal(row.Quantity, out var qty)) line.Quantity = qty;
        else Add(check, row.RowNo, "Error", "จำนวน", row.Quantity, "Parse", "จำนวนต้องเป็นตัวเลข");

        if (!string.IsNullOrWhiteSpace(row.UnitPrice))
        {
            if (ImportValueParser.TryDecimal(row.UnitPrice, out var price)) line.UnitPrice = price;
            else Add(check, row.RowNo, "Error", "ราคาต่อหน่วย", row.UnitPrice, "Parse", "ราคาต้องเป็นตัวเลข");
        }
        if (!string.IsNullOrWhiteSpace(row.Discount))
        {
            if (ImportValueParser.TryDecimal(row.Discount, out var disc)) line.LineDiscount = disc;
            else Add(check, row.RowNo, "Error", "ส่วนลด", row.Discount, "Parse", "ส่วนลดต้องเป็นตัวเลข");
        }

        g.Request.Lines.Add(line);
        g.RowNos.Add(row.RowNo);
    }

    private static bool SameRecipient(OrderImportRow a, OrderImportRow b)
    {
        static bool Eq(string? x, string? y) => string.IsNullOrWhiteSpace(y) || string.Equals(x?.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase);
        return Eq(a.RecipientName, b.RecipientName) && Eq(ImportValueParser.PostalCode(a.PostalCode), ImportValueParser.PostalCode(b.PostalCode))
            && Eq(a.AddressLine, b.AddressLine);
    }

    private static bool HasError(ImportCheck check, Group g) =>
        check.Findings.Any(f => f.Severity == "Error" && g.RowNos.Contains(f.RowNo));

    internal static string ColumnOf(string field) => field switch
    {
        "OrderedAt" => "วันที่สั่ง",
        "ShipByDeadline" => "ส่งภายใน",
        "RecipientName" => "ผู้รับ",
        "RecipientPhone" => "เบอร์โทร",
        "PostalCode" => "รหัสไปรษณีย์",
        "SubDistrictId" => "ตำบล",
        "AddressLine" => "ที่อยู่",
        "PaymentMethod" => "การชำระเงิน",
        "ShippingFee" => "ค่าส่ง",
        "Product" => "SKU",
        "Uom" => "หน่วย",
        "Quantity" => "จำนวน",
        "UnitPrice" => "ราคาต่อหน่วย",
        "LineDiscount" => "ส่วนลด",
        "Note" => "หมายเหตุ",
        _ => field,
    };

    private static void Add(ImportCheck check, int rowNo, string severity, string? column, string? raw, string reason, string message) =>
        check.Findings.Add(new BulkJobRow(rowNo, severity, column, raw, reason.Length > 40 ? reason[..40] : reason, message));
}
