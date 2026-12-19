using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WMS.BLL.Services.Oms.Verification;

// What one rule says about one order (or one slip). Pure: no database, no clock except the one passed in.
//   Pass  - the check holds.
//   Flag  - a person should look (data missing, AI unsure, or the rule is set to only flag).
//   Fail  - the check does not hold and the rule is set to Hold / Reject.
public sealed record RuleOutcome(string Result, string Detail, decimal? ConfidencePct = null);

public sealed record RuleDef(
    Guid Id, string RuleType, string Name, string? ParamsJson, string? ConditionText, string OnFail,
    bool OnPassAutoRelease, decimal MinConfidencePct, Guid? OwnerId, Guid? ShopId, int Priority);

public sealed record SlipFacts(
    decimal? Amount, DateTime? PaidAtUtc, string? Reference, string? Bank, string? ReceiverName,
    string? ReceiverAccountMasked, decimal? ConfidencePct, bool IsDuplicate, string? DuplicateDetail, bool Unreadable);

public sealed record OrderFacts(
    decimal TotalAmount, DateTime OrderedAtUtc, string? RecipientName, string? RecipientPhone, string? AddressLine,
    string? PostalCode, string? Province, string? District, string DeliveryMethod,
    IReadOnlyList<decimal> LineQuantities, int PriorRefusals);

public sealed record ReceiverAccount(string BankCode, string AccountName, string Number);

public static class VerificationEngine
{
    public const string Pass = "Pass", Flag = "Flag", Fail = "Fail", Error = "Error";

    public static readonly string[] SlipRuleTypes = { "SlipAmountMatch", "SlipDateWithin", "SlipReceiverAccount", "SlipDuplicate" };
    public static readonly string[] OrderRuleTypes = { "AddressComplete", "HighValue", "QuantityAnomaly", "RepeatRefuser", "Custom" };
    public static readonly string[] OnFailValues = { "Flag", "Hold", "Reject" };

    public static bool IsSlipRule(string ruleType) => SlipRuleTypes.Contains(ruleType);

    public static string Label(string ruleType) => ruleType switch
    {
        "SlipAmountMatch" => "ยอดโอนตรงกับยอดออเดอร์",
        "SlipDateWithin" => "วันเวลาที่โอนอยู่ในช่วงที่รับได้",
        "SlipReceiverAccount" => "โอนเข้าบัญชีของร้าน",
        "SlipDuplicate" => "สลิปไม่ซ้ำกับที่เคยใช้",
        "AddressComplete" => "ที่อยู่ผู้รับครบ",
        "HighValue" => "ออเดอร์มูลค่าสูง",
        "QuantityAnomaly" => "จำนวนสั่งผิดปกติ",
        "RepeatRefuser" => "ผู้รับเคยปฏิเสธพัสดุ",
        "Custom" => "กฎที่เขียนเอง (AI)",
        _ => ruleType,
    };

    // Most specific scope wins per rule type: Shop > Owner > tenant-wide. Custom rules are each their own.
    public static IReadOnlyList<RuleDef> Effective(IEnumerable<RuleDef> rules, Guid ownerId, Guid shopId)
    {
        var applicable = rules.Where(r => (r.OwnerId is null || r.OwnerId == ownerId) && (r.ShopId is null || r.ShopId == shopId)).ToList();
        static int Rank(RuleDef r) => r.ShopId is not null ? 2 : r.OwnerId is not null ? 1 : 0;
        var picked = applicable.Where(r => r.RuleType != "Custom")
            .GroupBy(r => r.RuleType)
            .Select(g => g.OrderByDescending(Rank).ThenBy(r => r.Priority).First())
            .Concat(applicable.Where(r => r.RuleType == "Custom"));
        return picked.OrderBy(r => r.Priority).ThenBy(r => r.RuleType).ToList();
    }

    // ── slip rules ──────────────────────────────────────────────────────

