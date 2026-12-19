using ClosedXML.Excel;
using WMS.DAL.Common;

namespace WMS.Web.Services.Wms;

// One sheet: bold header row, one row per item. When the filtered list had more rows than were exported (total > rows),
// a red last row tells the user how many are missing and to narrow the filter.
public static class WmsXlsx
{
    public const string Mime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static byte[] Build<T>(string sheet, string[] head, IReadOnlyCollection<T> rows, Func<T, object?[]> cells, int? total = null)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(sheet);
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            var c = cells(x);
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        Note(ws, r, rows.Count, total);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    // For exports that write their own rows: call after the last row (r = next empty row).
    public static void Note(IXLWorksheet ws, int r, int shown, int? total)
    {
        if (total is not { } t || t <= shown) return;
        var c = ws.Cell(r + 1, 1);
        c.Value = $"ส่งออก {shown:#,0} จาก {t:#,0} รายการ (ไฟล์ละไม่เกิน {ExportLimit.Max:#,0} แถว) · กรองให้แคบลงแล้วส่งออกอีกครั้งเพื่อให้ได้ครบ";
        c.Style.Font.Bold = true; c.Style.Font.FontColor = XLColor.Red;
    }
}
