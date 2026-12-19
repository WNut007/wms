using System.Globalization;
using System.Text.RegularExpressions;

namespace WMS.BLL.Services.Layout;

/// <summary>Input shape of one rack run (a straight row of racks). Metres, degrees.</summary>
public sealed record RackRunSpec(
    string Aisle,
    decimal StartX,
    decimal StartY,
    int Direction,          // 0 = north (+Y), 90 = east (+X), 180 = south, 270 = west
    int RackFrom,
    int RackStep,           // 1, or 2 for odd/even sides of an aisle
    int RackCount,
    decimal RackWidthM,
    decimal DepthM,
    int LevelCount,
    decimal LevelHeightM,
    decimal BaseZ,
    int PositionsPerLevel,
    string CodePattern);

/// <summary>One generated slot = one location.</summary>
public sealed record RackSlot(
    string Code,
    string Aisle,
    int Rack,
    int Level,
    int Position,
    decimal X,
    decimal Y,
    decimal Z,
    int Rotation,
    decimal LengthCm,
    decimal WidthCm,
    decimal HeightCm);

/// <summary>
/// Pure geometry + naming for rack runs. Each rack is split into
/// PositionsPerLevel slots per level; the slot centre sits half the depth
/// to the right of the run line. Code tokens: {A..} aisle, {R..} rack,
/// {L..} level, {P..} position; the token length is the zero-pad width
/// (e.g. {AA}-{RR}-{LL}-{PP} -> 03-12-04-02).
/// </summary>
public static class RackRunGenerator
{
    public const string DefaultPattern = "{AA}-{RR}-{LL}-{PP}";
    public const int MaxCodeLength = 20;

    private static readonly Regex Token = new(@"\{(A+|R+|L+|P+)\}", RegexOptions.Compiled);

    public static IReadOnlyList<string> Validate(RackRunSpec s)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(s.Aisle)) e.Add("ต้องระบุ Aisle");
        if (s.Direction is not (0 or 90 or 180 or 270)) e.Add("ทิศทางต้องเป็น 0, 90, 180 หรือ 270");
        if (s.RackFrom < 0) e.Add("เลขชั้นวางเริ่มต้นต้องไม่ติดลบ");
        if (s.RackStep is not (1 or 2)) e.Add("ระยะเลขชั้นวางต้องเป็น 1 หรือ 2");
        if (s.RackCount is < 1 or > 500) e.Add("จำนวนชั้นวางต้องอยู่ระหว่าง 1–500");
        if (s.LevelCount is < 1 or > 30) e.Add("จำนวนชั้นต้องอยู่ระหว่าง 1–30");
        if (s.PositionsPerLevel is < 1 or > 20) e.Add("จำนวนช่องต่อชั้นต้องอยู่ระหว่าง 1–20");
        if (s.RackWidthM <= 0 || s.DepthM <= 0 || s.LevelHeightM <= 0) e.Add("ขนาดต้องมากกว่า 0");
        var pattern = string.IsNullOrWhiteSpace(s.CodePattern) ? DefaultPattern : s.CodePattern;
        var tokens = Token.Matches(pattern).Select(m => m.Groups[1].Value[0]).ToList();
        foreach (var need in new[] { 'R', 'L', 'P' })
            if (!tokens.Contains(need)) e.Add($"รูปแบบรหัสต้องมี {{{need}…}}");
        if (e.Count == 0)
        {
            var lastRack = s.RackFrom + (s.RackCount - 1) * s.RackStep;
            var sample = Code(pattern, s.Aisle, lastRack, s.LevelCount, s.PositionsPerLevel);
            if (sample.Length > MaxCodeLength) e.Add($"รหัสยาวเกิน {MaxCodeLength} ตัว ({sample})");
            var rTok = Token.Matches(pattern).First(m => m.Groups[1].Value[0] == 'R').Groups[1].Value.Length;
            if (lastRack.ToString(CultureInfo.InvariantCulture).Length > rTok)
                e.Add($"เลขชั้นวาง {lastRack} ยาวเกินช่อง {{{new string('R', rTok)}}}");
        }
        return e;
    }

    public static string Code(string pattern, string aisle, int rack, int level, int position) =>
        Token.Replace(pattern, m =>
        {
            var t = m.Groups[1].Value;
            return t[0] switch
            {
                'A' => int.TryParse(aisle, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
                        ? a.ToString(new string('0', t.Length), CultureInfo.InvariantCulture)
                        : aisle.Trim().ToUpperInvariant().PadLeft(t.Length, '0'),
                'R' => rack.ToString(new string('0', t.Length), CultureInfo.InvariantCulture),
                'L' => level.ToString(new string('0', t.Length), CultureInfo.InvariantCulture),
                _ => position.ToString(new string('0', t.Length), CultureInfo.InvariantCulture),
            };
        });

    public static IReadOnlyList<RackSlot> Generate(RackRunSpec s)
    {
        var errors = Validate(s);
        if (errors.Count > 0) throw new ArgumentException(string.Join("; ", errors));

        var pattern = string.IsNullOrWhiteSpace(s.CodePattern) ? DefaultPattern : s.CodePattern;
        var rad = s.Direction * Math.PI / 180.0;
        // along-run unit vector u and right-hand perpendicular r
        var ux = Math.Round(Math.Sin(rad), 6);
        var uy = Math.Round(Math.Cos(rad), 6);
        var rx = uy;
        var ry = -ux;
        var w = (double)s.RackWidthM;
        var d = (double)s.DepthM;
        var slotW = w / s.PositionsPerLevel;

        var list = new List<RackSlot>(s.RackCount * s.LevelCount * s.PositionsPerLevel);
        for (var i = 0; i < s.RackCount; i++)
        {
            var rack = s.RackFrom + i * s.RackStep;
            for (var p = 1; p <= s.PositionsPerLevel; p++)
            {
                var along = i * w + (p - 0.5) * slotW;
                var x = (double)s.StartX + ux * along + rx * d / 2;
                var y = (double)s.StartY + uy * along + ry * d / 2;
                for (var l = 1; l <= s.LevelCount; l++)
                {
                    var z = (double)s.BaseZ + (l - 1) * (double)s.LevelHeightM;
                    list.Add(new RackSlot(
                        Code(pattern, s.Aisle, rack, l, p),
                        s.Aisle.Trim().ToUpperInvariant(),
                        rack, l, p,
                        R3(x), R3(y), R3(z),
                        s.Direction,
                        R3(slotW * 100), R3(d * 100), R3((double)s.LevelHeightM * 100)));
                }
            }
        }
        return list;
    }

    private static decimal R3(double v) => Math.Round((decimal)v, 3);
}