    public static RuleOutcome CheckSlip(RuleDef rule, SlipFacts slip, OrderFacts order, IReadOnlyList<ReceiverAccount> accounts, DateTime nowUtc)
    {
        if (slip.Unreadable && rule.RuleType != "SlipDuplicate")
            return new(Flag, "อ่านสลิปไม่ได้ ให้พนักงานกรอกข้อมูลจากสลิปเอง");
        if (rule.RuleType != "SlipDuplicate" && slip.ConfidencePct is { } c && c < rule.MinConfidencePct)
            return new(Flag, $"AI อ่านสลิปได้ไม่ชัด (มั่นใจ {c:0}% ต่ำกว่าที่ตั้งไว้ {rule.MinConfidencePct:0}%)", c);

        var o = rule.RuleType switch
        {
            "SlipAmountMatch" => AmountMatch(rule, slip, order),
            "SlipDateWithin" => DateWithin(rule, slip, order, nowUtc),
            "SlipReceiverAccount" => ReceiverMatch(slip, accounts),
            "SlipDuplicate" => slip.IsDuplicate ? new(Fail, slip.DuplicateDetail ?? "สลิปนี้เคยใช้กับออเดอร์อื่นแล้ว") : new RuleOutcome(Pass, "ไม่พบสลิปซ้ำ"),
            _ => new RuleOutcome(Error, "ไม่ใช่กฎของสลิป"),
        };
        return Apply(rule, o) with { ConfidencePct = slip.ConfidencePct };
    }

    private static RuleOutcome AmountMatch(RuleDef rule, SlipFacts slip, OrderFacts order)
    {
        if (slip.Amount is not { } amt) return new(Flag, "ไม่มียอดเงินในสลิป");
        var tol = Param(rule, "toleranceBaht", 0m);
        var diff = amt - order.TotalAmount;
        if (Math.Abs(diff) <= tol) return new(Pass, $"ยอดโอน {amt:#,0.00} ตรงกับยอดออเดอร์ {order.TotalAmount:#,0.00}");
        if (diff > 0) return new(Flag, $"โอนเกิน {diff:#,0.00} บาท (โอน {amt:#,0.00} / ออเดอร์ {order.TotalAmount:#,0.00})");
        return new(Fail, $"โอนขาด {-diff:#,0.00} บาท (โอน {amt:#,0.00} / ออเดอร์ {order.TotalAmount:#,0.00})");
    }

    private static RuleOutcome DateWithin(RuleDef rule, SlipFacts slip, OrderFacts order, DateTime nowUtc)
    {
        if (slip.PaidAtUtc is not { } paid) return new(Flag, "ไม่มีวันเวลาโอนในสลิป");
        var maxAge = Param(rule, "maxAgeHours", 72m);
        var before = Param(rule, "allowBeforeOrderHours", 24m);
        var shown = paid.AddHours(7).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        if (paid > nowUtc.AddMinutes(15)) return new(Fail, $"เวลาโอน {shown} อยู่ในอนาคต");
        if (paid < order.OrderedAtUtc.AddHours((double)-before))
            return new(Fail, $"โอนเมื่อ {shown} ก่อนสั่งซื้อเกิน {before:0} ชั่วโมง");
        if ((nowUtc - paid).TotalHours > (double)maxAge)
            return new(Fail, $"โอนเมื่อ {shown} เก่ากว่า {maxAge:0} ชั่วโมง");
        return new(Pass, $"โอนเมื่อ {shown}");
    }

    private static RuleOutcome ReceiverMatch(SlipFacts slip, IReadOnlyList<ReceiverAccount> accounts)
    {
        if (accounts.Count == 0) return new(Flag, "ยังไม่ได้ตั้งบัญชีรับเงินของร้าน (หน้าตรวจสลิป > บัญชีรับเงิน)");
        if (string.IsNullOrWhiteSpace(slip.ReceiverAccountMasked)) return new(Flag, "ไม่เห็นเลขบัญชีผู้รับในสลิป");
        var visible = slip.ReceiverAccountMasked.Count(char.IsDigit);
        if (visible < 3) return new(Flag, $"เลขบัญชีผู้รับในสลิปเห็นไม่พอ ({slip.ReceiverAccountMasked})");
        var hit = accounts.FirstOrDefault(a => AccountMatches(slip.ReceiverAccountMasked, a.Number));
        return hit is not null
            ? new(Pass, $"โอนเข้า {hit.BankCode} {hit.AccountName} (ตรงกับ {slip.ReceiverAccountMasked})")
            : new(Fail, $"บัญชีผู้รับ {slip.ReceiverAccountMasked} ไม่ใช่บัญชีของร้าน");
    }

