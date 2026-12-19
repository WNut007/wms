using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text;
using WMS.DAL.Repositories.Oms;
using E = WMS.BLL.Services.Oms.Verification.VerificationEngine;

namespace WMS.BLL.Services.Oms.Verification;

// Order rules: address, value, quantity, repeat refusers, and the shop's own conditions (AI).
public sealed partial class VerificationService
{
    public const int OrdersPerRun = 200, SlipsPerRun = 20;

    public async Task<OrderCheckResult?> CheckIfNeededAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default)
    {
        var facts = await _repos.Verification(tenantId).GetOrderFactsAsync(ownerId, orderId, ct);
        if (facts is null || facts.VerificationStatus != "NotChecked") return null;
        return await CheckOrderAsync(tenantId, ownerId, orderId, userId, ct);
    }

    public async Task<OrderCheckResult?> CheckOrderAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        var order = await repo.GetOrderFactsAsync(ownerId, orderId, ct) ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status is not ("Received" or "OnHold")) return null;

        var rules = E.Effective((await EnsureRulesAsync(repo, ownerId, userId, ct)).Where(r => r.IsActive).Select(ToDef), ownerId, order.ShopId)
            .Where(r => !E.IsSlipRule(r.RuleType)).ToList();
        var lines = await repo.GetLinesAsync(ownerId, orderId, ct);
        var refusalRule = rules.FirstOrDefault(r => r.RuleType == "RepeatRefuser");
        var refusals = refusalRule is null ? 0
            : await repo.CountPriorRefusalsAsync(ownerId, orderId, order.RecipientPhone, (int)E.Param(refusalRule, "lookbackDays", 180m), ct);
        var facts = await OrderFactsAsync(repo, order, refusals, ct, lines);

        var outcomes = new List<(RuleDef Rule, RuleOutcome Outcome, string? Model)>();
        foreach (var r in rules)
        {
            if (r.RuleType != "Custom")
            {
                outcomes.Add((r, E.CheckOrder(r, facts), null));
                continue;
            }
            // Without the AI a custom rule is skipped (no row) rather than flagging every order.
            if (!_ai.IsEnabled || string.IsNullOrWhiteSpace(r.ConditionText)) continue;
            try
            {
                var j = await _ai.JudgeAsync(r.ConditionText, Summary(order, lines), ct);
                RuleOutcome o = j.ConfidencePct < r.MinConfidencePct
                    ? new(E.Flag, $"AI ไม่แน่ใจ ({j.ConfidencePct:0}%): {j.Reason}", j.ConfidencePct)
                    : j.Holds ? new(E.Pass, j.Reason, j.ConfidencePct)
                    : new(r.OnFail == "Flag" ? E.Flag : E.Fail, j.Reason, j.ConfidencePct);
                outcomes.Add((r, o, j.Model));
            }
            catch (VerificationAiException e)
            {
                outcomes.Add((r, new RuleOutcome(E.Error, e.Message), _ai.ModelName));
            }
        }

        var overall = E.Overall(outcomes.Select(o => o.Outcome.Result));
        var fails = outcomes.Where(o => o.Outcome.Result == E.Fail).ToList();
        string? detail = fails.Count == 0 ? null : string.Join(" · ", fails.Select(f => f.Outcome.Detail));
        var held = false;
        using (var scope = Scope())
        {
            await repo.InsertResultsAsync(orderId, outcomes.Select(o =>
                new NewVerificationResult(o.Rule.Id, null, o.Outcome.Result, o.Outcome.Detail, o.Outcome.ConfidencePct, o.Model)).ToList(), ct);
            await repo.SetVerificationStatusAsync(ownerId, orderId, overall, ct);
            if (detail is not null)
                held = await repo.HoldAsync(ownerId, orderId, HoldFlag, detail, userId, ct) || order.Status == "OnHold";
            scope.Complete();
        }
        if (detail is not null) _orders.InvalidateCounts(tenantId, ownerId);
        return new OrderCheckResult(overall, held, detail, outcomes.Select(o => Line(o.Rule, o.Outcome)).ToList());
    }

    // A person looked and accepts the order as it is.
    public async Task ClearOrderFlagAsync(Guid tenantId, Guid ownerId, Guid orderId, string note, Guid? userId, CancellationToken ct = default)
    {
        var text = Clean(note, 500);
        if (text is null || text.Length < 3) throw new VerificationException("ระบุเหตุผลอย่างน้อย 3 ตัวอักษร");
        var repo = _repos.Verification(tenantId);
        _ = await repo.GetOrderFactsAsync(ownerId, orderId, ct) ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        using (var scope = Scope())
        {
            await repo.OverrideResultsAsync(ownerId, orderId, null, text, userId, ct);
            await repo.SetVerificationStatusAsync(ownerId, orderId, "Passed", ct);
            await repo.ResolveHoldAsync(ownerId, orderId, HoldFlag, "ตรวจแล้วผ่าน: " + text, userId, ct);
            scope.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
    }

    public async Task<VerifyRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        var repo = _repos.Verification(tenantId);
        int read = 0, checkedCount = 0, held = 0;
        if (_ai.IsEnabled)
        {
            foreach (var s in await repo.GetUnreadSlipsAsync(SlipsPerRun, ct))
            {
                try { if (await ReadSlipAsync(tenantId, s.OwnerId, s.SlipId, ct) is not null) read++; }
                catch (Exception e) when (e is not OperationCanceledException) { _logger.LogWarning(e, "Reading slip {SlipId} failed", s.SlipId); }
            }
        }
        foreach (var o in await repo.GetUncheckedOrdersAsync(OrdersPerRun, ct))
        {
            try
            {
                var r = await CheckOrderAsync(tenantId, o.OwnerId, o.OrderId, null, ct);
                if (r is null) continue;
                checkedCount++;
                if (r.Detail is not null) held++;
            }
            catch (Exception e) when (e is not OperationCanceledException) { _logger.LogWarning(e, "Checking order {OrderId} failed", o.OrderId); }
        }
        return new VerifyRunResult(read, checkedCount, held);
    }

    private static Task<OrderFacts> OrderFactsAsync(IVerificationRepository repo, OrderVerifyFactsRow o, int refusals, CancellationToken ct,
        IReadOnlyList<VerifyLineRow>? lines = null) =>
        Task.FromResult(new OrderFacts(o.TotalAmount, o.OrderedAt, o.RecipientName, o.RecipientPhone, o.AddressLine, o.PostalCode, o.Province,
            o.District, o.DeliveryMethod, (lines ?? Array.Empty<VerifyLineRow>()).Select(l => l.Quantity).ToList(), refusals));

    // What the AI sees for a custom rule: no buyer name, phone or street address.
    private static string Summary(OrderVerifyFactsRow o, IReadOnlyList<VerifyLineRow> lines)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine($"Total: {o.TotalAmount.ToString("0.00", inv)} THB; payment: {o.PaymentMethod}; delivery: {o.DeliveryMethod}");
        sb.AppendLine($"Ordered at (UTC): {o.OrderedAt.ToString("yyyy-MM-dd HH:mm", inv)}; province: {o.Province ?? "-"}; postal code: {o.PostalCode ?? "-"}");
        foreach (var l in lines)
            sb.AppendLine($"- {l.SellerSku ?? "-"} | {l.ItemName} | qty {l.Quantity.ToString("0.##", inv)} | {l.UnitPrice.ToString("0.00", inv)} each");
        if (!string.IsNullOrWhiteSpace(o.BuyerNote)) sb.AppendLine("Buyer note: " + o.BuyerNote);
        return sb.ToString();
    }
}
