using System.Globalization;
using ClosedXML.Excel;
using WMS.DAL.Repositories.Inbound.Docs;

namespace WMS.Web.Services.Inbound;

// PO Excel import (approved mockups 31 / 32): 1 row = 1 product line; rows with the same supplier PO number
// ("เลข PO ผู้ขาย") make one PO. Check first (nothing saved), then apply only the POs that passed.
// A PO with any error is skipped as a whole.
public static class PoImport
{
    public const int MaxRows = 5000;

    // column key, header text (template), required
    public static readonly (string Key, string Head, bool Req)[] Columns =
    {
        ("ref", "เลข PO ผู้ขาย", true), ("owner", "Storer", true), ("supplier", "ผู้ขาย", true), ("wh", "คลัง", true),
        ("orderDate", "วันที่สั่ง", false), ("expected", "นัดส่ง", false), ("over", "ยอมรับเกิน %", false),
        ("sku", "SKU", true), ("qty", "จำนวน", true), ("unit", "หน่วย", true),
        ("lot", "Lot ที่คาด", false), ("expiry", "วันหมดอายุที่คาด", false), ("notes", "หมายเหตุ", false),
    };

    public sealed class Row
    {
        public int No { get; set; }
        public Dictionary<string, string> V { get; } = new();
        public string Get(string k) => V.TryGetValue(k, out var s) ? s : "";
    }

    public sealed record Problem(int Row, string Ref, string Column, string Message, bool Error);

    public sealed class PoResult
    {
        public string Result { get; set; } = "ok";   // ok | warn | error | skip
        public string Ref { get; set; } = "";
        public string? OwnerCode { get; set; }
        public string? Supplier { get; set; }
        public string? WarehouseCode { get; set; }
        public DateTime? ExpectedDate { get; set; }
        public int Lines { get; set; }
        public decimal OrderedBase { get; set; }
        public string Note { get; set; } = "";
        public string? ReplacesPo { get; set; }
    }

    public sealed class Checked
    {
        public string FileName { get; set; } = "";
        public int RowCount { get; set; }
        public List<PoResult> Pos { get; set; } = new();
        public List<Problem> Problems { get; set; } = new();
        public List<PoDocEdit> Docs { get; set; } = new();       // only POs that will be imported
        public List<Row> Rows { get; set; } = new();
        public bool Confirm { get; set; }
    }

