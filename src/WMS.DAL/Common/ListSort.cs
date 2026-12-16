namespace WMS.DAL.Common;

// Sortable list headers (OMS parity): the client sends sort = "key" (ascending) or "-key"
// (descending). Only keys in the page's whitelist reach SQL, so the ORDER BY can never be
// injected. The page's default order is always appended as the tie-breaker.
public static class ListSort
{
    public static string OrderBy(string? sort, IReadOnlyDictionary<string, string> columns, string fallback)
    {
        if (string.IsNullOrWhiteSpace(sort)) return fallback;
        var desc = sort[0] == '-';
        var key = desc ? sort[1..] : sort;
        return columns.TryGetValue(key, out var col) ? $"{col} {(desc ? "DESC" : "ASC")}, {fallback}" : fallback;
    }
}
