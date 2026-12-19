using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using WMS.BLL.Services.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.Web.Services.Oms;

// Reads OMS import / update files (.xlsx or .csv) into text rows and writes
// the template and the "rows with problems" file. Parsing of the values
// themselves happens in the BLL (ImportValueParser).
public static class OmsExcel
{
    public const int MaxBytes = 10 * 1024 * 1024;

    public sealed class Sheet
    {
        public List<Dictionary<string, string?>> Rows { get; } = new();   // key → cell text; "__row" = sheet row number
        public List<string> MissingColumns { get; } = new();
        public string? Error { get; set; }
    }

    public static Sheet Read(Stream content, string fileName, (string Key, string Th, string En, bool Required)[] columns)
    {
        var sheet = new Sheet();
        List<string?[]> table;
        try
        {
            table = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? ReadCsv(content) : ReadXlsx(content);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            sheet.Error = "เปิดไฟล์ไม่ได้ ตรวจว่าเป็น .xlsx หรือ .csv ที่ไม่ได้ตั้งรหัสผ่าน";
            return sheet;
        }
        if (table.Count == 0) { sheet.Error = "ไฟล์ว่าง"; return sheet; }

        // Header row → column index per key. "ผู้รับ *" and "RecipientName" both match.
        var header = table[0].Select(h => (h ?? "").Replace("*", "").Trim()).ToArray();
        var index = new Dictionary<string, int>();
        foreach (var c in columns)
        {
            var i = Array.FindIndex(header, h => h.Equals(c.Th, StringComparison.OrdinalIgnoreCase) || h.Equals(c.En, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) index[c.Key] = i;
            else if (c.Required) sheet.MissingColumns.Add(c.Th);
        }
        if (sheet.MissingColumns.Count > 0) return sheet;

        for (var r = 1; r < table.Count; r++)
        {
            var cells = table[r];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            var row = new Dictionary<string, string?> { ["__row"] = (r + 1).ToString(CultureInfo.InvariantCulture) };
            foreach (var (key, i) in index) row[key] = i < cells.Length ? cells[i]?.Trim() : null;
            sheet.Rows.Add(row);
        }
        return sheet;
    }

    public static List<OrderImportRow> ToImportRows(Sheet s) => s.Rows.Select(r => new OrderImportRow
    {
        RowNo = int.Parse(r["__row"]!, CultureInfo.InvariantCulture),
        OrderNo = r.GetValueOrDefault("OrderNo"), OrderDate = r.GetValueOrDefault("OrderDate"), ShipBy = r.GetValueOrDefault("ShipBy"),
        RecipientName = r.GetValueOrDefault("RecipientName"), Phone = r.GetValueOrDefault("Phone"), AddressLine = r.GetValueOrDefault("AddressLine"),
        SubDistrict = r.GetValueOrDefault("SubDistrict"), PostalCode = r.GetValueOrDefault("PostalCode"), PaymentMethod = r.GetValueOrDefault("PaymentMethod"),
        ShippingFee = r.GetValueOrDefault("ShippingFee"), Sku = r.GetValueOrDefault("Sku"), Uom = r.GetValueOrDefault("Uom"),
        Quantity = r.GetValueOrDefault("Quantity"), UnitPrice = r.GetValueOrDefault("UnitPrice"), Discount = r.GetValueOrDefault("Discount"),
        Note = r.GetValueOrDefault("Note"),
    }).ToList();

    public static List<OrderUpdateRow> ToUpdateRows(Sheet s) => s.Rows.Select(r => new OrderUpdateRow
    {
        RowNo = int.Parse(r["__row"]!, CultureInfo.InvariantCulture),
        OrderNo = r.GetValueOrDefault("OrderNo"), RecipientName = r.GetValueOrDefault("RecipientName"), Phone = r.GetValueOrDefault("Phone"),
        AddressLine = r.GetValueOrDefault("AddressLine"), SubDistrict = r.GetValueOrDefault("SubDistrict"), PostalCode = r.GetValueOrDefault("PostalCode"),
        ShipBy = r.GetValueOrDefault("ShipBy"), Note = r.GetValueOrDefault("Note"),
    }).ToList();

    public static byte[] Template(bool update)
    {
        var cols = update ? OrderImportColumns.Update : OrderImportColumns.Import;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(update ? "อัปเดตออเดอร์" : "ออเดอร์");
        for (var i = 0; i < cols.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = cols[i].Th + (cols[i].Required ? " *" : "");
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml(cols[i].Required ? "#E8F0EA" : "#F0EEE8");
            ws.Column(i + 1).Style.NumberFormat.Format = "@";   // keep leading zeros of phones / postal codes
        }
        var example = update
            ? new[] { "IM-2612-00001", "", "0812345678", "", "สุเทพ", "50200", "", "โทรก่อนส่ง" }
            : new[] { "A-1001", "10/12/2569", "", "คุณสมชาย ใจดี", "0812345678", "12/3 ถ.ห้วยแก้ว", "สุเทพ", "50200", "COD", "40", "SKU-001", "", "2", "", "", "" };
        for (var i = 0; i < example.Length; i++) ws.Cell(2, i + 1).SetValue(example[i]);
        ws.Row(2).Style.Font.FontColor = XLColor.Gray;
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(8, 40);

        var help = wb.Worksheets.Add("คำอธิบาย");
        help.Cell(1, 1).Value = "คอลัมน์"; help.Cell(1, 2).Value = "ชื่อภาษาอังกฤษที่ใช้แทนได้"; help.Cell(1, 3).Value = "บังคับ";
        help.Row(1).Style.Font.Bold = true;
        for (var i = 0; i < cols.Length; i++)
        {
            help.Cell(i + 2, 1).Value = cols[i].Th; help.Cell(i + 2, 2).Value = cols[i].En; help.Cell(i + 2, 3).Value = cols[i].Required ? "ใช่" : "";
        }
        var notes = update
            ? new[] { "จับคู่ด้วยเลขออเดอร์ของเจ้าของสินค้าที่เลือกไว้", "ช่องที่เว้นว่าง = ไม่แก้ค่าเดิม", "แก้ได้เฉพาะออเดอร์ที่ยังไม่ส่งเข้าคลัง (ใหม่ / ค้างตรวจสอบ)", "แก้ตำบลต้องใส่รหัสไปรษณีย์คู่กัน" }
            : new[] { "หลายแถวที่เลขออเดอร์เดียวกัน = ออเดอร์เดียวหลายสินค้า", "เว้นเลขออเดอร์ว่าง = 1 แถว 1 ออเดอร์ ระบบออกเลข IM- ให้", "วันที่ใช้ วว/ดด/ปปปป (พ.ศ. หรือ ค.ศ.)",
                    "การชำระเงิน: ชำระแล้ว / COD / โอน", "SKU ใช้รหัสสินค้า SKU ลูกค้า หรือบาร์โค้ดก็ได้ เฉพาะสินค้าของเจ้าของที่เลือกไว้", "หน่วยเว้นว่าง = หน่วยฐาน · ราคาเว้นว่าง = ราคาตั้งต้น",
                    "ตำบลที่ไม่ตรงรหัสไปรษณีย์: ออเดอร์จะถูกพักไว้ให้ตรวจ" };
        for (var i = 0; i < notes.Length; i++) help.Cell(cols.Length + 3 + i, 1).Value = "• " + notes[i];
        help.Columns().AdjustToContents(8, 60);
        return Save(wb);
    }

    // The rows that have problems, in their original values, plus the reasons.
    public static byte[] ErrorFile(Sheet s, IReadOnlyList<BulkJobRow> findings, (string Key, string Th, string En, bool Required)[] cols)
    {
        var byRow = findings.GroupBy(f => f.RowNo).ToDictionary(g => g.Key, g => g.ToList());
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("แถวที่มีปัญหา");
        ws.Cell(1, 1).Value = "แถวในไฟล์เดิม";
        for (var i = 0; i < cols.Length; i++) ws.Cell(1, i + 2).Value = cols[i].Th;
        ws.Cell(1, cols.Length + 2).Value = "ระดับ";
        ws.Cell(1, cols.Length + 3).Value = "ปัญหา";
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var row in s.Rows)
        {
            var no = int.Parse(row["__row"]!, CultureInfo.InvariantCulture);
            if (!byRow.TryGetValue(no, out var list)) continue;
            ws.Cell(r, 1).Value = no;
            for (var i = 0; i < cols.Length; i++) ws.Cell(r, i + 2).SetValue(row.GetValueOrDefault(cols[i].Key) ?? "");
            var bad = list.Any(f => f.Severity == "Error");
            ws.Cell(r, cols.Length + 2).Value = bad ? "ผิด" : "ข้อสังเกต";
            ws.Cell(r, cols.Length + 3).Value = string.Join(" · ", list.Select(f => (f.ColumnName is null ? "" : f.ColumnName + ": ") + f.Message));
            ws.Row(r).Style.Font.FontColor = bad ? XLColor.FromHtml("#B5352A") : XLColor.FromHtml("#8F5600");
            r++;
        }
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(8, 70);
        return Save(wb);
    }

