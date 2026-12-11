using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

// Query-string state of the order list. Bound from GET; every link the grid
// renders (tabs, sort, pager) is built from a copy of this with one field changed.
public sealed class OmsOrderListQuery
{
    public string Tab { get; set; } = "all";
    public string? Q { get; set; }
    public string? Channel { get; set; }
    public string? Pay { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string Sort { get; set; } = "od";       // od = newest, oa = oldest, sb = ship-by
    public int Size { get; set; } = 25;
    public string? After { get; set; }
    public string? Before { get; set; }
    public int Start { get; set; } = 1;            // 1-based index of the first row on screen
    public Guid? Open { get; set; }                // order whose panel is open

    public OmsOrderListQuery With(Action<OmsOrderListQuery> change)
    {
        var c = (OmsOrderListQuery)MemberwiseClone();
        change(c);
        return c;
    }

    public object Route() => new { tab = Tab, q = Q, channel = Channel, pay = Pay, from = From?.ToString("yyyy-MM-dd"), to = To?.ToString("yyyy-MM-dd"), sort = Sort, size = Size, after = After, before = Before, start = Start };

    public static string Encode(ChannelOrderCursor c) => $"{c.SortValue.Ticks}.{c.Id:N}";

    public static ChannelOrderCursor? Decode(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var parts = s.Split('.');
        return parts.Length == 2 && long.TryParse(parts[0], out var ticks) && ticks is >= 0 and <= 3155378975999999999
            && Guid.TryParse(parts[1], out var id) ? new ChannelOrderCursor(new DateTime(ticks), id) : null;
    }
}

public sealed class OmsOrderListViewModel
{
    public required LookupItem Owner { get; init; }
    public required OmsOrderListQuery Query { get; init; }
    public required ChannelOrderPage Page { get; init; }
    public required IReadOnlyDictionary<string, int> Counts { get; init; }
    public IReadOnlyList<LookupItem> Channels { get; init; } = Array.Empty<LookupItem>();
}

public static class OmsText
{
    public static readonly (string Key, string Label)[] Tabs =
    {
        ("all", "ทั้งหมด"), ("new", "ใหม่"), ("hold", "ค้างตรวจสอบ"), ("wip", "กำลังดำเนินการ"),
        ("ship", "จัดส่งแล้ว"), ("cancel", "ยกเลิก"), ("ret", "คืน"),
    };

    public static (string Label, string Kind) Status(string status) => status switch
    {
        "Received" => ("ใหม่", "info"),
        "OnHold" => ("ค้างตรวจสอบ", "error"),
        "Routed" => ("ส่งเข้าคลังแล้ว", "warn"),
        "InFulfillment" => ("อยู่ในคลัง", "warn"),
        "PartiallyShipped" => ("ส่งบางส่วน", "warn"),
        "Shipped" => ("จัดส่งแล้ว", "ok"),
        "Delivered" => ("ถึงผู้รับแล้ว", "ok"),
        "CancelRequested" => ("ขอยกเลิก", "error"),
        "Cancelled" => ("ยกเลิกแล้ว", "mute"),
        "ReturnRequested" => ("ขอคืน", "warn"),
        "Returned" => ("คืนแล้ว", "mute"),
        _ => (status, "mute"),
    };

    public static (string Label, string Kind) Payment(string method, string status) => method switch
    {
        "COD" => ("COD", "warn"),
        "Transfer" => status switch
        {
            "Verified" => ("โอนแล้ว", "ok"),
            "Verifying" => ("กำลังตรวจสลิป", "info"),
            "Rejected" => ("สลิปไม่ผ่าน", "error"),
            _ => ("รอสลิป", "warn"),
        },
        _ => ("ชำระแล้ว", "ok"),
    };

    public static string Hold(string reason) => reason switch
    {
        "InvalidAddress" => "ที่อยู่ไม่ครบ",
        "UnmappedSku" => "SKU ยังไม่จับคู่",
        "InsufficientStock" => "สต็อกไม่พอ",
        "PaymentUnverified" => "ยังไม่ยืนยันการชำระ",
        "CodLimitExceeded" => "COD เกินวงเงิน",
        "DuplicateSuspect" => "อาจซ้ำ",
        "ManualHold" => "พักโดยผู้ใช้",
        "AiFlagged" => "ระบบตรวจพบจุดผิดปกติ",
        "SplitNotAllowed" => "ต้องแยกส่ง แต่ร้านไม่รับ",
        "AwaitingSplitDecision" => "รอตัดสินใจแยกส่ง",
        _ => reason,
    };

