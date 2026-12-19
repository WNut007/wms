using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Allocation Strategy + Picking Strategy as named records bound to work, and pick jobs (waves)
// (Nut007 2026-12-16: "ต้องทำ strategy ... แล้วมาผูกกับงาน", pick sheet sorted by location sequence,
// break by order configurable, print per order or per batch; mockups 33-43 OK'd).
//
//   outbound.Strategies            named strategy, Kind alloc | pick. Settings kept as JSON (the option set grows
//                                  with each strategy feature; nothing queries inside it).
//   outbound.StrategyAssignments   where a strategy applies: warehouse + optional Storer / channel / product / category.
//                                  Most specific wins (product > category > Storer+channel > Storer or channel > whole
//                                  warehouse). The row with no Storer / channel / product = warehouse default.
//                                  One strategy per exact scope (unique index; NULLs compare equal in SQL Server).
//   outbound.PickWaves             pick job (PK-yyMM-nnnn): one order (single) or many orders picked in one walk
//                                  (batch / zone). Records the strategy it was built with (id + code snapshot).
//   outbound.PickTasks.WaveId/Tote each order's pick task belongs to one job; Tote = the basket it is sorted into.
//   master.Locations.PickSequence  walking order for pick sheets (NULL = fall back to location code).
//   StrategyId on AllocationRules / AllocationRounds / OrderAllocations = the strategy the work ran with.
//   master.InventoryPolicies stays as the fallback when no allocation strategy is assigned.
//
// Index notes (real queries):
//   UX_Strategies_Kind_Code         open / validate a strategy by code; list per kind ordered by code.
//   UX_StrategyAssignments_Scope    resolver reads all rows of (Kind, WarehouseId) — leading columns — and picks the
//                                   most specific in memory (a handful of rows per warehouse); also blocks duplicates.
//   IX_StrategyAssignments_Strategy "where is this strategy used" in the strategy pane + cascade on delete.
//   UX_PickWaves_No                 open a job by number / search.
//   IX_PickWaves_Wh_Created         jobs list per warehouse, newest first, status chips.
//   IX_PickWaves_Assigned           "my jobs" for a picker (filtered: assigned only).
//   IX_PickWaves_Strategy           "jobs that used this strategy" tab.
//   IX_PickTasks_Wave               tasks / lines of a job (filtered: tasks in a job).
//   IX_AllocationRounds_Strategy    "rounds that used this strategy" tab (filtered).
//   Locations.PickSequence          no index: only read for the few bins of one job, joined by Id.
[Migration(20261216045L)]
[Tags("Tenant")]
public class Migration_20261216_045_OutboundStrategiesAndPickWaves : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [outbound].[Strategies] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_Strategies] PRIMARY KEY CONSTRAINT [DF_Strategies_Id] DEFAULT (NEWSEQUENTIALID()),
    [Kind] VARCHAR(5) NOT NULL,
    [Code] VARCHAR(20) NOT NULL,
    [Name] NVARCHAR(100) NOT NULL,
    [Note] NVARCHAR(300) NULL,
    [IsActive] BIT NOT NULL CONSTRAINT [DF_Strategies_IsActive] DEFAULT (1),
    [SettingsJson] NVARCHAR(2000) NOT NULL CONSTRAINT [DF_Strategies_Settings] DEFAULT (N'{}'),
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_Strategies_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Strategies_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2 NULL,
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Strategies_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version] INT NOT NULL CONSTRAINT [DF_Strategies_Version] DEFAULT (1),
    CONSTRAINT [CK_Strategies_Kind] CHECK ([Kind] IN ('alloc','pick'))
);
CREATE UNIQUE INDEX [UX_Strategies_Kind_Code] ON [outbound].[Strategies] ([Kind], [Code]) INCLUDE ([Name], [IsActive]);

CREATE TABLE [outbound].[StrategyAssignments] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_StrategyAssignments] PRIMARY KEY CONSTRAINT [DF_StrategyAssignments_Id] DEFAULT (NEWSEQUENTIALID()),
    [StrategyId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_StrategyAssignments_Strategy] REFERENCES [outbound].[Strategies] ([Id]) ON DELETE CASCADE,
    [Kind] VARCHAR(5) NOT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_StrategyAssignments_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_StrategyAssignments_Owner] REFERENCES [master].[Owners] ([Id]),
    [ChannelId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_StrategyAssignments_Channel] REFERENCES [master].[Channels] ([Id]),
    [ProductId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_StrategyAssignments_Product] REFERENCES [master].[Products] ([Id]),
    [CategoryId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_StrategyAssignments_Category] REFERENCES [master].[ProductCategories] ([Id]),
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_StrategyAssignments_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_StrategyAssignments_CreatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_StrategyAssignments_Kind] CHECK ([Kind] IN ('alloc','pick')),
    CONSTRAINT [CK_StrategyAssignments_ProdOrCat] CHECK ([ProductId] IS NULL OR [CategoryId] IS NULL)
);
CREATE UNIQUE INDEX [UX_StrategyAssignments_Scope] ON [outbound].[StrategyAssignments]
    ([Kind], [WarehouseId], [OwnerId], [ChannelId], [ProductId], [CategoryId]) INCLUDE ([StrategyId]);