    public static byte[] Template()
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("PO");
        for (var i = 0; i < Columns.Length; i++)
        {
            var c = ws.Cell(1, i + 1);
            c.Value = Columns[i].Head + (Columns[i].Req ? " *" : "");
            c.Style.Font.Bold = true;
            c.Style.Fill.BackgroundColor = Columns[i].Req ? XLColor.FromHtml("#EDE9FE") : XLColor.FromHtml("#F3F4F6");
        }
        object[][] sample =
        {
            new object[] { "SF-24-1187", "SAMPLE", "SUP-014", "WH-MAIN", "16/12/2026", "20/12/2026", 0, "SMP-001", 10, "BOX", "", "", "" },
            new object[] { "SF-24-1187", "SAMPLE", "SUP-014", "WH-MAIN", "16/12/2026", "20/12/2026", 0, "SMP-002", 24, "EA", "L2612-07", "28/05/2027", "" },
        };
        for (var r = 0; r < sample.Length; r++)
            for (var c = 0; c < sample[r].Length; c++)
                ws.Cell(r + 2, c + 1).Value = XLCellValue.FromObject(sample[r][c]);
        ws.Columns().AdjustToContents();
        var help = wb.Worksheets.Add("วิธีใช้");
        string[] lines =
        {
            "1 แถว = 1 บรรทัดสินค้า · แถวที่ \"เลข PO ผู้ขาย\" เหมือนกัน = PO ใบเดียวกัน",
            "คอลัมน์ที่มี * ต้องกรอก · Storer / ผู้ขาย / คลัง ใช้รหัส (Code)",
            "หน่วยต้องอยู่ใน Pack Key ของ SKU นั้น เช่น BOX, EA",
            "วันที่ใช้รูปแบบ วว/ดด/ปปปป (ค.ศ. หรือ พ.ศ. ก็ได้) หรือเซลล์วันที่ของ Excel",
            "ยอมรับเกิน % = รับเกินจำนวนสั่งได้กี่ % (0-100) ว่าง = 0",
        };
        for (var i = 0; i < lines.Length; i++) help.Cell(i + 1, 1).Value = lines[i];
        help.Column(1).Width = 90;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    // Reads .xlsx (first sheet) or .csv; header row matched by text (the "*" is ignored).
    public static List<Row> Parse(Stream file, string fileName)
    {
        var table = new List<string[]>();
        if (fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            using var rd = new StreamReader(file);
            string? line;
            while ((line = rd.ReadLine()) is not null) table.Add(SplitCsv(line));
        }
        else
        {
            using var wb = new XLWorkbook(file);
            var ws = wb.Worksheets.First();
            var used = ws.RangeUsed();
            if (used is null) return new();
            var lastCol = used.LastColumn().ColumnNumber();
            foreach (var r in ws.RowsUsed())
            {
                var arr = new string[lastCol];
                for (var c = 1; c <= lastCol; c++)
                {
                    var cell = r.Cell(c);
                    arr[c - 1] = cell.DataType == XLDataType.DateTime ? cell.GetDateTime().ToString("yyyy-MM-dd")
                        : cell.DataType == XLDataType.Number ? cell.GetDouble().ToString(CultureInfo.InvariantCulture)
                        : cell.GetFormattedString();
                }
                table.Add(arr);
            }
        }
        if (table.Count == 0) return new();
        var map = new Dictionary<int, string>();
        var head = table[0];
        for (var i = 0; i < head.Length; i++)
        {
            var h = (head[i] ?? "").Replace("*", "").Trim();
            var col = Columns.FirstOrDefault(c => string.Equals(c.Head, h, StringComparison.OrdinalIgnoreCase));
            if (col.Key is not null) map[i] = col.Key;
        }
        var missing = Columns.Where(c => c.Req && !map.ContainsValue(c.Key)).Select(c => c.Head).ToList();
        if (missing.Count > 0) throw new InvalidOperationException("ไม่พบคอลัมน์: " + string.Join(", ", missing) + " · ใช้เทมเพลตนำเข้า PO");
        var rows = new List<Row>();
        for (var r = 1; r < table.Count; r++)
        {
            var row = new Row { No = r + 1 };
            foreach (var (i, k) in map) row.V[k] = i < table[r].Length ? (table[r][i] ?? "").Trim() : "";
            if (row.V.Values.All(string.IsNullOrWhiteSpace)) continue;
            rows.Add(row);
        }
        if (rows.Count > MaxRows) throw new InvalidOperationException($"ไฟล์มี {rows.Count:N0} แถว เกิน {MaxRows:N0} แถว");
        return rows;
    }

