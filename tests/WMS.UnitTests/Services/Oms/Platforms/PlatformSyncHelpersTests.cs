using WMS.BLL.Services.Oms.Platforms;
using Xunit;

namespace WMS.UnitTests.Services.Oms.Platforms;

public class PlatformSyncHelpersTests
{
    [Fact]
    public void DedupKey_SameEventSameKey_DifferentTimeDifferentKey()
    {
        var t = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(PlatformSyncService.DedupKey("SHOPEE", "555", "OrderUpdated", "A1", t),
                     PlatformSyncService.DedupKey("SHOPEE", "555", "OrderUpdated", "A1", t));
        Assert.NotEqual(PlatformSyncService.DedupKey("SHOPEE", "555", "OrderUpdated", "A1", t),
                        PlatformSyncService.DedupKey("SHOPEE", "555", "OrderUpdated", "A1", t.AddSeconds(1)));
        Assert.True(PlatformSyncService.DedupKey("X", "Y", "Z", new string('r', 400), t).Length <= 250);
    }

    [Fact]
    public void Backoff_GrowsAndCaps()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), PlatformSyncService.Backoff(1, false));
        Assert.Equal(TimeSpan.FromMinutes(4), PlatformSyncService.Backoff(3, false));
        Assert.Equal(TimeSpan.FromMinutes(30), PlatformSyncService.Backoff(20, false));
        Assert.Equal(TimeSpan.FromMinutes(60), PlatformSyncService.Backoff(20, true));
    }

    [Theory]
    [InlineData("แขวงสีลม", "สีลม")]
    [InlineData("ตำบล สุเทพ", "สุเทพ")]
    [InlineData(" Bang Rak ", "bangrak")]
    [InlineData("", null)]
    public void Normalise_StripsThaiAreaPrefixes(string input, string? expected) =>
        Assert.Equal(expected, PlatformOrderIngestor.Normalise(input));
}
