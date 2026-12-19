using Dapper;
using WMS.BLL.Services.Oms;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// The list page must seek the covering index, not scan the table: with tens of
// thousands of orders per Owner a scan is the difference between 5 ms and seconds.
// Loads 20,000 orders over two Owners and several statuses, runs the repository's
// own list query, then reads the cached plan of that statement.
[Collection("oms-db")]
public sealed class OrderListQueryPlanTests
{
    private const string Index = "IX_ChannelOrders_Owner_Status_OrderedAt";
    private readonly OmsDbFixture _db;

    public OrderListQueryPlanTests(OmsDbFixture db) => _db = db;

    [SqlFact]
    public async Task StatusTab_SeeksOwnerStatusOrderedAtIndex()
    {
        var shopA = await _db.Repos.Shops(OmsDbFixture.TenantId).EnsureOffPlatformShopAsync(_db.OwnerA, "IMPORT", null);
        var shopB = await _db.Repos.Shops(OmsDbFixture.TenantId).EnsureOffPlatformShopAsync(_db.OwnerB, "IMPORT", null);
        using (var c = _db.Open())
        {
            await c.ExecuteAsync(@"
WITH n AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT oms.ChannelOrders (OwnerId, ShopId, ChannelId, ExternalOrderId, OrderedAt, Status, RecipientName)
SELECT s.OwnerId, s.Id, s.ChannelId, CONCAT('QP-', s.ShopCode, '-', n.i),
       DATEADD(MINUTE, -n.i, '2026-12-01'),
       CASE n.i % 5 WHEN 0 THEN 'Received' WHEN 1 THEN 'Routed' WHEN 2 THEN 'InFulfillment' WHEN 3 THEN 'Shipped' ELSE 'Delivered' END,
       N'แผน'
FROM n CROSS JOIN oms.Shops s WHERE s.Id IN (@a, @b);
UPDATE STATISTICS oms.ChannelOrders WITH FULLSCAN;",
                new { a = shopA.Id, b = shopB.Id }, commandTimeout: 120);
        }

        var tabs = ChannelOrderStateMachine.Tabs;
        var page = await _db.Repos.Orders(OmsDbFixture.TenantId)
            .GetPageAsync(new ChannelOrderQuery(_db.OwnerA, Statuses: tabs["new"], PageSize: 25));
        Assert.Equal(25, page.Items.Count);
        Assert.All(page.Items, r => Assert.Equal("Received", r.Status));

        using var conn = _db.Open();
        var plans = (await conn.QueryAsync<(string Text, string Xml)>(@"
SELECT t.text, CAST(p.query_plan AS NVARCHAR(MAX))
FROM sys.dm_exec_cached_plans cp
CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) t
CROSS APPLY sys.dm_exec_query_plan(cp.plan_handle) p
WHERE t.dbid = DB_ID() AND t.text LIKE '%WITH page AS%' AND t.text LIKE '%o.Status = @status%'
  AND t.text NOT LIKE '%@search%' AND t.text NOT LIKE '%dm_exec_cached_plans%'")).ToList();

        Assert.NotEmpty(plans);
        Assert.Contains(plans, x => x.Xml.Contains($"Index=\"[{Index}]\"") && x.Xml.Contains("<SeekPredicates>"));

        // Every scan operator reads the table named in its first <Object>; none may be ChannelOrders.
        var scans = plans.Where(x => System.Text.RegularExpressions.Regex.Matches(x.Xml, "PhysicalOp=\"(Clustered Index Scan|Index Scan|Table Scan)\"")
            .Any(m => ObjectAfter(x.Xml, m.Index).Contains("Table=\"[ChannelOrders]\""))).Select(x => x.Text).ToList();
        Assert.True(scans.Count == 0, "ChannelOrders scanned by: " + string.Join("\n---\n", scans));

        // The page must come off the index already in order: no Sort feeding on the seek.
        var page1 = plans.Single(x => x.Text.Contains("WITH page AS")).Xml;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(page1, "PhysicalOp=\"Sort\""))
        {
            Assert.DoesNotContain(Index, ObjectAfter(page1, m.Index));
        }
    }

    private static string ObjectAfter(string xml, int from)
    {
        var at = xml.IndexOf("<Object ", from, StringComparison.Ordinal);
        return at < 0 ? "" : xml.Substring(at, xml.IndexOf('>', at) - at);
    }
}
