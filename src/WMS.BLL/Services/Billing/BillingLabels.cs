using System.Globalization;
using WMS.DAL.Repositories.Billing;

namespace WMS.BLL.Services.Billing;

// Names shown to the operator and on the owner's invoice, plus the allowed codes for rate cards.
public static class BillingLabels
{
    // Activity types the collector produces, plus Flat-only fees.
    public static readonly string[] ActivityTypes =
        { "Receiving", "Storage", "PickOrder", "PickPiece", "Pack", "OrderHandling", "Shipping", "ReturnHandling", "MonthlyFee" };

    // Which module feeds each activity (WMS → warehouse work, OMS → order work). MonthlyFee is for any plan.
    public static readonly IReadOnlySet<string> WarehouseActivities = new HashSet<string> { "Receiving", "Storage", "PickOrder", "PickPiece", "Pack" };
    public static readonly IReadOnlySet<string> OrderActivities = new HashSet<string> { "OrderHandling", "Shipping", "ReturnHandling" };

    // Activity types a rate card can price for a tenant fed by these sources.
    public static IReadOnlyList<string> ActivityTypesFor(BillingSources sources) => ActivityTypes
        .Where(t => (WarehouseActivities.Contains(t) && sources.HasFlag(BillingSources.Warehouse))
                 || (OrderActivities.Contains(t) && sources.HasFlag(BillingSources.Orders))
                 || (!WarehouseActivities.Contains(t) && !OrderActivities.Contains(t)))
        .ToList();

    public static readonly string[] Bases = { "PerEach", "PerOrder", "PerOrderTiered", "PerParcel", "PerDay", "Flat", "PassThrough" };
    public static readonly string[] TierMeasures = { "PiecesPerOrder", "LinesPerOrder" };
    public static readonly string[] StorageUnits = { "Location", "Pallet" };
    public static readonly string[] SurchargeMeasures = { "ParcelWeightKg", "ParcelLongestSideCm", "CodAmount", "Province" };
    public static readonly string[] WeightBases = { "Actual", "Volumetric", "Greater" };

    public static string Activity(string? type) => type switch
    {
        "Receiving" => "ค่ารับสินค้าเข้า",
        "Storage" => "ค่าเก็บสินค้า",
        "PickOrder" => "ค่าหยิบสินค้า (ต่อออเดอร์)",
        "PickPiece" => "ค่าหยิบสินค้า (ต่อชิ้น)",
        "Pack" => "ค่าแพ็กสินค้า",
        "OrderHandling" => "ค่าจัดการออเดอร์ (OMS)",
        "Shipping" => "ค่าขนส่ง",
        "ReturnHandling" => "ค่ารับคืนสินค้า",
        "MonthlyFee" => "ค่าบริการรายเดือน",
        "Manual" => "ค่าบริการอื่น",
        "MinimumTopUp" => "ส่วนเพิ่มให้ครบขั้นต่ำ",
        null or "" => "-",
        _ => type,
    };

    public static string Basis(string basis) => basis switch
    {
        "PerEach" => "ต่อหน่วย",
        "PerOrder" => "ต่อออเดอร์",
        "PerOrderTiered" => "ขั้นบันไดต่อออเดอร์",
        "PerParcel" => "ต่อกล่อง/พัสดุ",
        "PerDay" => "ต่อวัน",
        "Flat" => "เหมาต่อเดือน",
        "PassThrough" => "ตามจริง + บวกเพิ่ม %",
        _ => basis,
    };

    public static string Unit(string? unit) => unit switch
    {
        "Location" => "ช่องเก็บ",
        "Pallet" => "พาเลท",
        "Piece" => "ชิ้น",
        "Order" => "ออเดอร์",
        "Parcel" => "กล่อง",
        _ => unit ?? "",
    };

    public static string Measure(string measure) => measure switch
    {
        "ParcelWeightKg" => "น้ำหนักพัสดุ (กก.)",
        "ParcelLongestSideCm" => "ด้านยาวสุด (ซม.)",
        "CodAmount" => "ยอดเก็บเงินปลายทาง (บาท)",
        "Province" => "จังหวัดปลายทาง",
        _ => measure,
    };

    public static string RunStatus(string status) => status switch
    {
        "Draft" => "ร่าง",
        "Calculated" => "คำนวณแล้ว รอยืนยัน",
        "Confirmed" => "ยืนยันแล้ว",
        "Invoiced" => "ออกใบแจ้งหนี้แล้ว",
        "Voided" => "ยกเลิก",
        _ => status,
    };

