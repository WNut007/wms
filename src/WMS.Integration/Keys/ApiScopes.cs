namespace WMS.Integration.Keys;

// Product-prefixed scopes (ADR-022 §3): one key can carry WMS + OMS + QMS + TMS rights.
// Available = the endpoints exist today; the rest can be granted ahead of time and start
// working when their phase ships (the screen marks them "เร็วๆ นี้").
public static class ApiScopes
{
    public sealed record Scope(string Code, string Group, string Label, bool Available);

    public const string ProductsRead = "wms:products:read";
    public const string ProductsWrite = "wms:products:write";
    public const string InboundRead = "wms:inbound:read";
    public const string InboundWrite = "wms:inbound:write";
    public const string OutboundRead = "wms:outbound:read";
    public const string OutboundWrite = "wms:outbound:write";
    public const string InventoryRead = "wms:inventory:read";
    public const string InventoryAdjust = "wms:inventory:adjust";
    public const string InventoryTransfer = "wms:inventory:transfer";
    public const string EventsRead = "wms:events:read";

    public static readonly IReadOnlyList<Scope> All = new[]
    {
        new Scope(ProductsRead, "สินค้า", "อ่านสินค้า / บาร์โค้ด / Pack Key", true),
        new Scope(ProductsWrite, "สินค้า", "เพิ่ม / แก้สินค้า", true),
        new Scope(InventoryRead, "คงคลัง", "ดูยอดสต็อก", true),
        new Scope(InventoryAdjust, "คงคลัง", "ขอปรับยอด (เข้าคิวอนุมัติ)", false),
        new Scope(InventoryTransfer, "คงคลัง", "โอนย้ายระหว่างคลัง", false),
        new Scope(InboundRead, "ขาเข้า", "ดู ASN / ใบรับ", false),
        new Scope(InboundWrite, "ขาเข้า", "สร้าง / แก้ / ยกเลิก ASN", false),
        new Scope(OutboundRead, "ขาออก", "ดูออเดอร์ / สถานะ / เลขพัสดุ", false),
        new Scope(OutboundWrite, "ขาออก", "สร้าง / แก้ / ยกเลิก / พักออเดอร์", false),
        new Scope(EventsRead, "เหตุการณ์", "ดึงเหตุการณ์ (แทน webhook)", false),
    };

    private static readonly HashSet<string> Known = All.Select(s => s.Code).ToHashSet(StringComparer.Ordinal);

    public static bool IsKnown(string code) => Known.Contains(code);

    // Stored space-separated, sorted, de-duplicated; unknown codes are dropped.
    public static string Normalize(IEnumerable<string>? codes) =>
        string.Join(' ', (codes ?? Array.Empty<string>()).Select(c => c.Trim()).Where(IsKnown).Distinct().OrderBy(c => c, StringComparer.Ordinal));

    public static IReadOnlyList<string> Parse(string? stored) =>
        string.IsNullOrWhiteSpace(stored) ? Array.Empty<string>() : stored.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
