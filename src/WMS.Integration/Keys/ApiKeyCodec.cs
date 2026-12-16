using System.Security.Cryptography;
using System.Text;

namespace WMS.Integration.Keys;

// Key format (ADR-022):  sk_<env>_<keyId>_<secret>
//   env    live | test (test keys only work on sandbox-api.shipcodehub.com)
//   keyId  12 chars [a-z0-9], public, stored as is, used to find the tenant
//   secret 32 chars base62, never stored: only SHA-256(secret) + its last 4 chars
// e.g. sk_live_k7p2m9x4q1ab_Gx3...  The underscores split cleanly because neither part contains one.
public static class ApiKeyCodec
{
    public const string Prefix = "sk";
    private const string IdChars = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const string SecretChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    public const int KeyIdLength = 12;
    public const int SecretLength = 32;

    public sealed record NewKey(string FullKey, string KeyId, byte[] SecretHash, string Last4, string Environment);
    public sealed record ParsedKey(string Environment, string KeyId, string Secret);

    public static NewKey Generate(string environment)
    {
        if (environment is not ("live" or "test")) throw new ArgumentException("environment must be live or test", nameof(environment));
        var keyId = Random(IdChars, KeyIdLength);
        var secret = Random(SecretChars, SecretLength);
        return new NewKey($"{Prefix}_{environment}_{keyId}_{secret}", keyId, Hash(secret), secret[^4..], environment);
    }

    public static ParsedKey? TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var p = raw.Trim().Split('_');
        if (p.Length != 4 || p[0] != Prefix || p[1] is not ("live" or "test")) return null;
        if (p[2].Length != KeyIdLength || !p[2].All(c => IdChars.Contains(c))) return null;
        if (p[3].Length != SecretLength || !p[3].All(c => SecretChars.Contains(c))) return null;
        return new ParsedKey(p[1], p[2], p[3]);
    }

    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    public static bool Matches(string secret, byte[] storedHash) =>
        storedHash.Length == 32 && CryptographicOperations.FixedTimeEquals(Hash(secret), storedHash);

    // What the UI shows after the key is created: sk_live_k7p2m9x4q1ab_••••3xQz
    public static string Masked(string environment, string keyId, string last4) => $"{Prefix}_{environment}_{keyId}_••••{last4}";

    private static string Random(string alphabet, int length)
    {
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++) sb.Append(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
        return sb.ToString();
    }
}
