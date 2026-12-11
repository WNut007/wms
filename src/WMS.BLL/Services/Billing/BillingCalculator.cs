using WMS.DAL.Repositories.Billing;

namespace WMS.BLL.Services.Billing;

// Prices billable activities with the owner's rate cards. Pure: no I/O, same input → same lines.
//
// Per activity: the Active card in force on the activity date, its line for the activity type.
//   PerEach        quantity × price
//   PerOrder       1 × price
//   PerParcel      parcels × price
//   PerDay         quantity × price (storage: locations or pallets on the day; the line's storage unit must match)
//   PerOrderTiered one flat price for the band the order falls in (pieces or lines per order)
//   PassThrough    the activity's cost + markup %
//   Flat           once per run (e.g. a monthly fee), from the card in force at the period end
// Surcharges apply to the activity type they name (default Shipping), when the measure is in [from, to).
// Minimum monthly charge: top-up line when the run total is below it.
public static class BillingCalculator
{
    public static IReadOnlyList<ChargeLineDraft> Price(IReadOnlyList<BillableActivityRow> activities, IReadOnlyList<RateCardSet> cards,
        DateTime periodTo, decimal manualTotal)
    {
        var active = cards.Where(c => c.Card.Status == "Active").ToList();
        var result = new List<ChargeLineDraft>();

        foreach (var a in activities)
        {
            var set = CardOn(active, a.ActivityDate);
            if (set is null) continue;
            var line = set.Lines.FirstOrDefault(l => l.IsActive && l.ActivityType == a.ActivityType);
            if (line is null) continue;
            var label = BillingLabels.Activity(a.ActivityType);
            var baseLine = PriceBase(a, line, set.Tiers, label);
            if (baseLine is null) continue;
            result.Add(baseLine);

            foreach (var rule in set.Surcharges.Where(r => r.IsActive && (r.AppliesToActivityType ?? "Shipping") == a.ActivityType))
            {
                var s = PriceSurcharge(a, rule, baseLine.Amount);
                if (s is not null) result.Add(s);
            }
        }

        var atEnd = CardOn(active, periodTo);
        if (atEnd is not null)
        {
            foreach (var flat in atEnd.Lines.Where(l => l.IsActive && l.Basis == "Flat" && l.UnitPrice is > 0))
                result.Add(new ChargeLineDraft(null, "Base", flat.Id, null, null,
                    flat.Description ?? BillingLabels.Activity(flat.ActivityType), 1, flat.UnitPrice!.Value, flat.UnitPrice!.Value));

            var total = result.Sum(x => x.Amount) + manualTotal;
            if (atEnd.Card.MinimumMonthlyCharge is { } min && min > total)
            {
                var topUp = min - total;
                result.Add(new ChargeLineDraft(null, "MinimumTopUp", null, null, null,
                    $"ส่วนเพิ่มให้ครบขั้นต่ำรายเดือน {min:#,0.00}", 1, topUp, topUp));
            }
        }
        return result;
    }

    // The card in force on the date; the latest start wins when cards overlap.
    public static RateCardSet? CardOn(IReadOnlyList<RateCardSet> cards, DateTime date) =>
        cards.Where(c => c.Card.EffectiveFrom.Date <= date.Date && (c.Card.EffectiveTo is null || c.Card.EffectiveTo.Value.Date >= date.Date))
             .OrderByDescending(c => c.Card.EffectiveFrom).ThenByDescending(c => c.Card.Code, StringComparer.Ordinal)
             .FirstOrDefault();

    private static ChargeLineDraft? PriceBase(BillableActivityRow a, RateCardLineRow line, IReadOnlyList<RateCardTierRow> tiers, string label)
    {
        var desc = Describe(label, a);
        switch (line.Basis)
        {
            case "PerOrderTiered":
            {
                decimal? measure = line.TierMeasure == "LinesPerOrder" ? a.LineCount : a.PieceCount;
                if (measure is not { } m) return null;
                var tier = tiers.Where(t => t.RateCardLineId == line.Id)
                                .FirstOrDefault(t => m >= t.RangeFrom && (t.RangeTo is null || m < t.RangeTo));
                if (tier is null) return null;
                var unit = line.TierMeasure == "LinesPerOrder" ? "รายการ" : "ชิ้น";
                return new ChargeLineDraft(a.Id, "Base", line.Id, tier.Id, null, $"{desc} ({m:0.##} {unit})", 1, tier.Price, tier.Price);
            }
            case "PassThrough":
            {
                if (a.PassThroughCost is not { } cost) return null;
                var amount = Round(cost * (1 + (line.MarkupPct ?? 0) / 100m));
                return new ChargeLineDraft(a.Id, "PassThrough", line.Id, null, null, desc, 1, amount, amount);
            }
            case "Flat":
                return null;   // once per run, not per activity
        }

        if (line.UnitPrice is not { } price) return null;
        if (line.Basis == "PerDay" && a.ActivityType == "Storage" && (line.StorageUnit ?? "Location") != a.Unit) return null;
        var qty = line.Basis switch
        {
            "PerOrder" => 1m,
            "PerParcel" => a.ParcelCount ?? a.Quantity,
            _ => a.Quantity,   // PerEach, PerDay
        };
        if (qty <= 0) return null;
        return new ChargeLineDraft(a.Id, "Base", line.Id, null, null, desc, qty, price, Round(qty * price));
    }

    private static ChargeLineDraft? PriceSurcharge(BillableActivityRow a, SurchargeRuleRow r, decimal baseAmount)
    {
        decimal? value = r.Measure switch
        {
            "ParcelWeightKg" => r.WeightBasis switch
            {
                "Volumetric" => a.VolumetricWeightKg,
                "Greater" => a.WeightKg is null && a.VolumetricWeightKg is null ? null : Math.Max(a.WeightKg ?? 0, a.VolumetricWeightKg ?? 0),
                _ => a.WeightKg,
            },
            "ParcelLongestSideCm" => a.LongestSideCm,
            "CodAmount" => a.CodAmount is > 0 ? a.CodAmount : null,
            _ => null,
        };

        bool hit;
        if (r.Measure == "Province")
            hit = !string.IsNullOrWhiteSpace(r.MatchText) && !string.IsNullOrWhiteSpace(a.Province)
                  && a.Province.Trim().Contains(r.MatchText.Trim(), StringComparison.OrdinalIgnoreCase);
        else
            hit = value is { } v && (r.RangeFrom is null || v >= r.RangeFrom) && (r.RangeTo is null || v < r.RangeTo);
        if (!hit) return null;   // IsExpress / IsColdChain: no data captured yet

        var times = r.Scope == "PerParcel" ? Math.Max(a.ParcelCount ?? 1, 1) : 1;
        decimal unit;
        if (r.AmountType == "Percent")
            unit = Round((r.Measure == "CodAmount" ? value!.Value : baseAmount) * r.Amount / 100m);
        else
            unit = r.Amount;
        if (unit <= 0) return null;
        return new ChargeLineDraft(a.Id, "Surcharge", null, null, r.Id, $"{r.Name} · {a.SourceNumber ?? a.ActivityDate.ToString("yyyy-MM-dd")}",
            times, unit, Round(times * unit));
    }

    private static string Describe(string label, BillableActivityRow a) =>
        a.ActivityType == "Storage"
            ? $"{label} {a.ActivityDate:dd/MM/yyyy} · {a.Quantity:0.##} {BillingLabels.Unit(a.Unit)}"
            : string.IsNullOrEmpty(a.SourceNumber) ? label : $"{label} · {a.SourceNumber}";

    public static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
