using System.Text.Json;
using WMS.DAL.Repositories.Oms;
using E = WMS.BLL.Services.Oms.Verification.VerificationEngine;

namespace WMS.BLL.Services.Oms.Verification;

// Rules and receiving accounts for one Owner.
public sealed partial class VerificationService
{
    public static readonly string[] BankCodes =
        { "KBANK", "SCB", "BBL", "KTB", "BAY", "TTB", "GSB", "BAAC", "KKP", "CIMBT", "UOBT", "LHB", "TISCO", "PROMPTPAY", "OTHER" };

    public async Task<IReadOnlyList<VerificationRuleRow>> GetRulesAsync(Guid tenantId, Guid ownerId, Guid? userId, CancellationToken ct = default) =>
        await EnsureRulesAsync(_repos.Verification(tenantId), ownerId, userId, ct);

    private static async Task<IReadOnlyList<VerificationRuleRow>> EnsureRulesAsync(IVerificationRepository repo, Guid ownerId, Guid? userId, CancellationToken ct)
    {
        var rules = await repo.GetRulesAsync(ownerId, ct);
        if (rules.Any(r => r.OwnerId == ownerId)) return rules;
        var defaults = E.Defaults(ownerId).Select(d => new NewVerificationRule(d.Id, d.OwnerId, d.ShopId, d.Name, d.RuleType, d.ParamsJson,
            d.ConditionText, d.OnFail, d.OnPassAutoRelease, d.MinConfidencePct, d.Priority)).ToList();
        await repo.InsertDefaultRulesAsync(ownerId, defaults, userId, ct);
        return await repo.GetRulesAsync(ownerId, ct);
    }

    public async Task SaveRuleAsync(Guid tenantId, Guid ownerId, VerificationRuleUpdate rule, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        var current = (await repo.GetRulesAsync(ownerId, ct)).FirstOrDefault(r => r.Id == rule.Id && r.OwnerId == ownerId)
            ?? throw new VerificationException("ไม่พบกฎนี้ (กฎกลางของระบบแก้จากหน้านี้ไม่ได้)");
        var name = Clean(rule.Name, 200) ?? throw new VerificationException("ตั้งชื่อกฎ");
        if (!E.OnFailValues.Contains(rule.OnFail)) throw new VerificationException("เลือกว่าตรวจไม่ผ่านแล้วทำอะไร");
        if (rule.MinConfidencePct is < 50 or > 100) throw new VerificationException("ความมั่นใจขั้นต่ำต้องอยู่ระหว่าง 50–100%");
        string? condition = null;
        if (current.RuleType == "Custom")
        {
            condition = Clean(rule.ConditionText, 2000);
            if (condition is null || condition.Length < 10) throw new VerificationException("เขียนเงื่อนไขอย่างน้อย 10 ตัวอักษร");
        }
        var json = NormaliseParams(current.RuleType, rule.ParamsJson);
        if (!await repo.UpdateRuleAsync(ownerId, rule with { Name = name, ParamsJson = json, ConditionText = condition }, userId, ct))
            throw new VerificationException("กฎนี้ถูกแก้ไปแล้ว โหลดหน้าใหม่");
    }

    public async Task AddCustomRuleAsync(Guid tenantId, Guid ownerId, string name, string condition, string onFail, Guid? userId, CancellationToken ct = default)
    {
        var n = Clean(name, 200) ?? throw new VerificationException("ตั้งชื่อกฎ");
        var c = Clean(condition, 2000);
        if (c is null || c.Length < 10) throw new VerificationException("เขียนเงื่อนไขอย่างน้อย 10 ตัวอักษร");
        if (!E.OnFailValues.Contains(onFail)) throw new VerificationException("เลือกว่าตรวจไม่ผ่านแล้วทำอะไร");
        var repo = _repos.Verification(tenantId);
        await EnsureRulesAsync(repo, ownerId, userId, ct);
        await repo.AddRuleAsync(new NewVerificationRule(Guid.NewGuid(), ownerId, null, n, "Custom", null, c, onFail, false, 80, 200), userId, ct);
    }

    public async Task AddAccountAsync(Guid tenantId, Guid ownerId, string bankCode, string accountName, string accountNumber, Guid? userId,
        CancellationToken ct = default)
    {
        if (!BankCodes.Contains(bankCode)) throw new VerificationException("เลือกธนาคาร");
        var name = Clean(accountName, 200) ?? throw new VerificationException("กรอกชื่อบัญชี");
        var digits = new string((accountNumber ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 10 or > 15) throw new VerificationException("เลขบัญชี / พร้อมเพย์ต้องมี 10–15 หลัก");
        var repo = _repos.Verification(tenantId);
        var existing = await repo.GetAccountsAsync(ownerId, activeOnly: false, ct);
        foreach (var a in existing)
        {
            string number;
            try { number = _secrets.Unprotect(a.AccountNumberEncrypted); } catch { continue; }
            if (number == digits) throw new VerificationException("มีบัญชีนี้อยู่แล้ว");
        }
        await repo.AddAccountAsync(ownerId, bankCode, name, _secrets.Protect(digits), digits[^4..], userId, ct);
    }

    // Keeps only the parameters the rule type understands, as numbers.
    private static string? NormaliseParams(string ruleType, string? json)
    {
        var defs = E.Params(ruleType);
        if (defs.Count == 0) return null;
        var probe = new RuleDef(Guid.Empty, ruleType, "", json, null, "Flag", false, 90, null, null, 0);
        var values = new Dictionary<string, decimal>();
        foreach (var (key, label, def) in defs)
        {
            var v = E.Param(probe, key, def);
            if (v < 0 || v > 100_000_000) throw new VerificationException($"{label}: ค่าไม่ถูกต้อง");
            values[key] = v;
        }
        return JsonSerializer.Serialize(values);
    }
}