    // Slips print account numbers with hidden digits (xxx-x-x1234-x). Align both from the right and
    // require every digit that is visible to match; hidden marks (x, X, *, •) match anything.
    public static bool AccountMatches(string printed, string full)
    {
        var p = Regex.Replace(printed, @"[^0-9xX*•]", "");
        var f = Regex.Replace(full, @"\D", "");
        if (p.Length == 0 || f.Length == 0) return false;
        if (p.Length != f.Length)
        {
            // A shorter print usually drops leading hidden marks; a longer one cannot be this account.
            if (p.Length > f.Length) return false;
        }
        var digits = 0;
        for (int i = 1; i <= p.Length; i++)
        {
            var pc = p[^i];
            if (!char.IsDigit(pc)) continue;
            if (pc != f[^i]) return false;
            digits++;
        }
        return digits >= 3;
    }

    // ── order rules ─────────────────────────────────────────────────────

    public static RuleOutcome CheckOrder(RuleDef rule, OrderFacts order) => rule.RuleType switch
    {
        "AddressComplete" => Apply(rule, Address(order)),
        "HighValue" => Apply(rule, Param(rule, "thresholdBaht", 20000m) is var t && order.TotalAmount > t
            ? new(Fail, $"ยอดออเดอร์ {order.TotalAmount:#,0.00} เกิน {t:#,0} บาท")
            : new RuleOutcome(Pass, $"ยอดไม่เกิน {t:#,0} บาท")),
        "QuantityAnomaly" => Apply(rule, Quantity(rule, order)),
        "RepeatRefuser" => Apply(rule, Param(rule, "maxRefusals", 1m) is var m && order.PriorRefusals > m
            ? new(Fail, $"เบอร์ผู้รับนี้มีพัสดุตีกลับ {order.PriorRefusals} ครั้งใน {Param(rule, "lookbackDays", 180m):0} วัน")
            : new RuleOutcome(Pass, order.PriorRefusals == 0 ? "ไม่เคยมีพัสดุตีกลับ" : $"ตีกลับ {order.PriorRefusals} ครั้ง ไม่เกินที่ตั้งไว้")),
        _ => new(Error, "ไม่ใช่กฎของออเดอร์"),
    };

