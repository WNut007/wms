using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 5: Stock sync (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210008L)]
[Tags("Tenant")]
public class Migration_20261210_008_CreateOmsStockSyncTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.StockBufferRules
--   Buffer / shelf-life rules at 3 levels: Owner -> Shop -> Product. Most specific wins.
CREATE TABLE [oms].[StockBufferRules] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_StockBufferRules_Id] DEFAULT (NEWID()),
    [OwnerId]            UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]             UNIQUEIDENTIFIER   NULL,
    [ProductId]          UNIQUEIDENTIFIER   NULL,
    [BufferQty]          DECIMAL(18,4)      NULL,
    [BufferPct]          DECIMAL(5,2)       NULL,
    [MinShelfLifeDays]   INT                NULL,
    [IsActive]           BIT                NOT NULL CONSTRAINT [DF_StockBufferRules_IsActive] DEFAULT (1),
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_StockBufferRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]          DATETIME2          NULL,
    [CreatedBy]          UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER   NULL,
    [Version]            INT                NOT NULL CONSTRAINT [DF_StockBufferRules_Version] DEFAULT (0),
    CONSTRAINT [PK_StockBufferRules] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_StockBufferRules_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_StockBufferRules_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_StockBufferRules_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_StockBufferRules_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_StockBufferRules_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_StockBufferRules_Scope] ON [oms].[StockBufferRules] ([OwnerId], [ShopId], [ProductId]);");

        Execute.Sql(@"-- oms.ShopStockAllocations
--   Per-product allocation for shops in Percentage/Fixed mode (e.g. campaign stock promised to a platform).
CREATE TABLE [oms].[ShopStockAllocations] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ShopStockAllocations_Id] DEFAULT (NEWID()),
    [ShopId]      UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]   UNIQUEIDENTIFIER   NOT NULL,
    [Mode]        VARCHAR(12)        NOT NULL,
    [Value]       DECIMAL(18,4)      NOT NULL,
    [IsActive]    BIT                NOT NULL CONSTRAINT [DF_ShopStockAllocations_IsActive] DEFAULT (1),
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_ShopStockAllocations_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2          NULL,
    [CreatedBy]   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER   NULL,
    [Version]     INT                NOT NULL CONSTRAINT [DF_ShopStockAllocations_Version] DEFAULT (0),
    CONSTRAINT [PK_ShopStockAllocations] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ShopStockAllocations_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ShopStockAllocations_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_ShopStockAllocations_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ShopStockAllocations_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ShopStockAllocations_Mode] CHECK ([Mode] IN ('Percentage', 'Fixed'))
);
CREATE UNIQUE INDEX [UX_ShopStockAllocations_Shop_Product] ON [oms].[ShopStockAllocations] ([ShopId], [ProductId]);");

        Execute.Sql(@"-- oms.ChannelStockLevels
--   Last computed / pushed sellable qty per channel item. Push only when ComputedQty <> LastPushedQty.
CREATE TABLE [oms].[ChannelStockLevels] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelStockLevels_Id] DEFAULT (NEWID()),
    [ChannelItemId]         UNIQUEIDENTIFIER   NOT NULL,
    [ComputedQty]           DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_ChannelStockLevels_ComputedQty] DEFAULT (0),  -- on-hand(sellable) - allocated - unallocated orders - buffer
    [LastComputedAt]        DATETIME2          NULL,
    [LastPushedQty]         DECIMAL(18,4)      NULL,
    [LastPushedAt]          DATETIME2          NULL,
    [LastPushStatus]        VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelStockLevels_LastPushStatus] DEFAULT ('Never'),
    [PlatformReportedQty]   DECIMAL(18,4)      NULL,  -- for the discrepancy report
    [PlatformCheckedAt]     DATETIME2          NULL,
    [SyncEnabled]           BIT                NOT NULL CONSTRAINT [DF_ChannelStockLevels_SyncEnabled] DEFAULT (1),  -- per-item kill switch
    [NeedsPush]             BIT                NOT NULL CONSTRAINT [DF_ChannelStockLevels_NeedsPush] DEFAULT (0),
    CONSTRAINT [PK_ChannelStockLevels] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ChannelStockLevels_ChannelItemId] UNIQUE ([ChannelItemId]),
    CONSTRAINT [FK_ChannelStockLevels_ChannelItem] FOREIGN KEY ([ChannelItemId]) REFERENCES [oms].[ChannelItems] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_ChannelStockLevels_LastPushStatus] CHECK ([LastPushStatus] IN ('Never', 'Ok', 'Failed', 'BlockedByPlatform', 'Blackout', 'Disabled'))
);
CREATE INDEX [IX_ChannelStockLevels_NeedsPush] ON [oms].[ChannelStockLevels] ([NeedsPush], [LastComputedAt]) WHERE [NeedsPush] = 1;");

        Execute.Sql(@"-- oms.StockSyncLog
--   Every push attempt: what was sent, when, result.
CREATE TABLE [oms].[StockSyncLog] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [ShopId]          UNIQUEIDENTIFIER   NOT NULL,
    [ChannelItemId]   UNIQUEIDENTIFIER   NOT NULL,
    [QtySent]         DECIMAL(18,4)      NOT NULL,
    [TriggerType]     VARCHAR(16)        NOT NULL,
    [Result]          VARCHAR(20)        NOT NULL,
    [ErrorCode]       VARCHAR(60)        NULL,
    [ErrorMessage]    NVARCHAR(500)      NULL,
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_StockSyncLog_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_StockSyncLog] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_StockSyncLog_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_StockSyncLog_ChannelItem] FOREIGN KEY ([ChannelItemId]) REFERENCES [oms].[ChannelItems] ([Id]),
    CONSTRAINT [CK_StockSyncLog_TriggerType] CHECK ([TriggerType] IN ('Event', 'FullSync', 'PreBlackout', 'PostBlackout', 'Expiry', 'Manual')),
    CONSTRAINT [CK_StockSyncLog_Result] CHECK ([Result] IN ('Ok', 'Failed', 'BlockedByPlatform', 'Blackout'))
);
CREATE INDEX [IX_StockSyncLog_Item] ON [oms].[StockSyncLog] ([ChannelItemId], [CreatedAt] DESC);
CREATE INDEX [IX_StockSyncLog_CreatedAt] ON [oms].[StockSyncLog] ([CreatedAt]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.StockSyncLog', N'U') IS NOT NULL DROP TABLE [oms].[StockSyncLog];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelStockLevels', N'U') IS NOT NULL DROP TABLE [oms].[ChannelStockLevels];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ShopStockAllocations', N'U') IS NOT NULL DROP TABLE [oms].[ShopStockAllocations];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.StockBufferRules', N'U') IS NOT NULL DROP TABLE [oms].[StockBufferRules];");
    }
}
