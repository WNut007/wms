using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.Services.Oms;

// Reads a carrier COD statement (.xlsx or .csv): one row per parcel, a tracking number
// column and an amount column. Header names vary by carrier, so the columns are found by
// name ("tracking", "เลขพัสดุ", "awb" / "amount", "cod", "ยอด", "จำนวนเงิน"); without a
// recognisable header the first two columns are used.
public static class RemittanceFileParser
{
    private static readonly string[] TrackingNames = { "tracking", "เลขพัสดุ", "เลขที่พัสดุ", "awb", "waybill", "หมายเลขพัสดุ", "track" };
    private static readonly string[] AmountNames = { "cod amount", "cod", "amount", "ยอดเงิน", "ยอด cod", "จำนวนเงิน", "ยอด" };
    public const int MaxRows = 20000;

    public sealed record Result(IReadOnlyList<RemittanceLineInput> Lines, IReadOnlyList<string> Errors);

    public static Result Parse(Stream content, string fileName)
    {
        var rows = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? ReadCsv(content) : ReadXlsx(content);
        return FromRows(rows);
    }

    public static Result FromRows(IReadOnlyList<string[]> rows)
    {
        var errors = new List<string>();
        var lines = new List<RemittanceLineInput>();
        if (rows.Count == 0) return new Result(lines, new[] { "ไฟล์ว่าง" });

        int tCol = Find(rows[0], TrackingNames), aCol = Find(rows[0], AmountNames);
        var start = 1;
        if (tCol < 0 || aCol < 0 || tCol == aCol)
        {
            // No usable header: assume column A = tracking, B = amount, and keep row 1 if it parses.
            tCol = 0; aCol = 1;
            start = rows[0].Length > 1 && TryAmount(rows[0][1], out _) ? 0 : 1;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = start; i < rows.Count && lines.Count < MaxRows; i++)
        {
            var r = rows[i];
            var tracking = Cell(r, tCol);
            var amountText = Cell(r, aCol);
            if (tracking.Length == 0 && amountText.Length == 0) continue;
            if (tracking.Length == 0) { errors.Add($"แถว {i + 1}: ไม่มีเลขพัสดุ"); continue; }
            if (tracking.Length > 100) { errors.Add($"แถว {i + 1}: เลขพัสดุยาวเกิน 100 ตัวอักษร"); continue; }
            if (!TryAmount(amountText, out var amount) || amount < 0) { errors.Add($"แถว {i + 1}: ยอดเงิน \"{amountText}\" ไม่ถูกต้อง"); continue; }
            if (!seen.Add(tracking)) { errors.Add($"แถว {i + 1}: เลขพัสดุ {tracking} ซ้ำในไฟล์"); continue; }
            lines.Add(new RemittanceLineInput(tracking, amount));
        }
        if (rows.Count - start > MaxRows) errors.Add($"อ่านได้สูงสุด {MaxRows:N0} แถวต่อไฟล์");
        return new Result(lines, errors);
    }

    private static int Find(string[] header, string[] names)
    {
        for (var n = 0; n < names.Length; n++)
            for (var c = 0; c < header.Length; c++)
                if (header[c].Trim().Contains(names[n], StringComparison.OrdinalIgnoreCase)) return c;
        return -1;
    }

    private static string Cell(string[] r, int c) => c < r.Length ? r[c].Trim() : "";

    private static bool TryAmount(string text, out decimal amount) =>
        decimal.TryParse(text.Replace(",", "").Replace("฿", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount);

    private static List<string[]> ReadXlsx(Stream content)
    {
        using var wb = new XLWorkbook(content);
        var ws = wb.Worksheets.First();
        var used = ws.RangeUsed();
        var rows = new List<string[]>();
        if (used is null) return rows;
        var cols = used.ColumnCount();
        foreach (var row in used.Rows().Take(MaxRows + 2))
        {
            var cells = new string[cols];
            for (var c = 0; c < cols; c++)
            {
                var cell = row.Cell(c + 1);
                cells[c] = cell.DataType == XLDataType.Number
                    ? cell.GetDouble().ToString(CultureInfo.InvariantCulture)
                    : cell.GetFormattedString();
            }
            rows.Add(cells);
        }
        return rows;
    }

    private static List<string[]> ReadCsv(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var rows = new List<string[]>();
        string? line;
        while ((line = reader.ReadLine()) is not null && rows.Count < MaxRows + 2)
            rows.Add(SplitCsv(line));
        return rows;
    }

    // Quoted fields with "" escapes; no multi-line fields.
    private static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else sb.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        cells.Add(sb.ToString());
        return cells.ToArray();
    }
}
