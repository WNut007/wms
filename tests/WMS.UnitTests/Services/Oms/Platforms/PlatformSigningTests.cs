using WMS.BLL.Services.Oms.Platforms;
using Xunit;

namespace WMS.UnitTests.Services.Oms.Platforms;

public class PlatformSigningTests
{
    [Fact]
    public void HmacSha256Hex_MatchesKnownVector()
    {
        // RFC-style reference vector (Wikipedia HMAC example).
        Assert.Equal("f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8",
            PlatformSigning.HmacSha256Hex("key", "The quick brown fox jumps over the lazy dog"));
        Assert.Equal("F7BC83F430538424B13298E6AA6FB143EF4D59A14946175997479DBC2D1A3CD8",
            PlatformSigning.HmacSha256Hex("key", "The quick brown fox jumps over the lazy dog", upper: true));
    }

    [Fact]
    public void Shopee_ConcatenatesPartnerPathTimestampTokenShop()
    {
        var expected = PlatformSigning.HmacSha256Hex("pk", "2001/api/v2/order/get_order_list1700000000tok123");
        Assert.Equal(expected, PlatformSigning.Shopee("pk", "2001", "/api/v2/order/get_order_list", 1700000000, "tok", "123"));
        Assert.Equal(PlatformSigning.HmacSha256Hex("pk", "2001/api/v2/auth/token/get1700000000"),
            PlatformSigning.Shopee("pk", "2001", "/api/v2/auth/token/get", 1700000000));
    }

    [Fact]
    public void Lazada_SortsParams_SkipsSign_UpperHex()
    {
        var p = new Dictionary<string, string> { ["timestamp"] = "1", ["app_key"] = "k", ["sign"] = "x", ["access_token"] = "t" };
        var sig = PlatformSigning.Lazada("s", "/orders/get", p);
        Assert.Equal(PlatformSigning.HmacSha256Hex("s", "/orders/getaccess_tokentapp_keyktimestamp1", upper: true), sig);
        Assert.Equal(sig.ToUpperInvariant(), sig);
    }

    [Fact]
    public void TikTok_WrapsWithSecret_SkipsSignAndAccessToken_AppendsBody()
    {
        var q = new Dictionary<string, string> { ["shop_cipher"] = "c", ["app_key"] = "k", ["timestamp"] = "9", ["access_token"] = "t", ["sign"] = "x" };
        var sig = PlatformSigning.TikTok("s", "/order/202309/orders/search", q, "{\"a\":1}");
        Assert.Equal(PlatformSigning.HmacSha256Hex("s", "s/order/202309/orders/searchapp_keykshop_cipherctimestamp9{\"a\":1}s"), sig);
    }

    [Fact]
    public void FixedTimeEquals_IgnoresCaseAndWhitespace_RejectsEmpty()
    {
        Assert.True(PlatformSigning.FixedTimeEquals("ABcd", " abcd "));
        Assert.False(PlatformSigning.FixedTimeEquals("abcd", "abce"));
        Assert.False(PlatformSigning.FixedTimeEquals("abcd", null));
        Assert.False(PlatformSigning.FixedTimeEquals("", ""));
    }
}
