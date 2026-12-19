using Dapper;
using WMS.DAL.Common;
using Xunit;

namespace WMS.UnitTests.DAL;

public class CatchAllTests
{
    private const string Where = @"WHERE (@status IS NULL OR h.Status = @status)
  AND (@ownerId IS NULL OR h.OwnerId = @ownerId)
  AND (@search IS NULL OR h.No LIKE @like OR EXISTS (SELECT 1 FROM x WHERE x.Id = h.Id AND (x.A = 'a(' OR x.B = @like)))";

    [Fact]
    public void NullFilters_BecomeTrue()
    {
        var sql = CatchAll.Prune(Where, new { status = (string?)null, ownerId = (Guid?)null, search = (string?)null });
        Assert.Equal("WHERE 1 = 1\n  AND 1 = 1\n  AND 1 = 1", sql.Replace("\r", ""));
    }

    [Fact]
    public void SetFilters_KeepOnlyTheirPredicate()
    {
        var sql = CatchAll.Prune(Where, new { status = new DbString { Value = "Open", IsAnsi = true }, ownerId = Guid.NewGuid(), search = "x" });
        Assert.Contains("(h.Status = @status)", sql);
        Assert.Contains("(h.OwnerId = @ownerId)", sql);
        Assert.Contains("(h.No LIKE @like OR EXISTS (SELECT 1 FROM x WHERE x.Id = h.Id AND (x.A = 'a(' OR x.B = @like)))", sql);
        Assert.DoesNotContain("IS NULL OR", sql);
    }

    [Fact]
    public void AnsiDbStringWithNullValue_CountsAsNull()
    {
        var sql = CatchAll.Prune("WHERE (@status IS NULL OR s = @status)", new { status = SqlParam.Ansi(null) });
        Assert.Equal("WHERE 1 = 1", sql);
    }

    [Fact]
    public void OtherParenthesesAreUntouched()
    {
        const string s = "WHERE (@a = 1 OR (b IS NULL OR c = @c)) AND (@d IS NULL OR d = @d)";
        Assert.Equal("WHERE (@a = 1 OR (b IS NULL OR c = @c)) AND 1 = 1", CatchAll.Prune(s, new { a = 1 }));
    }
}
