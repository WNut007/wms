using System.Text;
using WMS.Web.Services.Oms;
using Xunit;

namespace WMS.IntegrationTests.Oms;

public class RemittanceFileParserTests
{
    private static RemittanceFileParser.Result Csv(string text) =>
        RemittanceFileParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(text)), "s.csv");

    [Fact]
    public void FindsColumnsByHeaderName_AnyOrder()
    {
        var r = Csv("Date,COD Amount,Tracking No\n2026-12-01,\"1,250.00\",TH001\n2026-12-01,80,TH002\n");
        Assert.Empty(r.Errors);
        Assert.Equal(new[] { ("TH001", 1250m), ("TH002", 80m) }, r.Lines.Select(l => (l.TrackingNumber, l.Amount)));
    }

    [Fact]
    public void ThaiHeaders()
    {
        var r = Csv("เลขพัสดุ,ยอดเงิน\nKEX1,99.5\n");
        Assert.Equal(99.5m, Assert.Single(r.Lines).Amount);
    }

    [Fact]
    public void NoHeader_UsesColumnsAB_KeepsFirstRow()
    {
        var r = Csv("TH9,10\nTH10,20\n");
        Assert.Equal(2, r.Lines.Count);
    }

    [Fact]
    public void BadRows_Reported_DuplicatesSkipped()
    {
        var r = Csv("tracking,amount\nTH1,abc\n,5\nTH2,5\nTH2,5\n\n");
        Assert.Single(r.Lines);
        Assert.Equal(3, r.Errors.Count);
    }
}
