using WMS.BLL.Services.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.UnitTests.Services.Oms;

public class ChannelOrderStateMachineTests
{
    [Theory]
    [InlineData(S.Received, S.OnHold)]
    [InlineData(S.Received, S.Cancelled)]
    [InlineData(S.OnHold, S.Received)]
    [InlineData(S.Routed, S.CancelRequested)]
    [InlineData(S.InFulfillment, S.Shipped)]
    [InlineData(S.Shipped, S.ReturnRequested)]
    [InlineData(S.CancelRequested, S.Cancelled)]
    [InlineData(S.ReturnRequested, S.Returned)]
    [InlineData(S.ReturnRequested, S.Shipped)]
    public void CanMove_AllowedMoves(string from, string to) => Assert.True(ChannelOrderStateMachine.CanMove(from, to));

    [Theory]
    [InlineData(S.Shipped, S.Cancelled)]
    [InlineData(S.Cancelled, S.Received)]
    [InlineData(S.Returned, S.Shipped)]
    [InlineData(S.Routed, S.Cancelled)]
    [InlineData(S.Received, S.Shipped)]
    [InlineData(S.Received, S.Received)]
    [InlineData("Bogus", S.Received)]
    public void CanMove_RejectedMoves(string from, string to) => Assert.False(ChannelOrderStateMachine.CanMove(from, to));

    [Fact]
    public void EveryStatus_HasAnEntry_AndTerminalsHaveNoExits()
    {
        foreach (var s in S.All)
        {
            var exits = ChannelOrderStateMachine.AllowedFrom(s);
            Assert.Equal(ChannelOrderStateMachine.IsTerminal(s), exits.Count == 0);
            Assert.All(exits, x => Assert.Contains(x, S.All));
        }
    }

    [Fact]
    public void Tabs_CoverEveryStatusExactlyOnce()
    {
        var covered = ChannelOrderStateMachine.Tabs.Values.SelectMany(v => v).ToList();
        Assert.Equal(S.All.OrderBy(x => x), covered.OrderBy(x => x));
    }

    [Theory]
    [InlineData(S.Received, true)]
    [InlineData(S.OnHold, true)]
    [InlineData(S.Routed, false)]
    [InlineData(S.InFulfillment, false)]
    public void CanCancelDirectly_OnlyBeforeRouting(string status, bool expected) =>
        Assert.Equal(expected, ChannelOrderStateMachine.CanCancelDirectly(status));

    [Fact]
    public void EnsureMove_Throws_OnIllegalMove() =>
        Assert.Throws<InvalidOperationException>(() => ChannelOrderStateMachine.EnsureMove(S.Delivered, S.Cancelled));
}
