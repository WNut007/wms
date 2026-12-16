using System.Text;

namespace WMS.Api.Data;

// Opaque cursors: base64url of a small text payload. Clients must treat them as opaque.
public static class Cursor
{
    public static string Encode(string raw) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string? Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        try
        {
            var s = cursor.Replace('-', '+').Replace('_', '/');
            s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(s));
        }
        catch (FormatException) { return null; }
    }

    // keyset (ChangedAt, Id)
    public static string Keyset(DateTime at, Guid id) => Encode($"k|{at.Ticks}|{id:N}");

    public static bool TryKeyset(string? cursor, out DateTime at, out Guid id)
    {
        at = default; id = default;
        var p = Decode(cursor)?.Split('|');
        if (p is not { Length: 3 } || p[0] != "k" || !long.TryParse(p[1], out var ticks) || !Guid.TryParse(p[2], out id)) return false;
        at = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    public static string Offset(int skip) => Encode($"o|{skip}");

    public static bool TryOffset(string? cursor, out int skip)
    {
        skip = 0;
        var p = Decode(cursor)?.Split('|');
        return p is { Length: 2 } && p[0] == "o" && int.TryParse(p[1], out skip) && skip >= 0;
    }
}