CREATE INDEX [IX_StrategyAssignments_Strategy] ON [outbound].[StrategyAssignments] ([StrategyId]);

CREATE TABLE [outbound].[PickWaves] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_PickWaves] PRIMARY KEY CONSTRAINT [DF_PickWaves_Id] DEFAULT (NEWSEQUENTIALID()),
    [WaveNumber] VARCHAR(20) NOT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PickWaves_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [Method] VARCHAR(10) NOT NULL,
    [Zone] VARCHAR(50) NULL,
    [Carrier] NVARCHAR(50) NULL,
    [StrategyId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickWaves_Strategy] REFERENCES [outbound].[Strategies] ([Id]),
    [StrategyCode] VARCHAR(20) NULL,
    [ShortMode] VARCHAR(10) NOT NULL CONSTRAINT [DF_PickWaves_ShortMode] DEFAULT ('supervisor'),
    [PrintMode] VARCHAR(10) NOT NULL CONSTRAINT [DF_PickWaves_PrintMode] DEFAULT ('batch'),
    [BreakByOrder] BIT NOT NULL CONSTRAINT [DF_PickWaves_Break] DEFAULT (0),
    [Route] VARCHAR(10) NOT NULL CONSTRAINT [DF_PickWaves_Route] DEFAULT ('sequence'),
    [AssignedTo] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickWaves_AssignedTo] REFERENCES [security].[Users] ([Id]),
    [Status] VARCHAR(10) NOT NULL CONSTRAINT [DF_PickWaves_Status] DEFAULT ('Open'),
    [Source] VARCHAR(10) NOT NULL CONSTRAINT [DF_PickWaves_Source] DEFAULT ('manual'),
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_PickWaves_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickWaves_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [AssignedAt] DATETIME2 NULL,
    [CancelledAt] DATETIME2 NULL,
    [CancelledBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickWaves_CancelledBy] REFERENCES [security].[Users] ([Id]),
    [CancelReason] NVARCHAR(300) NULL,
    [Version] INT NOT NULL CONSTRAINT [DF_PickWaves_Version] DEFAULT (1),
    CONSTRAINT [CK_PickWaves_Method] CHECK ([Method] IN ('single','batch','zone')),
    CONSTRAINT [CK_PickWaves_Status] CHECK ([Status] IN ('Open','Cancelled')),
    CONSTRAINT [CK_PickWaves_ShortMode] CHECK ([ShortMode] IN ('supervisor','auto','pack')),
    CONSTRAINT [CK_PickWaves_PrintMode] CHECK ([PrintMode] IN ('batch','order')),
    CONSTRAINT [CK_PickWaves_Route] CHECK ([Route] IN ('sequence','snake','zone')),
    CONSTRAINT [CK_PickWaves_Source] CHECK ([Source] IN ('manual','round'))
);
CREATE UNIQUE INDEX [UX_PickWaves_No] ON [outbound].[PickWaves] ([WaveNumber]);
CREATE INDEX [IX_PickWaves_Wh_Created] ON [outbound].[PickWaves] ([WarehouseId], [CreatedAt] DESC) INCLUDE ([Status], [Method], [AssignedTo]);
CREATE INDEX [IX_PickWaves_Assigned] ON [outbound].[PickWaves] ([AssignedTo], [Status]) WHERE [AssignedTo] IS NOT NULL;
CREATE INDEX [IX_PickWaves_Strategy] ON [outbound].[PickWaves] ([StrategyId], [CreatedAt] DESC) WHERE [StrategyId] IS NOT NULL;

ALTER TABLE [outbound].[PickTasks] ADD
    [WaveId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickTasks_Wave] REFERENCES [outbound].[PickWaves] ([Id]),
    [Tote] VARCHAR(10) NULL;