    private static RuleOutcome Address(OrderFacts o)
    {
        if (o.DeliveryMethod is "SelfPickup" or "PlatformLogistics") return new(Pass, "ไม่ต้องใช้ที่อยู่จัดส่งของเรา");
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.RecipientName)) missing.Add("ชื่อผู้รับ");
        var digits = new string((o.RecipientPhone ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 9 or > 10) missing.Add("เบอร์โทร");
        if (string.IsNullOrWhiteSpace(o.AddressLine)) missing.Add("บ้านเลขที่/ถนน");
        if (o.PostalCode is not { Length: 5 } pc || !pc.All(char.IsDigit)) missing.Add("รหัสไปรษณีย์");
        if (string.IsNullOrWhiteSpace(o.District)) missing.Add("อำเภอ/เขต");
        if (string.IsNullOrWhiteSpace(o.Province)) missing.Add("จังหวัด");
        return missing.Count == 0 ? new(Pass, "ที่อยู่ครบ") : new(Fail, "ที่อยู่ไม่ครบ: " + string.Join(", ", missing));
    }

    private static RuleOutcome Quantity(RuleDef rule, OrderFacts o)
    {
        var perLine = Param(rule, "maxQtyPerLine", 20m);
        var total = Param(rule, "maxTotalQty", 50m);
        var maxLine = o.LineQuantities.Count == 0 ? 0 : o.LineQuantities.Max();
        var sum = o.LineQuantities.Sum();
        if (maxLine > perLine) return new(Fail, $"มีรายการสั่ง {maxLine:#,0.##} ชิ้น เกิน {perLine:#,0} ต่อรายการ");
        if (sum > total) return new(Fail, $"รวม {sum:#,0.##} ชิ้น เกิน {total:#,0} ชิ้น");
        return new(Pass, $"รวม {sum:#,0.##} ชิ้น");
    }

    // A failed check becomes Flag when the rule only flags; Hold / Reject keep Fail.
    private static RuleOutcome Apply(RuleDef rule, RuleOutcome o) =>
        o.Result == Fail && rule.OnFail == "Flag" ? o with { Result = Flag } : o;

    // ── combining ───────────────────────────────────────────────────────

    // Order: any Fail → Failed, else any Flag/Error → Flagged, else Passed.
    public static string Overall(IEnumerable<string> results)
    {
        var list = results.ToList();
        if (list.Contains(Fail)) return "Failed";
        if (list.Contains(Flag) || list.Contains(Error)) return "Flagged";
        return "Passed";
    }

    // Slip: duplicate beats everything; unreadable next; then pass / mismatch.
    public static string SlipMatchStatus(SlipFacts slip, IReadOnlyList<(RuleDef Rule, RuleOutcome Outcome)> outcomes)
    {
        if (slip.IsDuplicate) return "Duplicate";
        if (slip.Unreadable) return "Unreadable";
        return outcomes.Count > 0 && outcomes.All(o => o.Outcome.Result == Pass) ? "Matched" : "Mismatch";
    }

    // Released without a person only when every slip rule passed and none of them asks for a person.
    public static bool AutoRelease(IReadOnlyList<(RuleDef Rule, RuleOutcome Outcome)> outcomes) =>
        outcomes.Count > 0 && outcomes.All(o => o.Outcome.Result == Pass && o.Rule.OnPassAutoRelease);

    public static decimal Param(RuleDef rule, string name, decimal fallback)
    {
        if (string.IsNullOrWhiteSpace(rule.ParamsJson)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(rule.ParamsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
                if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out d)) return d;
            }
        }
        catch (JsonException) { }
        return fallback;
    }

    // Parameters each built-in rule understands, with defaults - drives the settings form.
    public static IReadOnlyList<(string Key, string Label, decimal Default)> Params(string ruleType) => ruleType switch
    {
        "SlipAmountMatch" => new[] { ("toleranceBaht", "ยอมให้ต่างได้ (บาท)", 0m) },
        "SlipDateWithin" => new[] { ("maxAgeHours", "สลิปเก่าได้ไม่เกิน (ชั่วโมง)", 72m), ("allowBeforeOrderHours", "โอนก่อนสั่งได้ไม่เกิน (ชั่วโมง)", 24m) },
        "HighValue" => new[] { ("thresholdBaht", "ยอดเกินนี้ให้ตรวจ (บาท)", 20000m) },
        "QuantityAnomaly" => new[] { ("maxQtyPerLine", "ต่อรายการไม่เกิน (ชิ้น)", 20m), ("maxTotalQty", "รวมทั้งออเดอร์ไม่เกิน (ชิ้น)", 50m) },
        "RepeatRefuser" => new[] { ("maxRefusals", "ตีกลับได้ไม่เกิน (ครั้ง)", 1m), ("lookbackDays", "ย้อนหลัง (วัน)", 180m) },
        _ => Array.Empty<(string, string, decimal)>(),
    };

    // Rules an Owner starts with (written the first time verification runs for that Owner).
    public static IReadOnlyList<RuleDef> Defaults(Guid ownerId) => new[]
    {
        new RuleDef(Guid.NewGuid(), "SlipAmountMatch", Label("SlipAmountMatch"), "{\"toleranceBaht\":0}", null, "Hold", true, 90, ownerId, null, 10),
        new RuleDef(Guid.NewGuid(), "SlipDateWithin", Label("SlipDateWithin"), "{\"maxAgeHours\":72,\"allowBeforeOrderHours\":24}", null, "Hold", true, 90, ownerId, null, 20),
        new RuleDef(Guid.NewGuid(), "SlipReceiverAccount", Label("SlipReceiverAccount"), null, null, "Hold", true, 90, ownerId, null, 30),
        new RuleDef(Guid.NewGuid(), "SlipDuplicate", Label("SlipDuplicate"), null, null, "Reject", true, 90, ownerId, null, 40),
        new RuleDef(Guid.NewGuid(), "AddressComplete", Label("AddressComplete"), null, null, "Hold", false, 90, ownerId, null, 50),
        new RuleDef(Guid.NewGuid(), "HighValue", Label("HighValue"), "{\"thresholdBaht\":20000}", null, "Flag", false, 90, ownerId, null, 60),
        new RuleDef(Guid.NewGuid(), "QuantityAnomaly", Label("QuantityAnomaly"), "{\"maxQtyPerLine\":20,\"maxTotalQty\":50}", null, "Flag", false, 90, ownerId, null, 70),
        new RuleDef(Guid.NewGuid(), "RepeatRefuser", Label("RepeatRefuser"), "{\"maxRefusals\":1,\"lookbackDays\":180}", null, "Hold", false, 90, ownerId, null, 80),
    };

    // Sender names are stored masked: first name + first letter of the surname.
    public static string? MaskName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0].Length <= 2 ? parts[0] : parts[0][..2] + "***";
        var last = parts[^1];
        return string.Join(' ', parts[..^1]) + " " + last[..1] + "***";
    }
}
