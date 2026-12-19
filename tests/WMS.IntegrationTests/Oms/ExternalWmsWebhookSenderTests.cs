using System.Net;
using WMS.Web.Services.Oms.External;
using Xunit;

namespace WMS.IntegrationTests.Oms;

public class ExternalWmsWebhookSenderTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]   // cloud metadata
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    public void IsPublic_RefusesPrivateLoopbackAndLinkLocal(string address, bool expected) =>
        Assert.Equal(expected, ExternalWmsWebhookSender.IsPublic(IPAddress.Parse(address)));
}
