namespace WMS.Web.Services.Printing;

// Amount in Thai words for financial documents: 1234.5 -> "หนึ่งพันสองร้อยสามสิบสี่บาทห้าสิบสตางค์".
public static class BahtText
{
    private static readonly string[] Digit = { "", "หนึ่ง", "สอง", "สาม", "สี่", "ห้า", "หก", "เจ็ด", "แปด", "เก้า" };
    private static readonly string[] Place = { "", "สิบ", "ร้อย", "พัน", "หมื่น", "แสน" };

    public static string Of(decimal amount)
    {
        var neg = amount < 0;
        amount = Math.Round(Math.Abs(amount), 2, MidpointRounding.AwayFromZero);
        var baht = (long)Math.Floor(amount);
        var satang = (int)Math.Round((amount - baht) * 100);
        if (satang == 100) { baht++; satang = 0; }
        var s = baht == 0 && satang > 0 ? "" : Words(baht) + "บาท";
        if (baht == 0 && satang == 0) s = "ศูนย์บาท";
        s += satang == 0 ? "ถ้วน" : Words(satang) + "สตางค์";
        return (neg ? "ลบ" : "") + s;
    }

    private static string Words(long n)
    {
        if (n == 0) return "ศูนย์";
        var millions = n / 1_000_000;
        var rest = n % 1_000_000;
        var head = millions > 0 ? Words(millions) + "ล้าน" : "";
        return head + Six(rest, millions > 0);
    }

    // 0..999,999 ; "เอ็ด" for a trailing 1 when there is anything before it.
    private static string Six(long n, bool hasHigher)
    {
        var s = ""; var digits = n.ToString();
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[i] - '0'; var pos = digits.Length - 1 - i;
            if (d == 0) continue;
            if (pos == 1 && d == 1) s += "สิบ";
            else if (pos == 1 && d == 2) s += "ยี่สิบ";
            else if (pos == 0 && d == 1 && (digits.Length > 1 || hasHigher)) s += "เอ็ด";
            else s += Digit[d] + Place[pos];
        }
        return s;
    }
}
