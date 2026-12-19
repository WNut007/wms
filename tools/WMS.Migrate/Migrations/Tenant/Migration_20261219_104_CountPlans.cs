using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Stock group: real /Inventory/Counts (plan -> count -> recount -> approve) on the existing counts.CycleCounts.
//   CycleCounts: Planned status (plan saved, no snapshot yet), CountType loc|sku|abc|random + Scope text, Blind,
//     recount tolerance (RecountPct % of system qty, at least RecountMinQty pieces), DueDate, Round (1 first count, 2 recount).
//   CycleCountLines: who counted (CountedBy/At), recount (RecountQuantity/By/At, NeedsRecount). Final qty = recount ?? count.
// Indexes: list by warehouse reads IX_CycleCounts_Warehouse (WarehouseId, StartedAt) - INCLUDE Status/DueDate added so the
// card counts + list need no lookups; lines by session use IX_CycleCountLines_CycleCount; the scan app's "recount only"
// list is the same seek filtered in memory (a session is at most a few thousand lines).
[Migration(20261219104L)]
[Tags("Tenant")]
public sealed class Migration_20261219_104_CountPlans : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE counts.CycleCounts ADD
    CountType    VARCHAR(10)   NOT NULL CONSTRAINT DF_CycleCounts_CountType DEFAULT ('loc'),
    Scope        NVARCHAR(200) NULL,
    Blind        BIT           NOT NULL CONSTRAINT DF_CycleCounts_Blind DEFAULT (1),
    RecountPct   DECIMAL(5,2)  NOT NULL CONSTRAINT DF_CycleCounts_RecountPct DEFAULT (2),
    RecountMinQty DECIMAL(18,4) NOT NULL CONSTRAINT DF_CycleCounts_RecountMin DEFAULT (1),
    DueDate      DATE          NULL,
    [Round]      TINYINT       NOT NULL CONSTRAINT DF_CycleCounts_Round DEFAULT (1);");
        Execute.Sql(@"
ALTER TABLE counts.CycleCounts ADD CONSTRAINT CK_CycleCounts_CountType CHECK (CountType IN ('loc','sku','abc','random'));
ALTER TABLE counts.CycleCounts DROP CONSTRAINT CK_CycleCounts_Status;
ALTER TABLE counts.CycleCounts ADD CONSTRAINT CK_CycleCounts_Status CHECK (Status IN ('Planned','Counting','Review','Applied','Cancelled'));
ALTER TABLE counts.CycleCounts DROP CONSTRAINT CK_CycleCounts_AuditMatchesStatus;
ALTER TABLE counts.CycleCounts ADD CONSTRAINT CK_CycleCounts_AuditMatchesStatus CHECK (
    (Status IN ('Planned','Counting') AND CountedAt IS NULL AND ReviewedAt IS NULL AND AppliedAt IS NULL AND CancelledAt IS NULL)
 OR (Status = 'Review'    AND CountedAt IS NOT NULL AND ReviewedAt IS NULL AND AppliedAt IS NULL AND CancelledAt IS NULL)
 OR (Status = 'Applied'   AND CountedAt IS NOT NULL AND ReviewedAt IS NOT NULL AND AppliedAt IS NOT NULL AND CancelledAt IS NULL)
 OR (Status = 'Cancelled' AND CancelledAt IS NOT NULL AND AppliedAt IS NULL));");
        Execute.Sql(@"
ALTER TABLE counts.CycleCountLines ADD
    CountedBy       UNIQUEIDENTIFIER NULL CONSTRAINT FK_CycleCountLines_CountedBy REFERENCES security.Users(Id),
    CountedAt       DATETIME2        NULL,
    RecountQuantity DECIMAL(18,4)    NULL,
    RecountBy       UNIQUEIDENTIFIER NULL CONSTRAINT FK_CycleCountLines_RecountBy REFERENCES security.Users(Id),
    RecountAt       DATETIME2        NULL,
    NeedsRecount    BIT              NOT NULL CONSTRAINT DF_CycleCountLines_NeedsRecount DEFAULT (0);");
        Execute.Sql(@"
ALTER TABLE counts.CycleCountLines ADD CONSTRAINT CK_CycleCountLines_RecountQty_NonNegative CHECK (RecountQuantity IS NULL OR RecountQuantity >= 0);
DROP INDEX IX_CycleCounts_Warehouse ON counts.CycleCounts;
CREATE INDEX IX_CycleCounts_Warehouse ON counts.CycleCounts (WarehouseId, StartedAt DESC) INCLUDE (Status, DueDate, CountType);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX IX_CycleCounts_Warehouse ON counts.CycleCounts;
CREATE INDEX IX_CycleCounts_Warehouse ON counts.CycleCounts (WarehouseId, StartedAt DESC);
ALTER TABLE counts.CycleCountLines DROP CONSTRAINT CK_CycleCountLines_RecountQty_NonNegative, FK_CycleCountLines_CountedBy, FK_CycleCountLines_RecountBy, DF_CycleCountLines_NeedsRecount;
ALTER TABLE counts.CycleCountLines DROP COLUMN CountedBy, CountedAt, RecountQuantity, RecountBy, RecountAt, NeedsRecount;
DELETE FROM counts.CycleCounts WHERE Status = 'Planned';
ALTER TABLE counts.CycleCounts DROP CONSTRAINT CK_CycleCounts_AuditMatchesStatus, CK_CycleCounts_Status, CK_CycleCounts_CountType,
    DF_CycleCounts_CountType, DF_CycleCounts_Blind, DF_CycleCounts_RecountPct, DF_CycleCounts_RecountMin, DF_CycleCounts_Round;
ALTER TABLE counts.CycleCounts DROP COLUMN CountType, Scope, Blind, RecountPct, RecountMinQty, DueDate, [Round];
ALTER TABLE counts.CycleCounts ADD CONSTRAINT CK_CycleCounts_Status CHECK (Status IN ('Counting','Review','Applied','Cancelled'));
ALTER TABLE counts.CycleCounts ADD CONSTRAINT CK_CycleCounts_AuditMatchesStatus CHECK (
    (Status = 'Counting'  AND CountedAt IS NULL AND ReviewedAt IS NULL AND AppliedAt IS NULL AND CancelledAt IS NULL)
 OR (Status = 'Review'    AND CountedAt IS NOT NULL AND ReviewedAt IS NULL AND AppliedAt IS NULL AND CancelledAt IS NULL)
 OR (Status = 'Applied'   AND CountedAt IS NOT NULL AND ReviewedAt IS NOT NULL AND AppliedAt IS NOT NULL AND CancelledAt IS NULL)
 OR (Status = 'Cancelled' AND CancelledAt IS NOT NULL AND AppliedAt IS NULL));");
    }
}
