using System.Globalization;
using WMS.DAL.Repositories.Reports;

namespace WMS.Web.Services.Reports;

// Turns WmsReportRepository rows into the report page model (tiles, 2 charts, table). The page and its Excel file
// both come from Build*, so what the user sees is what they download.
public sealed record ReportTile(string Label, string Value, string Unit, string Sub, string Tone);
public sealed record ReportBar(string Label, decimal A, decimal B = 0);
public sealed record ReportChart(string Title, string Sub, string LegendA, string? LegendB, IReadOnlyList<ReportBar> Bars, string Unit);
public sealed record ReportVm(string Kind, string Title, string Sub, IReadOnlyList<ReportTile> Tiles, IReadOnlyList<ReportChart> Charts,
    string TableTitle, IReadOnlyList<(string H, bool Num)> Cols, IReadOnlyList<string[]> Rows, string[]? Foot)
{
    public int Days { get; init; }
    public Guid? OwnerId { get; init; }
    public IReadOnlyList<(Guid Id, string Code, string Name)> Owners { get; init; } = Array.Empty<(Guid, string, string)>();
    public string AsOf { get; init; } = "";
    public int TotalRows { get; init; }
}

public static class WmsReportBuilder
{
    public const int ShowRows = 300;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] ThDow = { "อา.", "จ.", "อ.", "พ.", "พฤ.", "ศ.", "ส." };
    private static string N(decimal v) => v.ToString("#,0", Inv);
    private static string N1(decimal v) => v.ToString("#,0.0", Inv);
    private static string Pct(decimal a, decimal b) => b == 0 ? "—" : (a * 100m / b).ToString("0.0", Inv) + "%";
    private static DateTime Bkk(DateTime utc) => utc.AddHours(7);
    public static string Period(int days) => days == 0 ? "วันนี้" : days + " วันล่าสุด";

    public static ReportVm Stock(IReadOnlyList<RptStockRow> rows, RptLocUse loc, int days)
    {
        var d = Math.Max(days, 1);
        var byVal = rows.OrderByDescending(r => r.Value).ThenByDescending(r => r.OnHand).ToList();
        var useQty = byVal.Sum(r => r.Value) == 0;               // no cost prices yet -> rank ABC by quantity
        var total = useQty ? byVal.Sum(r => r.OnHand) : byVal.Sum(r => r.Value);
        decimal run = 0;
        var table = byVal.Select(r =>
        {
            run += useQty ? r.OnHand : r.Value;
            var share = total == 0 ? 1 : run / total;
            var avail = r.OnHand - r.Allocated;
            var perDay = r.OutQty / d;
            return new[]
            {
                r.Code, r.Name, r.Owner, N(r.OnHand), N(r.Allocated), N(avail), N(r.Value),
                perDay > 0 ? N(Math.Floor(avail / perDay)) + " วัน" : "—",
                r.LastOut is { } lo ? Bkk(lo).ToString("dd/MM/yy", Inv) : "—",
                share <= 0.8m ? "A" : share <= 0.95m ? "B" : "C",
            };
        }).ToList();

        var qty = rows.Sum(r => r.OnHand);
        var value = rows.Sum(r => r.Value);
        var noCost = rows.Count(r => r.Value == 0);
        var age = qty == 0 ? 0 : rows.Sum(r => r.AgeDays * r.OnHand) / qty;
        var stale = rows.Where(r => (r.LastMove is { } m ? (DateTime.UtcNow - m).TotalDays : r.AgeDays) > 90).ToList();
        var owners = rows.GroupBy(r => r.Owner).Select(g => (k: g.Key, oh: g.Sum(x => x.OnHand), al: g.Sum(x => x.Allocated)))
            .OrderByDescending(x => x.oh).Take(8).ToList();
        var k = owners.Count > 0 && owners.Max(x => x.oh) >= 10000;
        var buckets = new (string L, int Lo, int Hi)[] { ("0-30", 0, 30), ("31-60", 31, 60), ("61-90", 61, 90), ("91-180", 91, 180), ("> 180", 181, int.MaxValue) };

        return new ReportVm("stock", "รายงานสต็อก", "ยอดคงเหลือ มูลค่า อายุสต็อก แยกตาม Storer · ยอดออกนับ " + Period(days),
            new[]
            {
                rows.Count > 0 && noCost == rows.Count ? new ReportTile("มูลค่าสต็อก", "—", "บาท", "ยังไม่ได้ใส่ราคาทุนสินค้า", "acc")
                : value >= 1_000_000 ? new ReportTile("มูลค่าสต็อก", (value / 1_000_000m).ToString("0.00", Inv), "ล้านบาท", Sub(noCost), "acc")
                                   : new ReportTile("มูลค่าสต็อก", N(value), "บาท", Sub(noCost), "acc"),
                new ReportTile("จำนวนคงเหลือ", N(qty), "ชิ้น", N(rows.Count) + " SKU มีของ", "ok"),
                new ReportTile("ใช้พื้นที่", loc.Total == 0 ? "—" : N(loc.Used * 100m / loc.Total), "%", $"{N(loc.Used)} / {N(loc.Total)} ช่อง", "info"),
                new ReportTile("อายุสต็อกเฉลี่ย", N(age), "วัน", "นานสุด " + N(rows.Count == 0 ? 0 : rows.Max(r => r.AgeDays)) + " วัน", "warn"),
                new ReportTile("ไม่เคลื่อนไหว > 90 วัน", N(stale.Count), "SKU", "มูลค่า " + N(stale.Sum(r => r.Value)) + " บาท", stale.Count > 0 ? "bad" : "ok"),
            },
            new[]
            {
                new ReportChart("คงเหลือตาม Storer", k ? "ชิ้น · พันชิ้น" : "ชิ้น", "คงเหลือ", "จองแล้ว",
                    owners.Select(x => new ReportBar(x.k, k ? Math.Round(x.oh / 1000m) : x.oh, k ? Math.Round(x.al / 1000m) : x.al)).ToList(), k ? "k" : ""),
                new ReportChart("อายุสต็อก", "จำนวน SKU ตามช่วงวันที่อยู่ในคลัง", "SKU", null,
                    buckets.Select(b => new ReportBar(b.L, rows.Count(r => r.AgeDays >= b.Lo && r.AgeDays <= b.Hi))).ToList(), ""),
            },
            useQty ? "SKU ที่ควรดู (เรียงตามจำนวน · ยังไม่มีราคาทุน)" : "SKU ที่ควรดู (เรียงตามมูลค่า)",
            new[] { ("SKU", false), ("ชื่อสินค้า", false), ("Storer", false), ("คงเหลือ", true), ("จองแล้ว", true), ("ว่างจ่าย", true), ("มูลค่า (บาท)", true), ("พอขาย", true), ("ออกล่าสุด", false), ("ABC", false) },
            table, null) { TotalRows = table.Count };

        static string Sub(int noCost) => noCost > 0 ? $"ตามราคาทุน · ไม่มีราคา {noCost:#,0} SKU" : "ตามราคาทุนสินค้า";
    }

    private static readonly (string L, string[] S)[] Stages =
    {
        ("รอจัดสรร", new[] { "Draft", "Open" }), ("จัดสรรแล้ว", new[] { "Allocating", "Allocated" }), ("กำลังหยิบ", new[] { "Picking" }),
        ("หยิบแล้ว", new[] { "Picked", "PartiallyPicked" }), ("แพ็กแล้ว", new[] { "Packed" }),
    };

    public static ReportVm Orders(IReadOnlyList<RptOrderRow> rows, IReadOnlyList<RptDay> shipped, IReadOnlyList<RptBacklog> backlog, DateTime fromUtc, int days)
    {
        var live = rows.Where(r => r.Status != "Cancelled").ToList();
        var cancelled = rows.Count - live.Count;
        var withDl = rows.Where(r => r.ShippedAt is not null && r.Deadline is not null).ToList();
        var onTime = withDl.Count(r => r.ShippedAt <= r.Deadline);
        var back = backlog.Sum(b => b.N);
        var late = backlog.Sum(b => b.Late);

        // daily up to 31 days, else weekly (Monday start)
        var first = Bkk(fromUtc).Date; var last = Bkk(DateTime.UtcNow).Date;
        var weekly = (last - first).TotalDays > 31;
        DateTime Key(DateTime d) => weekly ? d.AddDays(-(((int)d.DayOfWeek + 6) % 7)) : d;
        var inBy = rows.GroupBy(r => Key(Bkk(r.CreatedAt).Date)).ToDictionary(g => g.Key, g => g.Count());
        var outBy = shipped.GroupBy(s => Key(s.Day)).ToDictionary(g => g.Key, g => g.Sum(x => x.N));
        var bars = new List<ReportBar>();
        for (var d = Key(first); d <= last; d = d.AddDays(weekly ? 7 : 1))
            bars.Add(new ReportBar(weekly ? d.ToString("dd/MM", Inv) : (last - first).TotalDays >= 14 ? d.Day.ToString(Inv) : $"{ThDow[(int)d.DayOfWeek]} {d.Day}", inBy.GetValueOrDefault(d), outBy.GetValueOrDefault(d)));

        var groups = rows.GroupBy(r => (o: r.Owner ?? "—", n: r.Shop is null ? r.Customer : (r.Channel is null ? r.Shop : r.Channel + " · " + r.Shop)))
            .Select(g =>
            {
                var gl = g.Where(r => r.Status != "Cancelled").ToList();
                var dl = g.Where(r => r.ShippedAt is not null && r.Deadline is not null).ToList();
                var packed = g.Where(r => r.PackedAt is not null).ToList();
                return (cnt: gl.Count, row: new[]
                {
                    g.Key.o, g.Key.n, N(gl.Count), N(gl.Sum(r => r.Lines)), N(gl.Sum(r => r.Qty)), Pct(dl.Count(r => r.ShippedAt <= r.Deadline), dl.Count),
                    N(dl.Count(r => r.ShippedAt > r.Deadline)), N(g.Count(r => r.Status == "Cancelled")),
                    packed.Count == 0 ? "—" : N1((decimal)packed.Average(r => (r.PackedAt!.Value - r.CreatedAt).TotalHours)) + " ชม.",
                });
            })
            .OrderByDescending(x => x.cnt).Select(x => x.row).ToList();

        return new ReportVm("orders", "รายงานออเดอร์", "ออเดอร์เข้า-ส่งออก ส่งทันรอบ ค้างส่ง แยกตามร้าน · " + Period(days),
            new[]
            {
                new ReportTile("ออเดอร์เข้า", N(rows.Count), "ออเดอร์", Period(days), "acc"),
                new ReportTile("ส่งทันรอบ", withDl.Count == 0 ? "—" : (onTime * 100m / withDl.Count).ToString("0.0", Inv), "%", $"ส่งช้า {N(withDl.Count - onTime)} จาก {N(withDl.Count)}", onTime * 100 >= withDl.Count * 98 ? "ok" : "warn"),
                new ReportTile("ค้างส่ง", N(back), "ออเดอร์", "เกินรอบ " + N(late) + " · ทุกช่วงเวลา", late > 0 ? "bad" : "ok"),
                new ReportTile("ยกเลิก", N(cancelled), "ออเดอร์", Pct(cancelled, rows.Count) + " ของทั้งหมด", "info"),
                new ReportTile("เฉลี่ยต่อออเดอร์", live.Count == 0 ? "—" : N1(live.Sum(r => r.Qty) / live.Count), "ชิ้น", (live.Count == 0 ? "—" : N1((decimal)live.Sum(r => r.Lines) / live.Count)) + " บรรทัด", "ok"),
            },
            new[]
            {
                new ReportChart(weekly ? "ออเดอร์รายสัปดาห์" : "ออเดอร์รายวัน", "เข้า เทียบ ส่งออก · " + Period(days), "เข้า", "ส่งออก", bars, ""),
                new ReportChart("ออเดอร์ค้างตามขั้นตอน", "ณ ตอนนี้ · เกินรอบ = เลยเวลาต้องส่ง", "ค้าง", "เกินรอบ",
                    Stages.Select(s => new ReportBar(s.L, backlog.Where(b => s.S.Contains(b.Status)).Sum(b => b.N), backlog.Where(b => s.S.Contains(b.Status)).Sum(b => b.Late))).ToList(), ""),
            },
            "สรุปตามร้าน / ลูกค้า",
            new[] { ("Storer", false), ("ร้าน / ลูกค้า", false), ("ออเดอร์", true), ("บรรทัด", true), ("ชิ้น", true), ("ส่งทันรอบ", true), ("ส่งช้า", true), ("ยกเลิก", true), ("เวลาเฉลี่ยถึงแพ็ก", true) },
            groups, groups.Count == 0 ? null : new[] { "", "รวม", N(live.Count), N(live.Sum(r => r.Lines)), N(live.Sum(r => r.Qty)), Pct(onTime, withDl.Count), N(withDl.Count - onTime), N(cancelled), "" })
        { TotalRows = groups.Count };
    }

    private static readonly Dictionary<string, string> Kinds = new()
    {
        ["Pick"] = "หยิบ", ["Pack"] = "แพ็ก", ["Receive"] = "รับเข้า", ["Putaway"] = "จัดเก็บ", ["Move"] = "ย้าย", ["Transfer"] = "โอน",
        ["Adjust"] = "ปรับสต็อก", ["Cycle"] = "นับ", ["LotSplit"] = "แยกล็อต", ["LpnSplit"] = "แยก LPN", ["Return"] = "รับคืน",
    };

    public static ReportVm Kpi(IReadOnlyList<RptStaffRow> work, IReadOnlyList<RptStaffHours> hours, IReadOnlyList<RptShort> shorts,
        IReadOnlyList<RptHour> byHour, IReadOnlyList<RptWeek> weeks, int days)
    {
        var d = Math.Max(days, 1);
        var hrs = hours.ToDictionary(h => h.UserId, h => h.Hours);
        int Of(string kind) => work.Where(w => w.Kind == kind).Sum(w => w.N);
        int HoursOf(string kind) => work.Where(w => w.Kind == kind).Select(w => w.UserId).Distinct().Sum(u => hrs.GetValueOrDefault(u));
        decimal Rate(string kind) => HoursOf(kind) == 0 ? 0 : (decimal)Of(kind) / HoursOf(kind);
        var lines = shorts.Sum(s => s.Lines); var miss = shorts.Sum(s => s.Shorts);
        var sh = shorts.ToDictionary(s => s.UserId);

        var staff = work.GroupBy(w => (w.UserId, w.Name)).Select(g =>
        {
            var tot = g.Sum(x => x.N); var h = hrs.GetValueOrDefault(g.Key.UserId); var s = sh.GetValueOrDefault(g.Key.UserId);
            return (tot, row: new[]
            {
                g.Key.Name, string.Join(" / ", g.OrderByDescending(x => x.N).Select(x => Kinds.GetValueOrDefault(x.Kind, x.Kind))),
                N(h) + " ชม.", N(tot), h == 0 ? "—" : N1((decimal)tot / h), s is null ? "—" : N(s.Shorts), s is null ? "—" : Pct(s.Lines - s.Shorts, s.Lines),
            });
        }).OrderByDescending(x => x.tot).Select(x => x.row).ToList();

        var lo = byHour.Count == 0 ? 8 : Math.Min(8, byHour.Min(h => h.Hour)); var hi = byHour.Count == 0 ? 18 : Math.Max(18, byHour.Max(h => h.Hour));
        var hourBars = Enumerable.Range(lo, hi - lo + 1).Select(h =>
        {
            var x = byHour.FirstOrDefault(b => b.Hour == h);
            return new ReportBar(hi - lo >= 13 ? $"{h:00}" : $"{h:00}:00", Math.Round((decimal)(x?.Picks ?? 0) / d, 1), Math.Round((decimal)(x?.Packs ?? 0) / d, 1));
        }).ToList();
        var thisWeek = Bkk(DateTime.UtcNow).Date; thisWeek = thisWeek.AddDays(-(((int)thisWeek.DayOfWeek + 6) % 7));
        var weekBars = Enumerable.Range(0, 8).Select(i => thisWeek.AddDays(-7 * (7 - i))).Select(w =>
        {
            var x = weeks.FirstOrDefault(r => r.WeekStart == w);
            return x is null || x.Lines == 0 ? null : new ReportBar(w.ToString("dd/MM", Inv), Math.Round((x.Lines - x.Shorts) * 100m / x.Lines, 2));
        }).OfType<ReportBar>().ToList();

        return new ReportVm("kpi", "KPI งานคลัง", "ผลงานต่อชั่วโมง หยิบครบตามสั่ง งานรายคน · " + Period(days),
            new[]
            {
                new ReportTile("หยิบ / ชั่วโมง", N1(Rate("Pick")), "บรรทัด", $"ต่อคน · {N(Of("Pick"))} บรรทัด", "ok"),
                new ReportTile("แพ็ก / ชั่วโมง", N1(Rate("Pack")), "กล่อง", $"ต่อคน · {N(Of("Pack"))} กล่อง", "info"),
                new ReportTile("หยิบครบตามสั่ง", lines == 0 ? "—" : ((lines - miss) * 100m / lines).ToString("0.00", Inv), "%", $"ขาด {N(miss)} จาก {N(lines)} บรรทัด", miss == 0 ? "ok" : "acc"),
                new ReportTile("รับเข้า + จัดเก็บ", N(Of("Receive") + Of("Putaway")), "บรรทัด", $"รับ {N(Of("Receive"))} · จัดเก็บ {N(Of("Putaway"))}", "info"),
                new ReportTile("พนักงานที่ทำงาน", N(staff.Count), "คน", "รวม " + N(hours.Sum(h => h.Hours)) + " ชั่วโมงทำงาน", "warn"),
            },
            new[]
            {
                new ReportChart("งานรายชั่วโมง", (days <= 1 ? "วันนี้" : "เฉลี่ยต่อวัน · " + Period(days)) + " · บรรทัดที่หยิบ เทียบ กล่องที่แพ็ก", "หยิบ", "แพ็ก", hourBars, ""),
                new ReportChart("หยิบครบรายสัปดาห์", "% บรรทัดที่หยิบครบ · 8 สัปดาห์ล่าสุด (สัปดาห์ที่มีงาน)", "หยิบครบ", null, weekBars, "%"),
            },
            "ผลงานรายคน · " + Period(days),
            new[] { ("พนักงาน", false), ("งาน", false), ("ชั่วโมงทำงาน", true), ("งานทั้งหมด", true), ("ต่อชั่วโมง", true), ("หยิบขาด", true), ("หยิบครบ", true) },
            staff, null) { TotalRows = staff.Count };
    }

    public static byte[] Excel(ReportVm vm, string scope)
    {
        var all = vm.Rows;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("สรุป");
        ws.Cell(1, 1).Value = vm.Title; ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(2, 1).Value = scope;
        var r = 4;
        foreach (var t in vm.Tiles) { ws.Cell(r, 1).Value = t.Label; ws.Cell(r, 2).Value = t.Value + " " + t.Unit; ws.Cell(r, 3).Value = t.Sub; r++; }
        foreach (var c in vm.Charts)
        {
            r += 1; ws.Cell(r, 1).Value = c.Title; ws.Cell(r, 1).Style.Font.Bold = true; ws.Cell(r, 2).Value = c.LegendA; if (c.LegendB is not null) ws.Cell(r, 3).Value = c.LegendB; r++;
            foreach (var b in c.Bars) { ws.Cell(r, 1).Value = b.Label; ws.Cell(r, 2).Value = b.A; if (c.LegendB is not null) ws.Cell(r, 3).Value = b.B; r++; }
        }
        ws.Columns().AdjustToContents();
        var wt = wb.Worksheets.Add("ตาราง");
        for (var i = 0; i < vm.Cols.Count; i++) wt.Cell(1, i + 1).Value = vm.Cols[i].H;
        wt.Row(1).Style.Font.Bold = true;
        for (var i = 0; i < all.Count; i++)
            for (var j = 0; j < all[i].Length; j++)
            {
                var v = all[i][j];
                if (vm.Cols[j].Num && decimal.TryParse(v.Replace(",", "").Replace("%", "").Replace(" วัน", "").Replace(" ชม.", ""), NumberStyles.Number, Inv, out var num)) wt.Cell(i + 2, j + 1).Value = num;
                else wt.Cell(i + 2, j + 1).Value = v;
            }
        wt.Columns().AdjustToContents();
        using var ms = new MemoryStream(); wb.SaveAs(ms); return ms.ToArray();
    }
}
