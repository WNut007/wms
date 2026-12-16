using System.Net;
using WMS.Api.Data;
using WMS.Api.Infrastructure;
using WMS.Integration.Data;
using WMS.Integration.Keys;
using Xunit;

namespace WMS.UnitTests.PublicApi;

public class ApiKeyCodecTests
{
    [Theory]
    [InlineData("live")]
    [InlineData("test")]
    public void Generate_RoundTrips_ThroughParseAndHash(string env)
    {
        var k = ApiKeyCodec.Generate(env);
        Assert.StartsWith($"sk_{env}_", k.FullKey);
        var p = ApiKeyCodec.TryParse(k.FullKey);
        Assert.NotNull(p);
        Assert.Equal(env, p!.Environment);
        Assert.Equal(k.KeyId, p.KeyId);
        Assert.True(ApiKeyCodec.Matches(p.Secret, k.SecretHash));
        Assert.Equal(p.Secret[^4..], k.Last4);
    }

    [Fact]
    public void Generate_RejectsUnknownEnvironment() =>
        Assert.Throws<ArgumentException>(() => ApiKeyCodec.Generate("prod"));

    [Fact]
    public void Generate_IsRandom() =>
        Assert.NotEqual(ApiKeyCodec.Generate("live").FullKey, ApiKeyCodec.Generate("live").FullKey);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer abc")]
    [InlineData("wk_live_abcdefghijkl_abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("sk_prod_abcdefghijkl_abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("sk_live_short_abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("sk_live_abcdefghijkl_tooShort")]
    public void TryParse_RejectsMalformed(string? raw) => Assert.Null(ApiKeyCodec.TryParse(raw));

    [Fact]
    public void Matches_FalseForOtherSecret()
    {
        var a = ApiKeyCodec.Generate("live");
        var b = ApiKeyCodec.TryParse(ApiKeyCodec.Generate("live").FullKey)!;
        Assert.False(ApiKeyCodec.Matches(b.Secret, a.SecretHash));
        Assert.False(ApiKeyCodec.Matches(b.Secret, new byte[5]));
    }

    [Fact]
    public void Masked_ShowsOnlyLast4() =>
        Assert.Equal("sk_test_abc_••••wxyz", ApiKeyCodec.Masked("test", "abc", "wxyz"));
}

public class ApiScopesTests
{
    [Fact]
    public void Normalize_DropsUnknown_Dedupes_Sorts() =>
        Assert.Equal("wms:inventory:read wms:products:read",
            ApiScopes.Normalize(new[] { " wms:products:read", "wms:inventory:read", "wms:products:read", "admin:all" }));

    [Fact]
    public void Normalize_NullIsEmpty() => Assert.Equal("", ApiScopes.Normalize(null));

    [Fact]
    public void Parse_SplitsStoredValue() =>
        Assert.Equal(new[] { "a", "b" }, ApiScopes.Parse("a  b"));
}

public class IpRulesTests
{
    [Theory]
    [InlineData("10.0.0.1 10.0.0.1, 192.168.1.0/24", "10.0.0.1 192.168.1.0/24")]
    [InlineData("  ", null)]
    [InlineData("2001:db8::/32", "2001:db8::/32")]
    public void NormalizeIps_Valid(string raw, string? expected)
    {
        Assert.Equal(expected, ApiClientRepository.NormalizeIps(raw, out var bad));
        Assert.Null(bad);
    }

    [Theory]
    [InlineData("10.0.0.1 nope", "nope")]
    [InlineData("10.0.0.0/99", "10.0.0.0/99")]
    public void NormalizeIps_ReportsBadEntry(string raw, string bad)
    {
        Assert.Null(ApiClientRepository.NormalizeIps(raw, out var b));
        Assert.Equal(bad, b);
    }

    [Fact]
    public void Allowlist_EmptyAllowsAll() => Assert.True(IpAllowlist.Allows(Array.Empty<string>(), IPAddress.Parse("8.8.8.8")));

    [Theory]
    [InlineData("203.0.113.9", true)]
    [InlineData("::ffff:203.0.113.9", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("10.2.0.1", false)]
    [InlineData("8.8.8.8", false)]
    public void Allowlist_MatchesAddressesAndRanges(string ip, bool ok) =>
        Assert.Equal(ok, IpAllowlist.Allows(new[] { "203.0.113.9", "10.1.0.0/16" }, IPAddress.Parse(ip)));

    [Fact]
    public void Allowlist_NullIpRejectedWhenListSet() => Assert.False(IpAllowlist.Allows(new[] { "1.1.1.1" }, null));
}

public class ClientRateLimiterTests
{
    [Fact]
    public void BlocksOverLimit_ThenResetsNextMinute()
    {
        var now = new DateTime(2026, 12, 16, 10, 0, 50, DateTimeKind.Utc);
        var rl = new ClientRateLimiter(() => now);
        var c = Guid.NewGuid();
        Assert.True(rl.Hit(c, 2).Allowed);
        var second = rl.Hit(c, 2);
        Assert.True(second.Allowed);
        Assert.Equal(0, second.Remaining);
        Assert.Equal(10, second.ResetSeconds);
        Assert.False(rl.Hit(c, 2).Allowed);
        Assert.True(rl.Hit(Guid.NewGuid(), 2).Allowed); // other client unaffected
        now = now.AddSeconds(15);
        Assert.True(rl.Hit(c, 2).Allowed);
    }
}

public class CursorTests
{
    [Fact]
    public void Keyset_RoundTrips_WithFullTickPrecision()
    {
        var at = new DateTime(2026, 12, 16, 18, 13, 7, DateTimeKind.Utc).AddTicks(7244911);
        var id = Guid.NewGuid();
        Assert.True(Cursor.TryKeyset(Cursor.Keyset(at, id), out var a, out var i));
        Assert.Equal(at.Ticks, a.Ticks);
        Assert.Equal(id, i);
    }

    [Fact]
    public void Offset_RoundTrips() { Assert.True(Cursor.TryOffset(Cursor.Offset(400), out var s)); Assert.Equal(400, s); }

    [Theory]
    [InlineData(null)]
    [InlineData("!!!")]
    [InlineData("bzEw")] // "o10" without separator
    public void Garbage_IsRejected(string? c)
    {
        Assert.False(Cursor.TryKeyset(c, out _, out _));
        Assert.False(Cursor.TryOffset(c, out _));
    }

    [Fact]
    public void KeysetCursor_IsNotAnOffsetCursor() =>
        Assert.False(Cursor.TryOffset(Cursor.Keyset(DateTime.UtcNow, Guid.NewGuid()), out _));
}