");
        Execute.Sql(@"
CREATE INDEX [IX_PickTasks_Wave] ON [outbound].[PickTasks] ([WaveId]) INCLUDE ([Status], [SalesOrderId], [Tote]) WHERE [WaveId] IS NOT NULL;

ALTER TABLE [master].[Locations] ADD [PickSequence] INT NULL;

ALTER TABLE [outbound].[AllocationRules] ADD [StrategyId] UNIQUEIDENTIFIER NULL
    CONSTRAINT [FK_AllocationRules_Strategy] REFERENCES [outbound].[Strategies] ([Id]);
ALTER TABLE [outbound].[AllocationRounds] ADD [StrategyId] UNIQUEIDENTIFIER NULL
    CONSTRAINT [FK_AllocationRounds_Strategy] REFERENCES [outbound].[Strategies] ([Id]);
ALTER TABLE [outbound].[OrderAllocations] ADD [StrategyId] UNIQUEIDENTIFIER NULL
    CONSTRAINT [FK_OrderAllocations_Strategy] REFERENCES [outbound].[Strategies] ([Id]);
");
        Execute.Sql(@"
CREATE INDEX [IX_AllocationRounds_Strategy] ON [outbound].[AllocationRounds] ([StrategyId], [CreatedAt] DESC) WHERE [StrategyId] IS NOT NULL;

-- Starting point: one default strategy of each kind, assigned to every active warehouse as its default.
-- Allocation default follows the old behaviour (FIFO, order configuration decides full / partial).
DECLARE @a UNIQUEIDENTIFIER = NEWID(), @p UNIQUEIDENTIFIER = NEWID();
INSERT INTO [outbound].[Strategies] (Id, Kind, Code, Name, Note, SettingsJson) VALUES
 (@a, 'alloc', 'STD-FIFO', N'มาตรฐาน FIFO', N'ใช้กับทุกออเดอร์ที่ไม่มีกลยุทธ์เฉพาะ',
  N'{""rotation"":""fifo"",""shelfDays"":0,""lotMix"":true,""loc"":""pickface"",""uom"":""match"",""keepPallet"":true,""order"":""fifo"",""short"":""config"",""backorder"":true}'),
 (@p, 'pick', 'STD-BATCH', N'มาตรฐาน รวมออเดอร์', N'ออเดอร์ออนไลน์ทั่วไป',
  N'{""method"":""batch"",""smallMax"":3,""maxOrders"":12,""maxQty"":60,""maxLines"":40,""byCarrier"":true,""noCross"":false,""window"":0,""route"":""sequence"",""tote"":""one"",""scan"":""loc_sku"",""short"":""supervisor"",""altBin"":true,""assign"":""queue"",""release"":""manual"",""print"":""batch"",""breakOrder"":false}');
INSERT INTO [outbound].[StrategyAssignments] (StrategyId, Kind, WarehouseId)
SELECT @a, 'alloc', Id FROM [master].[Warehouses] WHERE IsActive = 1
UNION ALL
SELECT @p, 'pick', Id FROM [master].[Warehouses] WHERE IsActive = 1;
");
        Execute.Sql(@"
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'outbound.Strategies';
    EXEC [audit].[usp_EnableAudit] 'outbound.PickWaves';
    -- re-create the audit triggers of tables that got new columns
    EXEC [audit].[usp_EnableAudit] 'outbound.PickTasks';
    EXEC [audit].[usp_EnableAudit] 'master.Locations';
    EXEC [audit].[usp_EnableAudit] 'outbound.AllocationRules';
END;
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP INDEX [IX_AllocationRounds_Strategy] ON [outbound].[AllocationRounds];
ALTER TABLE [outbound].[OrderAllocations] DROP CONSTRAINT [FK_OrderAllocations_Strategy];
ALTER TABLE [outbound].[OrderAllocations] DROP COLUMN [StrategyId];
ALTER TABLE [outbound].[AllocationRounds] DROP CONSTRAINT [FK_AllocationRounds_Strategy];
ALTER TABLE [outbound].[AllocationRounds] DROP COLUMN [StrategyId];
ALTER TABLE [outbound].[AllocationRules] DROP CONSTRAINT [FK_AllocationRules_Strategy];
ALTER TABLE [outbound].[AllocationRules] DROP COLUMN [StrategyId];
ALTER TABLE [master].[Locations] DROP COLUMN [PickSequence];
DROP INDEX [IX_PickTasks_Wave] ON [outbound].[PickTasks];
ALTER TABLE [outbound].[PickTasks] DROP CONSTRAINT [FK_PickTasks_Wave];
ALTER TABLE [outbound].[PickTasks] DROP COLUMN [WaveId], [Tote];
DROP TABLE [outbound].[PickWaves];
DROP TABLE [outbound].[StrategyAssignments];
DROP TABLE [outbound].[Strategies];
");
        Execute.Sql(@"
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'outbound.PickTasks';
    EXEC [audit].[usp_EnableAudit] 'master.Locations';
    EXEC [audit].[usp_EnableAudit] 'outbound.AllocationRules';
END;
");
    }
}
