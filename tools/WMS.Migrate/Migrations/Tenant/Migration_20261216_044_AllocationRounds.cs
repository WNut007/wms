using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Batch allocation as a background job + automatic rounds per Storer
// (Nut007 chose "background job + auto rounds" 2026-12-16, mockups 15-19).
//
//   outbound.AllocationRules       saved criteria per warehouse (+ optional Storer). Mode:
//                                  instant  = allocate as soon as the order arrives (OMS auto-allocate stays on)
//                                  schedule = server runs a round every N minutes / at set times / N minutes before cut-off
//                                  manual   = no automatic round; staff run batches from the orders page
//                                  NextRunAt is kept by the scheduler (null = not scheduled).
//   outbound.AllocationRounds      one row per batch round (ALB-yyMM-nnnn): criteria snapshot, progress counters,
//                                  status Queued -> Running -> Done | Stopped | Failed, StopRequested flag.
//                                  One Running round per warehouse (filtered unique index).
//   outbound.AllocationRoundLines  the orders of a round, in allocation order, with the result per order.
//   oms.OwnerSettings.AllocateMode / oms.Shops.AllocateMode
//                                  order configuration: when stock is short, allocate what is available (Partial)
//                                  or only orders that can be allocated in full (FullOnly). Shops can Inherit.
//
// Index notes (real queries):
//   IX_AllocationRules_Warehouse   rules list of the current warehouse.
//   IX_AllocationRules_Due         scheduler: enabled rules whose NextRunAt has passed (filtered).
//   UX_AllocationRounds_No         open a round by number / search.
//   IX_AllocationRounds_Wh_Created rounds list (newest first) per warehouse, status chips.
//   UX_AllocationRounds_Running    at most one running round per warehouse (filtered unique).
//   IX_AllocationRounds_Rule       "rounds of this rule" tab + last round per rule.
//   IX_AllocationRounds_Queued     worker picks the oldest queued round of a warehouse (filtered).
//   PK_AllocationRoundLines        lines of a round in order (RoundId, Seq).
//   IX_AllocationRoundLines_So     search rounds by SO number / "rounds that touched this order".
[Migration(20261216044L)]
[Tags("Tenant")]
public class Migration_20261216_044_AllocationRounds : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [outbound].[AllocationRules] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_AllocationRules] PRIMARY KEY CONSTRAINT [DF_AllocationRules_Id] DEFAULT (NEWSEQUENTIALID()),
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AllocationRules_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRules_Owner] REFERENCES [master].[Owners] ([Id]),
    [Name] NVARCHAR(100) NOT NULL,
    [Mode] VARCHAR(10) NOT NULL,
    [ScheduleType] VARCHAR(10) NULL,
    [EveryMinutes] INT NULL,
    [FromTime] TIME(0) NULL,
    [ToTime] TIME(0) NULL,
    [Times] VARCHAR(200) NULL,
    [BeforeCutoffMinutes] INT NULL,
    [CriteriaJson] NVARCHAR(2000) NOT NULL CONSTRAINT [DF_AllocationRules_Criteria] DEFAULT (N'{}'),
    [OrderBy] VARCHAR(10) NOT NULL CONSTRAINT [DF_AllocationRules_OrderBy] DEFAULT ('fifo'),
    [FullMode] VARCHAR(10) NOT NULL CONSTRAINT [DF_AllocationRules_FullMode] DEFAULT ('config'),
    [IsEnabled] BIT NOT NULL CONSTRAINT [DF_AllocationRules_IsEnabled] DEFAULT (1),
    [NextRunAt] DATETIME2(0) NULL,
    [LastRunAt] DATETIME2(0) NULL,
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_AllocationRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRules_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt] DATETIME2 NULL,
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRules_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version] INT NOT NULL CONSTRAINT [DF_AllocationRules_Version] DEFAULT (1),
    CONSTRAINT [CK_AllocationRules_Mode] CHECK ([Mode] IN ('instant','schedule','manual')),
    CONSTRAINT [CK_AllocationRules_ScheduleType] CHECK ([ScheduleType] IS NULL OR [ScheduleType] IN ('every','times','cutoff')),
    CONSTRAINT [CK_AllocationRules_Every] CHECK ([EveryMinutes] IS NULL OR [EveryMinutes] BETWEEN 5 AND 1440),
    CONSTRAINT [CK_AllocationRules_OrderBy] CHECK ([OrderBy] IN ('fifo','shipby','priority','small')),
    CONSTRAINT [CK_AllocationRules_FullMode] CHECK ([FullMode] IN ('config','full','partial'))
);
CREATE INDEX [IX_AllocationRules_Warehouse] ON [outbound].[AllocationRules] ([WarehouseId], [Name]);
CREATE INDEX [IX_AllocationRules_Due] ON [outbound].[AllocationRules] ([NextRunAt]) INCLUDE ([WarehouseId])
    WHERE [IsEnabled] = 1 AND [Mode] = 'schedule' AND [NextRunAt] IS NOT NULL;

