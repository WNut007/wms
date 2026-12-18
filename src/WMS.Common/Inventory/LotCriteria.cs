using System.Globalization;
using System.Text.Json;

namespace WMS.Common.Inventory;

// Lot values typed on an order line (OMS order grid / WMS sales order line): allocation may only take stock
// whose lot has every one of these values (Lot1 = 1 AND Lot2 = 2; a field left blank = any lot).
// Stored as JSON by FieldKey on oms.OrderDraftLines / oms.ChannelOrderLines / outbound.SalesOrderLines.LotCriteria.
public static class LotCriteria
{
    // Keys an order line may filter on, and the inventory.Lots column each maps to (whitelist: the
    // column name goes into SQL text, the value is always a parameter).
    public static readonly IReadOnlyDictionary<string, string> Columns = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ExpiryDate"] = "ExpiryDate", ["ManufactureDate"] = "ManufactureDate", ["SupplierLotNumber"] = "SupplierLotNumber",
        ["Attr01"] = "Attr01", ["Attr02"] = "Attr02", ["Attr03"] = "Attr03", ["Attr04"] = "Attr04", ["Attr05"] = "Attr05",
        ["Attr06"] = "Attr06", ["Attr07"] = "Attr07", ["Attr08"] = "Attr08", ["Attr09"] = "Attr09", ["Attr10"] = "Attr10",
    };

    public const int MaxValueLength = 100;

    public static bool IsDateKey(string key) => key is "ExpiryDate" or "ManufactureDate";

    // Known keys only, trimmed, blanks dropped. Throws ArgumentException on a value that is too long.
    public static IReadOnlyDictionary<string, string> Clean(IReadOnlyDictionary<string, string?>? values)
    {
        var r = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (values is null) return r;
        foreach (var (k, v) in values)
        {
            if (!Columns.ContainsKey(k) || string.IsNullOrWhiteSpace(v)) continue;
            var t = v.Trim();
            if (t.Length > MaxValueLength) throw new ArgumentException($"ค่า Lot ยาวเกิน {MaxValueLength} ตัว");
            r[k] = t;
        }
        return r;
    }

    public static string? ToJson(IReadOnlyDictionary<string, string>? values) =>
        values is null || values.Count == 0 ? null : JsonSerializer.Serialize(values);

    public static string? Normalize(IReadOnlyDictionary<string, string?>? values) => ToJson(Clean(values));

    public static IReadOnlyDictionary<string, string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
            return Clean(raw);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return new Dictionary<string, string>(); }
    }

    // SQL predicate on alias "lot" + parameters (@lc0, @lc1 ...). Date keys compare as DATE.
    // Returns ("", empty) when there are no criteria.
    public static (string Sql, IReadOnlyDictionary<string, object> Params) ToSql(IReadOnlyDictionary<string, string> criteria, string alias = "lot")
    {
        if (criteria.Count == 0) return ("", new Dictionary<string, object>());
        var parts = new List<string>();
        var ps = new Dictionary<string, object>();
        var i = 0;
        foreach (var (k, v) in criteria)
        {
            if (!Columns.TryGetValue(k, out var col)) continue;
            var p = "lc" + i++;
            if (IsDateKey(k))
            {
                if (!DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    parts.Add("1 = 0");   // unparseable date matches nothing rather than everything
                    continue;
                }
                ps[p] = d;
                parts.Add($"{alias}.[{col}] = @{p}");
            }
            else
            {
                ps[p] = v;
                parts.Add($"{alias}.[{col}] = @{p}");
            }
        }
        return parts.Count == 0 ? ("", ps) : (" AND " + string.Join(" AND ", parts), ps);
    }

    // Short text for lists / notes: "Lot1=BT-1001 · Lot2=F27-0228".
    public static string Describe(IReadOnlyDictionary<string, string> criteria, Func<string, string>? label = null) =>
        string.Join(" · ", criteria.Select(kv => $"{(label ?? DefaultLabel)(kv.Key)}={kv.Value}"));

    public static string DefaultLabel(string key) => key switch
    {
        "ExpiryDate" => "หมดอายุ",
        "ManufactureDate" => "ผลิต",
        "SupplierLotNumber" => "Lot ผู้ผลิต",
        _ when key.StartsWith("Attr", StringComparison.Ordinal) => "Lot" + int.Parse(key.AsSpan(4), CultureInfo.InvariantCulture),
        _ => key,
    };
}
