using System.Globalization;
using WMS.Common.Auditing;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Master;

namespace WMS.BLL.Services.Inventory;

// Phase 1 lot attributes. Which lot fields a receipt must capture depends on the
// product's lot attribute template (master.InventoryPolicies: Owner+Product > Product >
// Owner > tenant default).
public interface ILotAttributeRulesService
{
    // Fields to show on receive screens (Hidden excluded), in display order.
    Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(
        Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct = default);

    // Template that applies (code null = none) + its visible fields, 2 queries.
    Task<(string? Code, IReadOnlyList<LotAttributeFieldRow> Fields)> GetTemplateAsync(
        Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct = default);

    // Throws LotAttributeValidationException listing every Required field that is empty
    // and every value that doesn't fit its type (Number / Date / List).
    Task EnsureValidAsync(
        Guid tenantId, Guid ownerId, Guid productId, LotAttributeValues values, CancellationToken ct = default);

    // Stock status at lot level. Reason is required for anything but Active and is stored
    // on the lot + in the audit trail.
    Task<bool> SetLotStatusAsync(
        Guid tenantId, Guid lotId, string status, string? reason, Guid? userId, CancellationToken ct = default);
}

public sealed class LotAttributeValidationException : ArgumentException
{
    public IReadOnlyList<string> Problems { get; }
    public LotAttributeValidationException(IReadOnlyList<string> problems)
        : base("Lot attributes: " + string.Join("; ", problems)) => Problems = problems;
}

public sealed class LotAttributeRulesService : ILotAttributeRulesService
{
    private readonly IInventoryPolicyRepositoryFactory _policies;
    private readonly ILotAttributeRepositoryFactory _templates;
    private readonly ILotRepositoryFactory _lots;

    public LotAttributeRulesService(
        IInventoryPolicyRepositoryFactory policies,
        ILotAttributeRepositoryFactory templates,
        ILotRepositoryFactory lots)
    {
        _policies = policies;
        _templates = templates;
        _lots = lots;
    }

    public async Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(
        Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct = default)
    {
        var policy = await _policies.For(tenantId).ResolveAsync(ownerId, productId, ct);
        if (policy.LotAttributeTemplateId is not { } templateId) return Array.Empty<LotAttributeFieldRow>();
        return await _templates.For(tenantId).GetFieldsAsync(templateId, ct);
    }

    public async Task<(string? Code, IReadOnlyList<LotAttributeFieldRow> Fields)> GetTemplateAsync(
        Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct = default)
    {
        var policy = await _policies.For(tenantId).ResolveAsync(ownerId, productId, ct);
        if (policy.LotAttributeTemplateId is not { } templateId) return (null, Array.Empty<LotAttributeFieldRow>());
        var t = await _templates.For(tenantId).GetTemplateAsync(templateId, ct);
        return t is null ? (null, Array.Empty<LotAttributeFieldRow>()) : (t.Code, t.Fields.Where(f => f.Mode != "Hidden").ToList());
    }

    public async Task EnsureValidAsync(
        Guid tenantId, Guid ownerId, Guid productId, LotAttributeValues values, CancellationToken ct = default)
    {
        var fields = await GetFieldsAsync(tenantId, ownerId, productId, ct);
        var problems = Validate(fields, values);
        if (problems.Count > 0) throw new LotAttributeValidationException(problems);
    }

    // Pure — unit tested.
    public static IReadOnlyList<string> Validate(IEnumerable<LotAttributeFieldRow> fields, LotAttributeValues values)
    {
        var problems = new List<string>();
        foreach (var f in fields)
        {
            var v = values.Get(f.FieldKey);
            if (string.IsNullOrWhiteSpace(v))
            {
                if (f.Mode == "Required") problems.Add($"{f.Label} is required");
                continue;
            }
            if (f.MaxLength is { } max && v.Trim().Length > max)
                problems.Add($"{f.Label} is longer than {max} characters");
            if (!string.IsNullOrEmpty(f.Pattern) && !MatchesPattern(v.Trim(), f.Pattern))
                problems.Add($"{f.Label} must match {f.Pattern}");
            switch (f.DataType)
            {
                case "Number" when !decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out _):
                    problems.Add($"{f.Label} must be a number");
                    break;
                case "Date" when !DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _):
                    problems.Add($"{f.Label} must be a date (yyyy-MM-dd)");
                    break;
                case "List" when !string.IsNullOrEmpty(f.ListValues)
                                 && !f.ListValues.Split('|', StringSplitOptions.TrimEntries).Contains(v.Trim(), StringComparer.OrdinalIgnoreCase):
                    problems.Add($"{f.Label} must be one of: {f.ListValues.Replace("|", ", ")}");
                    break;
            }
        }
        if (values.ExpiryDate is { } exp && values.ManufactureDate is { } mfg && exp < mfg)
            problems.Add("Expiry date cannot be before manufacture date");
        return problems;
    }

    // Pattern mask (template setup): Y M D N = digit, A = letter, # = letter or digit, anything else literal.
    // e.g. YYMM-NNN matches 2703-001. Same rule as patOk() in wms-receipt.js on the receive screen.
    public static bool MatchesPattern(string value, string pattern)
    {
        if (value.Length != pattern.Length) return false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var p = pattern[i]; var c = value[i];
            var ok = p switch
            {
                'Y' or 'M' or 'D' or 'N' => char.IsAsciiDigit(c),
                'A' => char.IsAsciiLetter(c),
                '#' => char.IsAsciiLetterOrDigit(c),
                _ => c == p,
            };
            if (!ok) return false;
        }
        return true;
    }

    public async Task<bool> SetLotStatusAsync(
        Guid tenantId, Guid lotId, string status, string? reason, Guid? userId, CancellationToken ct = default)
    {
        if (!LotStatuses.All.Contains(status))
            throw new ArgumentException($"Unknown lot status '{status}'.", nameof(status));
        if (status != LotStatuses.Active && string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required to put a lot on hold / quarantine / expired.", nameof(reason));

        using var _ = AuditScope.WithReason(reason);
        return await _lots.For(tenantId).SetStatusAsync(lotId, status, reason?.Trim(), userId, ct);
    }
}
