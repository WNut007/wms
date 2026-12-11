using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Carriers;

// Picks the carrier account for one parcel. Pure.
//   1. Rules, the Owner's first then the shared ones, by priority: first rule whose
//      conditions all match and whose account is usable wins.
//   2. Else the Owner's default account, then the shared default.
// A COD parcel needs an account with COD on and a remit-to (Owner / Operator).
public static class CarrierSelector
{
    public sealed record Parcel(Guid OwnerId, string? Province, string? PostalCode, decimal? WeightKg, bool IsCod);

    public static CarrierAccountRow? Pick(Parcel p, IReadOnlyList<CarrierRuleRow> rules, IReadOnlyList<CarrierAccountRow> accounts)
    {
        bool Usable(CarrierAccountRow a) => a.IsActive && (a.OwnerId is null || a.OwnerId == p.OwnerId)
            && (!p.IsCod || (a.CodEnabled && a.CodRemitTo is "Owner" or "Operator"));

        var byId = accounts.ToDictionary(a => a.Id);
        foreach (var r in rules.Where(r => r.IsActive && (r.OwnerId is null || r.OwnerId == p.OwnerId))
                     .OrderBy(r => r.OwnerId is null ? 1 : 0).ThenBy(r => r.Priority))
        {
            if (r.CarrierAccountId is not { } aid || !byId.TryGetValue(aid, out var acc) || !Usable(acc)) continue;
            if (Matches(r, p)) return acc;
        }
        return accounts.Where(a => a.IsDefault && Usable(a)).OrderBy(a => a.OwnerId is null ? 1 : 0).FirstOrDefault();
    }

    internal static bool Matches(CarrierRuleRow r, Parcel p)
    {
        if (!string.IsNullOrWhiteSpace(r.Province) && !SameProvince(r.Province, p.Province)) return false;
        if (!string.IsNullOrWhiteSpace(r.PostalCodeFrom) || !string.IsNullOrWhiteSpace(r.PostalCodeTo))
        {
            if (string.IsNullOrWhiteSpace(p.PostalCode)) return false;
            if (!string.IsNullOrWhiteSpace(r.PostalCodeFrom) && string.CompareOrdinal(p.PostalCode, r.PostalCodeFrom.Trim()) < 0) return false;
            if (!string.IsNullOrWhiteSpace(r.PostalCodeTo) && string.CompareOrdinal(p.PostalCode, r.PostalCodeTo.Trim()) > 0) return false;
        }
        if (r.WeightFromKg is not null || r.WeightToKg is not null)
        {
            if (p.WeightKg is not { } w) return false;          // weight rule needs a known weight
            if (r.WeightFromKg is { } from && w < from) return false;
            if (r.WeightToKg is { } to && w >= to) return false;  // exclusive upper bound
        }
        if (r.IsCod is { } cod && cod != p.IsCod) return false;
        return true;
    }

    // "กรุงเทพ" matches "กรุงเทพมหานคร"; "จ." prefixes ignored.
    private static bool SameProvince(string rule, string? value)
    {
        static string N(string s) => s.Trim().Replace("จังหวัด", "").Replace("จ.", "").Replace(" ", "");
        if (string.IsNullOrWhiteSpace(value)) return false;
        var a = N(rule); var b = N(value);
        return a.Length > 0 && (b.StartsWith(a, StringComparison.Ordinal) || a.StartsWith(b, StringComparison.Ordinal));
    }
}
