using Dapper;

namespace WMS.DAL.Common;

// Code / status / number columns are VARCHAR. Dapper sends a C# string as NVARCHAR(4000), and under a SQL_*
// collation the implicit conversion turns an index seek into a scan (speed review 2026-12-17). Wrap values
// compared with VARCHAR columns in Ansi(). Never use it for NVARCHAR columns (names, notes): Thai text is lost.
public static class SqlParam
{
    public static DbString Ansi(string? value, int length = 50) => new() { Value = value, IsAnsi = true, Length = length };

    public static List<DbString> AnsiList(IEnumerable<string> values, int length = 30) =>
        values.Select(v => Ansi(v, length)).ToList();

    // "%value%" for a LIKE against a VARCHAR column.
    public static DbString AnsiLike(string value) => Ansi("%" + value + "%", 200);
}

// Catch-all list filters "(@x IS NULL OR <predicate>)" make SQL compile one plan for every filter combination, so
// it cannot seek on the filters actually used. Prune() rewrites the SQL text per call: a filter whose parameter is
// null becomes "1 = 1", one that is set keeps only its predicate. Parameter values come from the args object
// (anonymous object or DbString values with a null Value count as null).
public static class CatchAll
{
    public static string Prune(string sql, object args)
    {
        var values = args.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(args), StringComparer.OrdinalIgnoreCase);
        return Prune(sql, name => !values.TryGetValue(name, out var v) || v is null || v is DbString { Value: null });
    }

    public static string Prune(string sql, Func<string, bool> isNull)
    {
        var sb = new System.Text.StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var at = sql.IndexOf("(@", i, StringComparison.Ordinal);
            if (at < 0) { sb.Append(sql, i, sql.Length - i); break; }
            var n = at + 2;
            while (n < sql.Length && (char.IsLetterOrDigit(sql[n]) || sql[n] == '_')) n++;
            const string mark = " IS NULL OR ";
            if (n == at + 2 || string.Compare(sql, n, mark, 0, mark.Length, StringComparison.OrdinalIgnoreCase) != 0)
            {
                sb.Append(sql, i, at + 2 - i); i = at + 2; continue;
            }
            var name = sql.Substring(at + 2, n - at - 2);
            var close = MatchingParen(sql, at);
            if (close < 0) { sb.Append(sql, i, sql.Length - i); break; }
            sb.Append(sql, i, at - i);
            if (isNull(name)) sb.Append("1 = 1");
            else sb.Append('(').Append(Prune(sql.Substring(n + mark.Length, close - n - mark.Length), isNull)).Append(')');
            i = close + 1;
        }
        return sb.ToString();
    }

    private static int MatchingParen(string s, int open)
    {
        var depth = 0; var inStr = false;
        for (var k = open; k < s.Length; k++)
        {
            var c = s[k];
            if (c == '\'') inStr = !inStr;
            else if (inStr) continue;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return k;
        }
        return -1;
    }
}
