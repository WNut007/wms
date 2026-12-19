using System.Security.Cryptography;
using System.Text;

namespace WMS.BLL.Services.Oms.Platforms;

// Request + webhook signatures, as each platform documents them. Pure
// functions so the unit tests can pin them.
public static class PlatformSigning
{
    public static string HmacSha256Hex(string key, string message, bool upper = false)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(message));
        var hex = Convert.ToHexString(hash);
        return upper ? hex : hex.ToLowerInvariant();
    }

    // Shopee Open Platform v2: partner_id + api path + timestamp [+ access_token + shop_id].
    public static string Shopee(string partnerKey, string partnerId, string path, long timestamp,
        string? accessToken = null, string? shopId = null) =>
        HmacSha256Hex(partnerKey, partnerId + path + timestamp + (accessToken ?? "") + (shopId ?? ""));

    // Shopee push: HMAC-SHA256(partner key, callback url + '|' + raw body) in the Authorization header.
    public static string ShopeePush(string partnerKey, string callbackUrl, string body) =>
        HmacSha256Hex(partnerKey, callbackUrl + "|" + body);

    // Lazada Open Platform: api path + every parameter (sorted by name) as name+value; upper-case hex.
    public static string Lazada(string appSecret, string apiPath, IReadOnlyDictionary<string, string> parameters)
    {
        var sb = new StringBuilder(apiPath);
        foreach (var (k, v) in parameters.Where(p => p.Key != "sign").OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append(k).Append(v);
        return HmacSha256Hex(appSecret, sb.ToString(), upper: true);
    }

    // TikTok Shop (API version 202309): secret + path + sorted params (minus sign
    // and access_token) + body + secret, HMAC-SHA256 keyed with the secret.
    public static string TikTok(string appSecret, string path, IReadOnlyDictionary<string, string> query, string? body)
    {
        var sb = new StringBuilder(appSecret).Append(path);
        foreach (var (k, v) in query.Where(p => p.Key is not ("sign" or "access_token")).OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append(k).Append(v);
        sb.Append(body ?? "").Append(appSecret);
        return HmacSha256Hex(appSecret, sb.ToString());
    }

    // Lazada and TikTok push: HMAC-SHA256(app secret, app key + raw body) in the Authorization header.
    public static string AppKeyBodyPush(string appSecret, string appKey, string body) =>
        HmacSha256Hex(appSecret, appKey + body);

    public static bool FixedTimeEquals(string? expected, string? actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual)) return false;
        var a = Encoding.ASCII.GetBytes(expected.Trim().ToLowerInvariant());
        var b = Encoding.ASCII.GetBytes(actual.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
