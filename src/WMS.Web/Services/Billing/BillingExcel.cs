using ClosedXML.Excel;
using WMS.BLL.Services.Billing;
using WMS.DAL.Repositories.Billing;
using WMS.Web.ViewModels.Billing;

namespace WMS.Web.Services.Billing;

// Charge lines of a billing run as a workbook the owner can check against.
public static class BillingExcel
{
    public static byte[] Charges(BillingRunRow run, IReadOnlyList<ChargeLineRow> rows)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("ค่าบริการ");
        ws.Cell(1, 1).Value = $"{run.RunNumber} · {BillingViewModel.Period(run.PeriodFrom)} · {BillingLabels.RunStatus(run.Status)}";
        ws.Cell(1, 1).Style.Font.Bold = true;
        string[] head = { "วันที่", "กิจกรรม", "ประเภท", "อ้างอิง", "รายละเอียด", "จำนวน", "ราคาต่อหน่วย", "จำนวนเงิน" };
        for (var i = 0; i < head.Length; i++) ws.Cell(3, i + 1).Value = head[i];
        ws.Range(3, 1, 3, head.Length).Style.Font.Bold = true;
        var r = 4;
        foreach (var c in rows)
        {
            if (c.ActivityDate is { } d) { ws.Cell(r, 1).Value = d; ws.Cell(r, 1).Style.DateFormat.Format = "dd/MM/yyyy"; }
            ws.Cell(r, 2).Value = BillingLabels.Activity(c.ActivityType ?? c.ChargeType);
            ws.Cell(r, 3).Value = ChargeGridViewModel.ChargeType(c.ChargeType);
            ws.Cell(r, 4).Value = c.SourceNumber ?? "";
            ws.Cell(r, 5).Value = c.Description;
            ws.Cell(r, 6).Value = c.Quantity;
            ws.Cell(r, 7).Value = c.UnitPrice;
            ws.Cell(r, 8).Value = c.Amount;
            r++;
        }
        ws.Cell(r, 7).Value = "รวม";
        ws.Cell(r, 7).Style.Font.Bold = true;
        ws.Cell(r, 8).FormulaA1 = $"SUM(H4:H{Math.Max(r - 1, 4)})";
        ws.Cell(r, 8).Style.Font.Bold = true;
        ws.Range(4, 6, r, 8).Style.NumberFormat.Format = "#,##0.00";
        ws.Columns().AdjustToContents(3, Math.Min(r, 500));
        ws.SheetView.FreezeRows(3);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