    private static byte[] Save(XLWorkbook wb)
    {
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static List<string?[]> ReadXlsx(Stream content)
    {
        using var wb = new XLWorkbook(content);
        var ws = wb.Worksheets.First();
        var used = ws.RangeUsed();
        var result = new List<string?[]>();
        if (used is null) return result;
        int lastCol = used.LastColumn().ColumnNumber(), lastRow = used.LastRow().RowNumber();
        for (var r = 1; r <= lastRow; r++)
        {
            var cells = new string?[lastCol];
            for (var c = 1; c <= lastCol; c++) cells[c - 1] = Text(ws.Cell(r, c));
            result.Add(cells);
        }
        return result;
    }

    private static string? Text(IXLCell cell) => cell.DataType switch
    {
        XLDataType.Blank => null,
        XLDataType.Number => cell.GetDouble().ToString("0.########", CultureInfo.InvariantCulture),
        XLDataType.DateTime => cell.GetDateTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        XLDataType.Boolean => cell.GetBoolean() ? "TRUE" : "FALSE",
        _ => cell.GetFormattedString(),
    };

    private static List<string?[]> ReadCsv(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var rows = new List<string?[]>();
        var row = new List<string?>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"': quoted = true; break;
                case ',': row.Add(cell.ToString()); cell.Clear(); break;
                case '\r': break;
                case '\n': row.Add(cell.ToString()); cell.Clear(); rows.Add(row.ToArray()); row = new List<string?>(); break;
                default: cell.Append(ch); break;
            }
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }
}
