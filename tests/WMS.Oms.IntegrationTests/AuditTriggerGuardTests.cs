using Dapper;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Guard: a migration that adds a column to an audited table must re-run audit.usp_EnableAudit
// (and, for Mode = 'Fields', add the column to audit.AuditConfig.Fields when it should be logged).
// Otherwise the trigger keeps its old column list and changes to the new column never reach
// audit.ChangeLog. Same column rules as usp_EnableAudit; a column counts as covered when the
// trigger tests UPDATE([Col]).
[Collection("oms-db")]
public sealed class AuditTriggerGuardTests
{
    private readonly OmsDbFixture _db;
    public AuditTriggerGuardTests(OmsDbFixture db) => _db = db;

    [SqlFact]
    public void EveryAuditedColumn_IsInItsTrigger()
    {
        using var c = _db.Open();
        var missing = c.Query<string>(@"
SELECT OBJECT_SCHEMA_NAME(tr.parent_id) + '.' + OBJECT_NAME(tr.parent_id) + '.' + col.name
FROM sys.triggers tr
JOIN sys.sql_modules m ON m.object_id = tr.object_id
LEFT JOIN audit.AuditConfig a ON OBJECT_ID(a.TableName) = tr.parent_id
JOIN sys.columns col ON col.object_id = tr.parent_id
JOIN sys.types t ON t.user_type_id = col.user_type_id
WHERE tr.name = 'TR_' + OBJECT_NAME(tr.parent_id) + '_Audit' AND COALESCE(a.Mode, 'All') <> 'Off'
  AND col.is_computed = 0
  AND t.name NOT IN ('varbinary','image','timestamp','xml','geography','geometry')
  AND col.name NOT IN ('Id','UpdatedAt','UpdatedBy','Version','RowVersion','LastMovementAt','LastLoginAt','LastLoginIp','CreatedAt','CreatedBy')
  AND (COALESCE(a.Mode, 'All') = 'All' OR col.name IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(a.Fields, ',')))
  AND CHARINDEX('UPDATE(' + QUOTENAME(col.name) + ')', m.definition) = 0
ORDER BY 1").ToList();

        Assert.True(missing.Count == 0,
            "Audit triggers miss these columns (add a migration that re-runs audit.usp_EnableAudit): " + string.Join(", ", missing));
    }

    [SqlFact]
    public void LotCriteria_IsAuditedOnOrderLines()
    {
        using var c = _db.Open();
        var fields = c.Query<string>(
            "SELECT Fields FROM audit.AuditConfig WHERE TableName IN ('outbound.SalesOrderLines', 'oms.ChannelOrderLines')").ToList();
        Assert.Equal(2, fields.Count);
        Assert.All(fields, f => Assert.Contains("LotCriteria", f));
    }
}
