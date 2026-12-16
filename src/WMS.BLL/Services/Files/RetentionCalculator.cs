namespace WMS.BLL.Services.Files;

public sealed record RetentionDays(int? ColdAfterDays, int? DeleteAfterDays);

public static class RetentionCalculator
{
    // Owner row > tenant default row > catalog default. Legal minimum always applied.
    public static RetentionDays Resolve(FileClassInfo cls, RetentionDays? tenantDefault, RetentionDays? ownerPolicy)
    {
        var p = ownerPolicy ?? tenantDefault ?? new RetentionDays(cls.ColdAfterDays, cls.DeleteAfterDays);
        var delete = p.DeleteAfterDays;
        if (cls.MinKeepDays is { } min && delete is { } d && d < min) delete = min;
        var cold = p.ColdAfterDays;
        if (cold is { } c && delete is { } dd && c >= dd) cold = null;   // deleted before it would move
        return new RetentionDays(cold, delete);
    }

    public static (DateTime? MoveToColdAt, DateTime? RetainUntil) Dates(DateTime capturedAt, RetentionDays r) =>
        (r.ColdAfterDays is { } c ? capturedAt.AddDays(c) : null,
         r.DeleteAfterDays is { } d ? capturedAt.AddDays(d) : null);

    // Validation for the settings grid. Returns null when OK, else a Thai message.
    public static string? Validate(FileClassInfo cls, int? coldAfterDays, int? deleteAfterDays)
    {
        if (coldAfterDays is < 1 or > 36500) return "จำนวนวันก่อนย้ายต้องอยู่ระหว่าง 1–36,500";
        if (deleteAfterDays is < 1 or > 36500) return "จำนวนวันก่อนลบต้องอยู่ระหว่าง 1–36,500";
        if (coldAfterDays is { } c && deleteAfterDays is { } d && d < c) return "วันลบต้องไม่น้อยกว่าวันย้ายไป Cold";
        if (cls.MinKeepDays is { } min && (deleteAfterDays is null ? false : deleteAfterDays < min))
            return $"{cls.LabelTh} ต้องเก็บอย่างน้อย {min:N0} วันตามกฎหมาย";
        return null;
    }
}