    public static string InvoiceStatus(string? status) => status switch
    {
        "Draft" => "ร่าง",
        "Issued" => "ออกแล้ว รอชำระ",
        "Paid" => "ชำระแล้ว",
        "Void" => "ยกเลิก",
        _ => status ?? "",
    };
}

// Tiers typed as text, one per line: "1-2=25", "3-5=30", "6+=40" (from inclusive, to inclusive for whole pieces).
// Stored as [from, to+1) so 2.5 pieces still lands in a band.
public static class RateTierParser
{
    public static IReadOnlyList<RateTierInput> Parse(string? text, out string? error)
    {
        error = null;
        var tiers = new List<RateTierInput>();
        if (string.IsNullOrWhiteSpace(text)) return tiers;
        var lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim().Replace(" ", "").Replace(",", "");
            if (line.Length == 0) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0 || !decimal.TryParse(line[(eq + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var price) || price < 0)
            {
                error = $"บรรทัด {lineNo}: ใช้รูปแบบ 1-2=25 หรือ 6+=40";
                return tiers;
            }
            var range = line[..eq];
            decimal from;
            decimal? to;
            if (range.EndsWith('+'))
            {
                if (!decimal.TryParse(range[..^1], NumberStyles.Number, CultureInfo.InvariantCulture, out from)) { error = $"บรรทัด {lineNo}: ช่วงไม่ถูกต้อง"; return tiers; }
                to = null;
            }
            else
            {
                var parts = range.Split('-');
                if (parts.Length != 2
                    || !decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out from)
                    || !decimal.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var toIncl)
                    || toIncl < from)
                { error = $"บรรทัด {lineNo}: ช่วงไม่ถูกต้อง (เช่น 1-2)"; return tiers; }
                to = toIncl + 1;
            }
            if (from < 0) { error = $"บรรทัด {lineNo}: เริ่มต้นต้องไม่ติดลบ"; return tiers; }
            tiers.Add(new RateTierInput(from, to, price));
        }
        var sorted = tiers.OrderBy(t => t.RangeFrom).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i - 1].RangeTo is null || sorted[i - 1].RangeTo > sorted[i].RangeFrom)
            {
                error = "ช่วงขั้นบันไดทับกัน";
                return tiers;
            }
        }
        return sorted;
    }

    public static string Format(IEnumerable<RateCardTierRow> tiers) =>
        string.Join("\n", tiers.OrderBy(t => t.RangeFrom).Select(t =>
            t.RangeTo is null ? $"{t.RangeFrom:0.##}+={t.Price:0.##}" : $"{t.RangeFrom:0.##}-{t.RangeTo - 1:0.##}={t.Price:0.##}"));
}

// Invoice lines: one per activity type (base charges), one per surcharge rule, pass-through per type,
// each manual charge on its own, the minimum top-up last.
public static class InvoiceGrouping
{
    public static IReadOnlyList<InvoiceLineDraft> Group(IReadOnlyList<ChargeLineRow> charges)
    {
        static int Order(string chargeType) => chargeType switch
        {
            "Base" => 0, "PassThrough" => 1, "Surcharge" => 2, "Manual" => 3, _ => 4,
        };
        return charges
            .GroupBy(c => c.ChargeType switch
            {
                "Manual" => $"Manual:{c.Id}",
                "Surcharge" => $"Surcharge:{c.SurchargeName}",
                _ => $"{c.ChargeType}:{c.ActivityType}",
            })
            .Select(g =>
            {
                var first = g.First();
                var prices = g.Select(x => x.UnitPrice).Distinct().ToList();
                var desc = first.ChargeType switch
                {
                    "Manual" => first.Description,
                    "Surcharge" => $"ค่าบริการเพิ่ม: {first.SurchargeName}",
                    "MinimumTopUp" => first.Description,
                    "PassThrough" => $"{BillingLabels.Activity(first.ActivityType)} (ตามจริง)",
                    _ when first.BillableActivityId is null => first.Description,
                    _ => BillingLabels.Activity(first.ActivityType),
                };
                return (Order: Order(first.ChargeType), Line: new InvoiceLineDraft(first.ActivityType, desc, g.Sum(x => x.Quantity),
                    prices.Count == 1 ? prices[0] : null, g.Sum(x => x.Amount), g.Select(x => x.Id).ToList()));
            })
            .OrderBy(x => x.Order).ThenBy(x => Array.IndexOf(BillingLabels.ActivityTypes, x.Line.ActivityType ?? ""))
            .Select(x => x.Line)
            .ToList();
    }
}