CREATE TABLE [outbound].[AllocationRounds] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_AllocationRounds] PRIMARY KEY CONSTRAINT [DF_AllocationRounds_Id] DEFAULT (NEWSEQUENTIALID()),
    [RoundNumber] VARCHAR(20) NOT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AllocationRounds_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [RuleId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRounds_Rule] REFERENCES [outbound].[AllocationRules] ([Id]) ON DELETE SET NULL,
    [Source] VARCHAR(10) NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRounds_Owner] REFERENCES [master].[Owners] ([Id]),
    [CriteriaJson] NVARCHAR(2000) NOT NULL,
    [CriteriaText] NVARCHAR(400) NULL,
    [OrderBy] VARCHAR(10) NOT NULL,
    [FullMode] VARCHAR(10) NOT NULL,
    [Status] VARCHAR(10) NOT NULL CONSTRAINT [DF_AllocationRounds_Status] DEFAULT ('Queued'),
    [Total] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Total] DEFAULT (0),
    [Done] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Done] DEFAULT (0),
    [OkCount] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Ok] DEFAULT (0),
    [PartCount] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Part] DEFAULT (0),
    [FailCount] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Fail] DEFAULT (0),
    [SkipCount] INT NOT NULL CONSTRAINT [DF_AllocationRounds_Skip] DEFAULT (0),
    [CurrentSoNumber] VARCHAR(30) NULL,
    [StopRequested] BIT NOT NULL CONSTRAINT [DF_AllocationRounds_Stop] DEFAULT (0),
    [Error] NVARCHAR(1000) NULL,
    [RequestedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRounds_RequestedBy] REFERENCES [security].[Users] ([Id]),
    [StoppedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_AllocationRounds_StoppedBy] REFERENCES [security].[Users] ([Id]),
    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_AllocationRounds_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [StartedAt] DATETIME2 NULL,
    [FinishedAt] DATETIME2 NULL,
    CONSTRAINT [CK_AllocationRounds_Status] CHECK ([Status] IN ('Queued','Running','Done','Stopped','Failed')),
    CONSTRAINT [CK_AllocationRounds_Source] CHECK ([Source] IN ('manual','rule')),
    CONSTRAINT [CK_AllocationRounds_FullMode] CHECK ([FullMode] IN ('config','full','partial'))
);
CREATE UNIQUE INDEX [UX_AllocationRounds_No] ON [outbound].[AllocationRounds] ([RoundNumber]);
CREATE INDEX [IX_AllocationRounds_Wh_Created] ON [outbound].[AllocationRounds] ([WarehouseId], [CreatedAt] DESC) INCLUDE ([Status], [Source]);
CREATE UNIQUE INDEX [UX_AllocationRounds_Running] ON [outbound].[AllocationRounds] ([WarehouseId]) WHERE [Status] = 'Running';
CREATE INDEX [IX_AllocationRounds_Queued] ON [outbound].[AllocationRounds] ([WarehouseId], [CreatedAt]) WHERE [Status] = 'Queued';
CREATE INDEX [IX_AllocationRounds_Rule] ON [outbound].[AllocationRounds] ([RuleId], [CreatedAt] DESC) WHERE [RuleId] IS NOT NULL;

CREATE TABLE [outbound].[AllocationRoundLines] (
    [RoundId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AllocationRoundLines_Round] REFERENCES [outbound].[AllocationRounds] ([Id]) ON DELETE CASCADE,
    [Seq] INT NOT NULL,
    [SalesOrderId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_AllocationRoundLines_So] REFERENCES [outbound].[SalesOrders] ([Id]),
    [SoNumber] VARCHAR(30) NOT NULL,
    [Need] DECIMAL(18,4) NOT NULL,
    [FullOnly] BIT NOT NULL CONSTRAINT [DF_AllocationRoundLines_FullOnly] DEFAULT (0),
    [Result] VARCHAR(10) NOT NULL CONSTRAINT [DF_AllocationRoundLines_Result] DEFAULT ('queued'),
    [Message] NVARCHAR(300) NULL,
    [DoneAt] DATETIME2 NULL,
    CONSTRAINT [PK_AllocationRoundLines] PRIMARY KEY ([RoundId], [Seq]),
    CONSTRAINT [CK_AllocationRoundLines_Result] CHECK ([Result] IN ('queued','ok','part','fail','skip'))
);
CREATE INDEX [IX_AllocationRoundLines_So] ON [outbound].[AllocationRoundLines] ([SalesOrderId]) INCLUDE ([Result]);

ALTER TABLE [oms].[OwnerSettings] ADD [AllocateMode] VARCHAR(10) NOT NULL CONSTRAINT [DF_OwnerSettings_AllocateMode] DEFAULT ('Partial')
    CONSTRAINT [CK_OwnerSettings_AllocateMode] CHECK ([AllocateMode] IN ('Partial','FullOnly'));
ALTER TABLE [oms].[Shops] ADD [AllocateMode] VARCHAR(10) NOT NULL CONSTRAINT [DF_Shops_AllocateMode] DEFAULT ('Inherit')
    CONSTRAINT [CK_Shops_AllocateMode] CHECK ([AllocateMode] IN ('Inherit','Partial','FullOnly'));
");
        Execute.Sql(@"
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'outbound.AllocationRules';
    EXEC [audit].[usp_EnableAudit] 'oms.OwnerSettings';
    EXEC [audit].[usp_EnableAudit] 'oms.Shops';
END;
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP TABLE [outbound].[AllocationRoundLines];
DROP TABLE [outbound].[AllocationRounds];
DROP TABLE [outbound].[AllocationRules];
ALTER TABLE [oms].[Shops] DROP CONSTRAINT [CK_Shops_AllocateMode], [DF_Shops_AllocateMode];
ALTER TABLE [oms].[Shops] DROP COLUMN [AllocateMode];
ALTER TABLE [oms].[OwnerSettings] DROP CONSTRAINT [CK_OwnerSettings_AllocateMode], [DF_OwnerSettings_AllocateMode];
ALTER TABLE [oms].[OwnerSettings] DROP COLUMN [AllocateMode];
");
        Execute.Sql(@"
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL
BEGIN
    EXEC [audit].[usp_EnableAudit] 'oms.OwnerSettings';
    EXEC [audit].[usp_EnableAudit] 'oms.Shops';
END;
");
    }
}
