using System.Text.RegularExpressions;

namespace WMS.BLL.Services.Oms;

// Shape checks that need no database: required fields, formats, ranges.
// Catalogue and address lookups happen in ChannelOrderService afterwards.
// Field names match the form inputs so the view can show messages inline.
public static partial class OffPlatformOrderValidator
{
    public const int MaxLines = 500;
    public static readonly string[] PaymentMethods = { "Prepaid", "COD", "Transfer" };
    public static readonly string[] DeliveryMethods = { "Carrier", "SelfPickup" };

    [GeneratedRegex(@"^\d{5}$")]
    private static partial Regex PostalRx();

    [GeneratedRegex(@"^\+?[0-9][0-9\- ]{7,18}$")]
    private static partial Regex PhoneRx();

    public static string NormalisePhone(string? phone) =>
        string.IsNullOrWhiteSpace(phone) ? "" : Regex.Replace(phone.Trim(), @"[\s\-]", "");

    public static List<OrderProblem> Validate(OffPlatformOrderRequest r, bool phoneRequired = true)
    {
        var p = new List<OrderProblem>();

        if (r.OwnerId == Guid.Empty) p.Add(new("OwnerId", "เลือกเจ้าของสินค้า"));
        if (r.OrderedAt == default) p.Add(new("OrderedAt", "ระบุวันที่สั่ง"));
        else if (r.OrderedAt > DateTime.UtcNow.AddDays(1)) p.Add(new("OrderedAt", "วันที่สั่งอยู่ในอนาคต"));
        if (r.ShipByDeadline is { } sb && r.OrderedAt != default && sb < r.OrderedAt.Date)
            p.Add(new("ShipByDeadline", "กำหนดส่งต้องไม่ก่อนวันที่สั่ง"));
        if (r.ReferenceNo is { Length: > 100 }) p.Add(new("ReferenceNo", "เลขอ้างอิงยาวเกิน 100 ตัวอักษร"));

        if (string.IsNullOrWhiteSpace(r.RecipientName)) p.Add(new("RecipientName", "ระบุชื่อผู้รับ"));
        else if (r.RecipientName.Trim().Length > 200) p.Add(new("RecipientName", "ชื่อผู้รับยาวเกิน 200 ตัวอักษร"));

        var phone = NormalisePhone(r.RecipientPhone);
        if (phone.Length == 0)
        {
            if (phoneRequired) p.Add(new("RecipientPhone", "ระบุเบอร์โทร"));
            else p.Add(new("RecipientPhone", "ไม่มีเบอร์ ขนส่งบางรายไม่รับ", IsWarning: true));
        }
        else if (!PhoneRx().IsMatch(phone)) p.Add(new("RecipientPhone", $"เบอร์โทร {r.RecipientPhone} ไม่ถูกรูปแบบ"));

        var postal = (r.PostalCode ?? "").Trim();
        if (postal.Length == 0) p.Add(new("PostalCode", "ระบุรหัสไปรษณีย์"));
        else if (!PostalRx().IsMatch(postal)) p.Add(new("PostalCode", $"{postal} ต้องมี 5 หลัก"));

        if (string.IsNullOrWhiteSpace(r.AddressLine)) p.Add(new("AddressLine", "ระบุบ้านเลขที่ / ถนน"));
        else if (r.AddressLine.Length > 500) p.Add(new("AddressLine", "ที่อยู่ยาวเกิน 500 ตัวอักษร"));

        if (!PaymentMethods.Contains(r.PaymentMethod)) p.Add(new("PaymentMethod", "วิธีชำระเงินไม่ถูกต้อง"));
        if (!DeliveryMethods.Contains(r.DeliveryMethod)) p.Add(new("DeliveryMethod", "วิธีจัดส่งไม่ถูกต้อง"));
        if (r.ShippingFee < 0) p.Add(new("ShippingFee", "ค่าส่งติดลบไม่ได้"));
        if (r.OrderDiscount < 0) p.Add(new("OrderDiscount", "ส่วนลดติดลบไม่ได้"));
        if (r.Note is { Length: > 1000 }) p.Add(new("Note", "หมายเหตุยาวเกิน 1000 ตัวอักษร"));

        if (r.Lines.Count == 0) p.Add(new("Lines", "เพิ่มสินค้าอย่างน้อย 1 รายการ"));
        if (r.Lines.Count > MaxLines) p.Add(new("Lines", $"สินค้าเกิน {MaxLines} รายการ"));

        for (var i = 0; i < r.Lines.Count; i++)
        {
            var l = r.Lines[i];
            if (l.ProductId is null && string.IsNullOrWhiteSpace(l.ProductCode))
                p.Add(new("Product", "เลือกสินค้า", LineIndex: i));
            if (l.Quantity <= 0) p.Add(new("Quantity", "จำนวนต้องมากกว่า 0", LineIndex: i));
            else if (decimal.Round(l.Quantity, 4) != l.Quantity) p.Add(new("Quantity", "จำนวนทศนิยมเกิน 4 ตำแหน่ง", LineIndex: i));
            if (l.UnitPrice is < 0) p.Add(new("UnitPrice", "ราคาติดลบไม่ได้", LineIndex: i));
            if (l.LineDiscount < 0) p.Add(new("LineDiscount", "ส่วนลดติดลบไม่ได้", LineIndex: i));
            else if (l.UnitPrice is { } up && l.Quantity > 0 && l.LineDiscount > up * l.Quantity)
                p.Add(new("LineDiscount", "ส่วนลดมากกว่ายอดของแถว", LineIndex: i));
        }

        return p;
    }

    // Totals as stored on the header. COD collects the whole net amount.
    public static (decimal Subtotal, decimal Total, decimal Cod) Totals(
        IEnumerable<(decimal Qty, decimal Price, decimal Discount)> lines, decimal shippingFee, decimal orderDiscount, string paymentMethod)
    {
        var subtotal = lines.Sum(l => Math.Round(l.Qty * l.Price - l.Discount, 2, MidpointRounding.AwayFromZero));
        var total = Math.Max(0, subtotal + shippingFee - orderDiscount);
        return (subtotal, total, paymentMethod == "COD" ? total : 0m);
    }
}
