using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Inbound.Docs;

// Shared check for virtual-kit component lines on PO / ASN / receipt (BOM explode). A group = lines with the
// same KitGroupNo: one kit SKU, one kit quantity, and each line's base qty = kits x QtyPerKit. The kit must be
// a virtual kit of the document's Storer. Lines without a kit pass untouched.
internal static class KitLines
{
    public static async Task CheckAsync(IDbConnection db, Guid ownerId,
        IReadOnlyList<(Guid? Kit, int? Group, decimal? KitQty, decimal? Per, Guid ProductId, decimal BaseQty)> lines, CancellationToken ct)
    {
        var kitLines = lines.Where(l => l.Kit is not null || l.Group is not null).ToList();
        if (kitLines.Count == 0) return;
        foreach (var l in kitLines)
            if (l.Kit is null || l.Group is not (> 0) || l.KitQty is not (> 0) || l.Per is not (> 0))
                throw new InvalidOperationException("ข้อมูลชุดเสมือนไม่ครบ · ลบชุดแล้วเพิ่มใหม่");
        foreach (var g in kitLines.GroupBy(l => l.Group))
        {
            var first = g.First();
            if (g.Any(l => l.Kit != first.Kit || l.KitQty != first.KitQty))
                throw new InvalidOperationException($"ชุดที่ {g.Key}: ชิ้นส่วนต้องเป็นชุดเดียวกัน จำนวนชุดเท่ากัน");
            foreach (var l in g)
                if (Math.Abs(l.BaseQty - Math.Round(l.KitQty!.Value * l.Per!.Value, 4)) > 0.0001m)
                    throw new InvalidOperationException($"ชุดที่ {g.Key}: จำนวนชิ้นส่วนต้องเท่ากับ จำนวนชุด × ต่อชุด");
        }
        var kits = kitLines.Select(l => l.Kit!.Value).Distinct().ToArray();
        var ok = await db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM master.Products WHERE Id IN @kits AND OwnerId = @ownerId AND KitType = 'Virtual'",
            new { kits, ownerId }, cancellationToken: ct));
        if (ok != kits.Length) throw new InvalidOperationException("ชุดสินค้าในรายการไม่ใช่ชุดเสมือนของเจ้าของสินค้านี้");
    }
}