    public static Checked Check(List<Row> rows, PoImportRefs refs, bool confirm, bool replaceDrafts, string fileName)
    {
        var res = new Checked { FileName = fileName, RowCount = rows.Count, Rows = rows, Confirm = confirm };
        var owners = refs.Owners.ToDictionary(o => o.Code, StringComparer.OrdinalIgnoreCase);
        var whs = refs.Warehouses.ToDictionary(w => w.Code, StringComparer.OrdinalIgnoreCase);
        var prods = refs.Products.GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var units = refs.Units.ToLookup(u => u.ProductId);

        foreach (var row in rows.Where(r => string.IsNullOrWhiteSpace(r.Get("ref"))))
            res.Problems.Add(new Problem(row.No, "", "เลข PO ผู้ขาย", "ว่าง · แถวนี้ไม่ถูกนำเข้า", true));

        foreach (var g in rows.Where(r => !string.IsNullOrWhiteSpace(r.Get("ref"))).GroupBy(r => r.Get("ref"), StringComparer.OrdinalIgnoreCase))
        {
            var first = g.First();
            var reff = first.Get("ref");
            var pr = new PoResult { Ref = reff, Lines = g.Count() };
            var probs = new List<Problem>();
            void Err(Row r, string col, string msg) => probs.Add(new Problem(r.No, reff, col, msg, true));
            void Warn(Row r, string col, string msg) => probs.Add(new Problem(r.No, reff, col, msg, false));

            // header values: first row wins, differing rows are flagged
            foreach (var (key, head) in new[] { ("owner", "Storer"), ("supplier", "ผู้ขาย"), ("wh", "คลัง"), ("orderDate", "วันที่สั่ง"), ("expected", "นัดส่ง"), ("over", "ยอมรับเกิน %") })
                foreach (var r in g.Skip(1))
                    if (!string.IsNullOrWhiteSpace(r.Get(key)) && !string.Equals(r.Get(key), first.Get(key), StringComparison.OrdinalIgnoreCase))
                        Warn(r, head, $"ไม่ตรงกับแถว {first.No} · ใช้ค่าแถวแรก ({first.Get(key)})");

            owners.TryGetValue(first.Get("owner"), out var owner);
            if (owner is null) Err(first, "Storer", string.IsNullOrWhiteSpace(first.Get("owner")) ? "ว่าง" : $"ไม่พบ Storer {first.Get("owner")}");
            owners.TryGetValue(first.Get("supplier"), out var sup);
            if (sup is null) Err(first, "ผู้ขาย", string.IsNullOrWhiteSpace(first.Get("supplier")) ? "ว่าง" : $"ไม่พบผู้ขาย {first.Get("supplier")}");
            else if (sup.OwnerType is not ("Supplier" or "VMI")) Err(first, "ผู้ขาย", $"{sup.Code} ไม่ใช่ผู้ขาย");
            whs.TryGetValue(first.Get("wh"), out var wh);
            if (wh is null) Err(first, "คลัง", string.IsNullOrWhiteSpace(first.Get("wh")) ? "ว่าง" : $"ไม่พบคลัง {first.Get("wh")}");
            pr.OwnerCode = owner?.Code ?? first.Get("owner");
            pr.Supplier = sup is null ? first.Get("supplier") : $"{sup.Code} {sup.Name}";
            pr.WarehouseCode = wh?.Code ?? first.Get("wh");

            var od = Date(first.Get("orderDate"), out var odBad);
            if (odBad) Err(first, "วันที่สั่ง", $"อ่านวันที่ไม่ได้: {first.Get("orderDate")}");
            var ed = Date(first.Get("expected"), out var edBad);
            if (edBad) Err(first, "นัดส่ง", $"อ่านวันที่ไม่ได้: {first.Get("expected")}");
            else if (ed is null) Warn(first, "นัดส่ง", "ว่าง · PO จะไม่มีวันนัดส่ง");
            if (od is not null && ed is not null && ed < od) Err(first, "นัดส่ง", "ก่อนวันที่สั่ง");
            pr.ExpectedDate = ed;
            decimal over = 0;
            if (!string.IsNullOrWhiteSpace(first.Get("over")) && (!Dec(first.Get("over"), out over) || over < 0 || over > 100))
                Err(first, "ยอมรับเกิน %", "ต้องเป็นตัวเลข 0-100");

            var doc = new PoDocEdit
            {
                OwnerId = owner?.Id, SupplierId = sup?.Id, WarehouseId = wh?.Id ?? Guid.Empty, OrderDate = od, ExpectedDate = ed,
                ExternalRef = reff.Length > 50 ? reff[..50] : reff, Source = "Excel", SourceRef = fileName.Length > 100 ? fileName[..100] : fileName,
                OverReceivePct = over, Status = "Draft",
            };
            var notes = g.Select(r => r.Get("notes")).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (notes.Count > 0) doc.Notes = string.Join(" · ", notes);

            foreach (var r in g)
            {
                var sku = r.Get("sku");
                ImportProduct? p = null;
                if (string.IsNullOrWhiteSpace(sku)) Err(r, "SKU", "ว่าง");
                else if (!prods.TryGetValue(sku, out var ps)) Err(r, "SKU", $"ไม่พบ SKU {sku}");
                else
                {
                    p = owner is null ? ps.First() : ps.FirstOrDefault(x => x.OwnerId == owner.Id);
                    if (p is null) { Err(r, "SKU", $"{sku} ไม่ใช่สินค้าของ {owner!.Code}"); }
                }
                if (!Dec(r.Get("qty"), out var q) || q <= 0) Err(r, "จำนวน", $"ต้องเป็นตัวเลขมากกว่า 0 ({r.Get("qty")})");
                var unitCode = r.Get("unit");
                var line = new PoDocLine { OrderQuantity = q, ExpectedLot = NullIf(r.Get("lot"), 50) };
                if (p is not null)
                {
                    var us = units[p.Id].ToList();
                    var u = us.FirstOrDefault(x => string.Equals(x.Code, unitCode, StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrWhiteSpace(unitCode)) Err(r, "หน่วย", "ว่าง");
                    else if (u is null)
                        Err(r, "หน่วย", $"หน่วย {unitCode} ไม่อยู่ใน Pack Key ของ {p.Code}" + (us.Count > 0 ? $" (มี {string.Join(", ", us.Select(x => x.Code))})" : ""));
                    else
                    {
                        line.ProductId = p.Id;
                        line.OrderUomId = u.UomId;
                        line.ExpectedQuantity = Math.Round(q * u.QtyPerBase, 4);
                        pr.OrderedBase += line.ExpectedQuantity;
                    }
                }
                var ex = Date(r.Get("expiry"), out var exBad);
                if (exBad) Err(r, "วันหมดอายุที่คาด", $"อ่านวันที่ไม่ได้: {r.Get("expiry")}");
                line.ExpectedExpiry = ex;
                doc.Lines.Add(line);
            }

            var existing = refs.Existing.Where(x => string.Equals(x.ExternalRef, reff, StringComparison.OrdinalIgnoreCase)
                                                    && (sup is null || x.SupplierId == sup.Id)).ToList();
            res.Problems.AddRange(probs);
            if (probs.Any(p => p.Error))
            {
                pr.Result = "error";
                pr.Note = $"{probs.Count(p => p.Error)} จุดผิด · ข้ามทั้งใบ";
            }
            else if (existing.Count > 0)
            {
                var e = existing[0];
                if (replaceDrafts && e.Status == "Draft" && existing.Count == 1)
                {
                    doc.Id = e.Id;
                    pr.ReplacesPo = e.PoNumber;
                    pr.Result = "warn";
                    pr.Note = $"แทนที่รายการใน {e.PoNumber} (ร่าง)";
                    res.Problems.Add(new Problem(first.No, reff, "เลข PO ผู้ขาย", $"มีอยู่แล้วใน {e.PoNumber} (ร่าง) · จะแทนที่รายการ", false));
                    res.Docs.Add(doc);
                }
                else
                {
                    pr.Result = "skip";
                    pr.Note = $"ซ้ำกับ {e.PoNumber} · ข้าม";
                    res.Problems.Add(new Problem(first.No, reff, "เลข PO ผู้ขาย", $"มีอยู่แล้วใน {e.PoNumber} ({e.Status}) · ข้าม", false));
                }
            }
            else
            {
                pr.Result = probs.Count > 0 ? "warn" : "ok";
                pr.Note = probs.Count > 0 ? probs[0].Column + ": " + probs[0].Message : "พร้อมนำเข้า";
                res.Docs.Add(doc);
            }
            res.Pos.Add(pr);
        }
        res.Problems = res.Problems.OrderBy(p => p.Error ? 0 : 1).ThenBy(p => p.Row).ToList();
        return res;
    }

    // rows that have a problem, with the reasons in an extra column
    public static byte[] ProblemFile(Checked c)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("ต้องแก้");
        for (var i = 0; i < Columns.Length; i++) ws.Cell(1, i + 1).Value = Columns[i].Head + (Columns[i].Req ? " *" : "");
        ws.Cell(1, Columns.Length + 1).Value = "แถวเดิม";
        ws.Cell(1, Columns.Length + 2).Value = "ปัญหา";
        ws.Row(1).Style.Font.Bold = true;
        var byRow = c.Problems.GroupBy(p => p.Row).ToDictionary(g => g.Key, g => g.ToList());
        var n = 2;
        foreach (var r in c.Rows.Where(r => byRow.ContainsKey(r.No)))
        {
            for (var i = 0; i < Columns.Length; i++) ws.Cell(n, i + 1).Value = r.Get(Columns[i].Key);
            ws.Cell(n, Columns.Length + 1).Value = r.No;
            ws.Cell(n, Columns.Length + 2).Value = string.Join(" · ", byRow[r.No].Select(p => $"{(p.Error ? "ผิด" : "สังเกต")} {p.Column}: {p.Message}"));
            n++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static bool Dec(string s, out decimal d) =>
        decimal.TryParse(s.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out d);

    private static DateTime? Date(string s, out bool bad)
    {
        bad = false;
        if (string.IsNullOrWhiteSpace(s)) return null;
        string[] fmts = { "yyyy-MM-dd", "d/M/yyyy", "dd/MM/yyyy", "d-M-yyyy", "dd-MM-yyyy", "d.M.yyyy" };
        if (DateTime.TryParseExact(s.Trim(), fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d.Year > 2400 ? d.AddYears(-543) : d;   // Buddhist year
        bad = true;
        return null;
    }

    private static string? NullIf(string s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;

    private static string[] SplitCsv(string line)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        var q = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (q)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') q = false;
                else sb.Append(ch);
            }
            else if (ch == '"') q = true;
            else if (ch == ',') { list.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        list.Add(sb.ToString());
        return list.ToArray();
    }
}
