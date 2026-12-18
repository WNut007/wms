using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Set 4: /System/Audit reads one feed = audit.ChangeLog + security.AuditLog over a date range, newest first.
// ChangeLog is already partitioned by month on OccurredAt (+ user / label / entity indexes, migrations 037/039).
// security.AuditLog only had (UserId, CreatedAt), (EventType, CreatedAt), (EntityType, EntityId, CreatedAt):
//   IX_AuditLog_CreatedAt   WHERE CreatedAt >= @from ORDER BY CreatedAt DESC (all users / all events);
//                           INCLUDE UserId + EventType so the tab counts read the index only.
[Migration(20261219100L)]
[Tags("Tenant")]
public sealed class Migration_20261219_100_AuditViewIndex : Migration
{
    public override void Up() => Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AuditLog_CreatedAt' AND object_id = OBJECT_ID('security.AuditLog'))
    CREATE INDEX [IX_AuditLog_CreatedAt] ON [security].[AuditLog] ([CreatedAt] DESC) INCLUDE ([UserId], [EventType]);");

    public override void Down() => Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AuditLog_CreatedAt' AND object_id = OBJECT_ID('security.AuditLog'))
    DROP INDEX [IX_AuditLog_CreatedAt] ON [security].[AuditLog];");
}