    // oms.FulfillmentOrders.Status → Thai label + chip kind.
    public static (string Label, string Kind) Parcel(string status, string labelStatus) => status switch
    {
        "Created" => labelStatus switch
        {
            "Requested" => ("กำลังขอใบปะหน้า", "info"),
            "Failed" => ("ขอใบปะหน้าไม่สำเร็จ", "error"),
            _ => ("สร้างพัสดุแล้ว", ""),
        },
        "LabelReady" => ("ใบปะหน้าพร้อม", "info"),
        "HandedOver" => ("ส่งให้ขนส่งแล้ว", "info"),
        "InTransit" => ("กำลังขนส่ง", "info"),
        "Delivered" => ("ถึงผู้รับ", "ok"),
        "Returning" => ("กำลังตีกลับ", "warn"),
        "ReturnedToSender" => ("ตีกลับถึงผู้ส่ง", "warn"),
        "Lost" => ("พัสดุสูญหาย", "error"),
        "Cancelled" => ("ยกเลิกพัสดุ", "error"),
        _ => (status, ""),
    };

    public static (string Label, string Kind) Shop(string status, string? credential) => status switch
    {
        "Paused" => ("พักการดึงออเดอร์", "warn"),
        "Disconnected" => ("ยกเลิกการเชื่อมต่อ", ""),
        "ReauthRequired" => ("ต้องเชื่อมต่อใหม่", "error"),
        "PendingAuth" => ("รอยืนยันสิทธิ์", "warn"),
        "Active" when credential == "RefreshFailed" => ("ต่ออายุสิทธิ์ไม่สำเร็จ", "warn"),
        "Active" => ("เชื่อมต่ออยู่", "ok"),
        _ => (status, ""),
    };

    public static (string Label, string Kind) StockPush(string status, bool syncEnabled, string mapping) => (status, syncEnabled, mapping) switch
    {
        (_, _, not "Mapped") => ("ยังไม่จับคู่ SKU", "warn"),
        (_, false, _) => ("ปิดการส่ง", ""),
        ("Ok", _, _) => ("ส่งแล้ว", "ok"),
        ("Failed", _, _) => ("ส่งไม่สำเร็จ", "error"),
        ("BlockedByPlatform", _, _) => ("แพลตฟอร์มไม่รับ", "error"),
        ("Blackout", _, _) => ("รอช่วงปิดปรับปรุง", "warn"),
        _ => ("ยังไม่เคยส่ง", ""),
    };

    public static string StockTrigger(string trigger) => trigger switch
    {
        "Event" => "สต็อกเปลี่ยน",
        "FullSync" => "ส่งซ้ำรายวัน",
        "PreBlackout" => "ก่อนช่วงปิดระบบ",
        "PostBlackout" => "หลังช่วงปิดระบบ",
        "Manual" => "สั่งส่งเอง",
        _ => trigger,
    };

    public static (string Label, string Kind) Fulfillment(string status) => status switch
    {
        "Pending" => ("รอส่งเข้าคลัง", "warn"),
        "SentToWms" => ("คลังรับแล้ว", "info"),
        "Allocated" => ("จองสต็อกแล้ว", "info"),
        "Picking" => ("กำลังหยิบ", "info"),
        "Packed" => ("แพ็กแล้ว", "info"),
        "ReadyToShip" => ("พร้อมส่ง", "info"),
        "Shipped" => ("ส่งแล้ว", "ok"),
        "Delivered" => ("ถึงผู้รับ", "ok"),
        "Cancelled" => ("ยกเลิกในคลัง", "error"),
        "CancelRequested" => ("ขอยกเลิก รอคลัง", "warn"),
        "Returned" => ("ตีกลับ", "mute"),
        _ => (status, ""),
    };

    // oms.FulfillmentOrders.WmsCancelResult → what the warehouse answered to a cancel request.
    public static string? CancelResult(string? result) => result switch
    {
        "Stopped" => "คลังหยุดงานแล้ว",
        "ReturnedToStock" => "คืนของเข้าที่แล้ว",
        "AlreadyShipped" => "ส่งไปก่อนแล้ว ยกเลิกไม่ทัน",
        "Refused" => "คลังส่งต่อ ไม่ยกเลิก",
        _ => null,
    };

    // "ภายใน 3 ชม." / "พรุ่งนี้" / "เลยกำหนด" relative to now (UTC in DB, Bangkok on screen).
    public static (string Text, bool Hot) ShipBy(DateTime? deadlineUtc, DateTime nowUtc)
    {
        if (deadlineUtc is null) return ("—", false);
        var left = deadlineUtc.Value - nowUtc;
        if (left < TimeSpan.Zero) return ("เลยกำหนด", true);
        if (left < TimeSpan.FromHours(24)) return ($"{Math.Max(1, (int)Math.Ceiling(left.TotalHours))} ชม.", left < TimeSpan.FromHours(6));
        var days = (Local(deadlineUtc.Value).Date - Local(nowUtc).Date).Days;
        return (days == 1 ? "พรุ่งนี้" : $"{days} วัน", false);
    }

    public static readonly TimeZoneInfo Bangkok = FindBangkok();

    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Bangkok);

    public static string Time(DateTime utc) => Local(utc).ToString("dd/MM HH:mm");

    private static TimeZoneInfo FindBangkok()
    {
        foreach (var id in new[] { "Asia/Bangkok", "SE Asia Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { }
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "ICT", "ICT");
    }
}
