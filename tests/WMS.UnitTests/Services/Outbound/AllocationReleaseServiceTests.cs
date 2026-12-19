using WMS.BLL.Services.Outbound;
using Xunit;

namespace WMS.UnitTests.Services.Outbound;

public class AllocationReleaseServiceTests
{
    [Fact]
    public void Ordered5_Allocated5_DeleteOne_LeavesAllocating()
        => Assert.Equal("Allocating", AllocationReleaseService.TargetStatus(new[] { (5m, 4m, 0m) }));

    [Fact]
    public void AllLinesStillCovered_StaysAllocated()
        => Assert.Equal("Allocated", AllocationReleaseService.TargetStatus(new[] { (5m, 5m, 0m), (2m, 1m, 1m) }));

    [Fact]
    public void NothingLeft_GoesBackToOpen()
        => Assert.Equal("Open", AllocationReleaseService.TargetStatus(new[] { (5m, 0m, 0m), (3m, 0m, 0m) }));

    [Fact]
    public void OneLineShort_OtherFull_IsAllocating()
        => Assert.Equal("Allocating", AllocationReleaseService.TargetStatus(new[] { (5m, 5m, 0m), (3m, 0m, 0m) }));
}
