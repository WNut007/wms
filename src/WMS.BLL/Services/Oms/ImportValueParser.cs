using System.Globalization;

namespace WMS.BLL.Services.Oms;

// Cell text → typed values. Accepts what people actually type in Thai
// spreadsheets: dd/MM/yyyy with Buddhist-era years, ISO dates, Excel serial
// numbers, 1,290.50 with thousands separators, and Thai payment words.
public static class ImportValueParser
{
    private static readonly string[] DateFormats =
    {
        "d/M/yyyy", "dd/MM/yyyy", "d/M/yyyy H:mm", "dd/MM/yyyy HH:mm", "d/M/yyyy H:mm:ss",
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "d-M-yyyy",
    };

    public static bool TryDate(string? text, out DateTime value)
    {
        value = default;
        var s = (text ?? "").Trim();
        if (s.Length == 0) return false;

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000)
        {
            value = DateTime.FromOADate(serial);
            return true;
        }
        if (!DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value))
            return false;
        if (value.Year > 2400) value = value.AddYears(-543);   // พ.ศ. → ค.ศ.
        return value.Year is > 2000 and < 2100;
    }

    // Dates in the file are Thai local time (UTC+7, no DST). Stored values are UTC.
    // A date without a time means noon that day for the order date (never later than now)
    // and the end of that day for a ship-by deadline.
    public static DateTime OrderDateToUtc(DateTime local, DateTime utcNow)
    {
        var utc = (local.TimeOfDay == TimeSpan.Zero ? local.AddHours(12) : local).AddHours(-7);
        return DateTime.SpecifyKind(utc > utcNow ? utcNow : utc, DateTimeKind.Utc);
    }

    public static DateTime ShipByToUtc(DateTime local) =>
        DateTime.SpecifyKind((local.TimeOfDay == TimeSpan.Zero ? local.AddHours(23).AddMinutes(59) : local).AddHours(-7), DateTimeKind.Utc);

    public static bool TryDecimal(string? text, out decimal value)
    {
        var s = (text ?? "").Trim().Replace(",", "").Replace("฿", "");
        return decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    public static string? PaymentMethod(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "prepaid" or "paid" or "ชำระแล้ว" or "จ่ายแล้ว" => "Prepaid",
        "cod" or "เก็บเงินปลายทาง" or "ปลายทาง" => "COD",
        "transfer" or "โอน" or "โอนเงิน" or "รอโอน" => "Transfer",
        _ => null,
    };

    // Excel turns 10100 into a number and drops leading zeros of phones.
    public static string PostalCode(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.EndsWith(".0", StringComparison.Ordinal)) s = s[..^2];
        return s;
    }

    public static string? Phone(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) return null;
        if (s.EndsWith(".0", StringComparison.Ordinal)) s = s[..^2];
        if (s.Length == 9 && s.All(char.IsDigit) && s[0] != '0') s = "0" + s;
        return s;
    }
}
