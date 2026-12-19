using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 1: Tenancy: Owner settings, shops, warehouses (5 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210003L)]
[Tags("Tenant")]
public class Migration_20261210_003_CreateOmsTenancyTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.OwnerSettings
--   OMS behaviour per Owner (3PL client). One row per Owner.
CREATE TABLE [oms].[OwnerSettings] (
    [Id]                        UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerSettings_Id] DEFAULT (NEWID()),
    [OwnerId]                   UNIQUEIDENTIFIER   NOT NULL,
    [IncompleteStockMode]       VARCHAR(20)        NOT NULL CONSTRAINT [DF_OwnerSettings_IncompleteStockMode] DEFAULT ('HoldForDecision'),  -- when no single warehouse can fill the order
    [SellableStage]             VARCHAR(20)        NOT NULL CONSTRAINT [DF_OwnerSettings_SellableStage] DEFAULT ('AfterPutaway'),  -- when stock starts counting as sellable
    [MinShelfLifeDaysForSale]   INT                NULL,  -- lots with fewer days left are excluded from sellable qty and FEFO
    [DefaultBufferQty]          DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_OwnerSettings_DefaultBufferQty] DEFAULT (0),
    [DefaultBufferPct]          DECIMAL(5,2)       NOT NULL CONSTRAINT [DF_OwnerSettings_DefaultBufferPct] DEFAULT (0),
    [BlackoutBufferPct]         DECIMAL(5,2)       NOT NULL CONSTRAINT [DF_OwnerSettings_BlackoutBufferPct] DEFAULT (0),  -- extra buffer pushed right before a platform API blackout
    [ReturnAutoRestock]         BIT                NOT NULL CONSTRAINT [DF_OwnerSettings_ReturnAutoRestock] DEFAULT (1),  -- grade Sellable goes back to stock without Owner approval
    [CodMaxAmountPerParcel]     DECIMAL(18,2)      NULL,
    [PortalCanMapSku]           BIT                NOT NULL CONSTRAINT [DF_OwnerSettings_PortalCanMapSku] DEFAULT (1),  -- Owner may map SKUs in the portal
    [PortalCanEditListing]      BIT                NOT NULL CONSTRAINT [DF_OwnerSettings_PortalCanEditListing] DEFAULT (0),
    [CreatedAt]                 DATETIME2          NOT NULL CONSTRAINT [DF_OwnerSettings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                 DATETIME2          NULL,
    [CreatedBy]                 UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                 UNIQUEIDENTIFIER   NULL,
    [Version]                   INT                NOT NULL CONSTRAINT [DF_OwnerSettings_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerSettings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_OwnerSettings_OwnerId] UNIQUE ([OwnerId]),
    CONSTRAINT [FK_OwnerSettings_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerSettings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerSettings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerSettings_IncompleteStockMode] CHECK ([IncompleteStockMode] IN ('AutoSplit', 'HoldForDecision')),
    CONSTRAINT [CK_OwnerSettings_SellableStage] CHECK ([SellableStage] IN ('AfterReceived', 'AfterPutaway'))
);");

        Execute.Sql(@"-- oms.OwnerWarehouseSettings
--   Which warehouses an Owner uses, routing priority, optional per-warehouse override.
CREATE TABLE [oms].[OwnerWarehouseSettings] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerWarehouseSettings_Id] DEFAULT (NEWID()),
    [OwnerId]                 UNIQUEIDENTIFIER   NOT NULL,
    [WarehouseId]             UNIQUEIDENTIFIER   NOT NULL,
    [RoutingPriority]         INT                NOT NULL CONSTRAINT [DF_OwnerWarehouseSettings_RoutingPriority] DEFAULT (100),  -- lower = preferred
    [SellableStageOverride]   VARCHAR(20)        NULL,
    [IsActive]                BIT                NOT NULL CONSTRAINT [DF_OwnerWarehouseSettings_IsActive] DEFAULT (1),
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_OwnerWarehouseSettings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_OwnerWarehouseSettings_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerWarehouseSettings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerWarehouseSettings_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerWarehouseSettings_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_OwnerWarehouseSettings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerWarehouseSettings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerWarehouseSettings_SellableStageOverride] CHECK ([SellableStageOverride] IS NULL OR [SellableStageOverride] IN ('AfterReceived', 'AfterPutaway'))
);
CREATE UNIQUE INDEX [UX_OwnerWarehouseSettings_Owner_Warehouse] ON [oms].[OwnerWarehouseSettings] ([OwnerId], [WarehouseId]);");

        Execute.Sql(@"-- oms.WarehouseSettings
--   OMS behaviour per warehouse.
CREATE TABLE [oms].[WarehouseSettings] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_WarehouseSettings_Id] DEFAULT (NEWID()),
    [WarehouseId]          UNIQUEIDENTIFIER   NOT NULL,
    [LabelRequestTiming]   VARCHAR(20)        NOT NULL CONSTRAINT [DF_WarehouseSettings_LabelRequestTiming] DEFAULT ('OnPack'),  -- when to request platform label/tracking
    [SelfPickupHoldDays]   INT                NOT NULL CONSTRAINT [DF_WarehouseSettings_SelfPickupHoldDays] DEFAULT (7),
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_WarehouseSettings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]            DATETIME2          NULL,
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]            UNIQUEIDENTIFIER   NULL,
    [Version]              INT                NOT NULL CONSTRAINT [DF_WarehouseSettings_Version] DEFAULT (0),
    CONSTRAINT [PK_WarehouseSettings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_WarehouseSettings_WarehouseId] UNIQUE ([WarehouseId]),
    CONSTRAINT [FK_WarehouseSettings_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_WarehouseSettings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_WarehouseSettings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_WarehouseSettings_LabelRequestTiming] CHECK ([LabelRequestTiming] IN ('OnPack', 'OnWaveRelease'))
);");

        Execute.Sql(@"-- oms.Shops
--   A seller account on one channel, owned by exactly one Owner. Manual/Import/API intake are shops too.
CREATE TABLE [oms].[Shops] (
    [Id]                       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Shops_Id] DEFAULT (NEWID()),
    [OwnerId]                  UNIQUEIDENTIFIER   NOT NULL,
    [ChannelId]                UNIQUEIDENTIFIER   NOT NULL,  -- SHOPEE / LAZADA / TIKTOK / MANUAL / IMPORT / API
    [ShopCode]                 VARCHAR(30)        NOT NULL,
    [ShopName]                 NVARCHAR(200)      NOT NULL,
    [ExternalShopId]           VARCHAR(100)       NULL,  -- platform shop/seller id
    [Region]                   VARCHAR(2)         NOT NULL CONSTRAINT [DF_Shops_Region] DEFAULT ('TH'),
    [Status]                   VARCHAR(20)        NOT NULL CONSTRAINT [DF_Shops_Status] DEFAULT ('PendingAuth'),
    [DefaultCustomerId]        UNIQUEIDENTIFIER   NULL,  -- header customer for SOs created from this shop (see Part C)
    [AllowSplitShipment]       BIT                NOT NULL CONSTRAINT [DF_Shops_AllowSplitShipment] DEFAULT (0),  -- platform/shop accepts multi-parcel per order
    [IncompleteStockMode]      VARCHAR(20)        NOT NULL CONSTRAINT [DF_Shops_IncompleteStockMode] DEFAULT ('Inherit'),
    [OrderSyncEnabled]         BIT                NOT NULL CONSTRAINT [DF_Shops_OrderSyncEnabled] DEFAULT (1),
    [StockSyncEnabled]         BIT                NOT NULL CONSTRAINT [DF_Shops_StockSyncEnabled] DEFAULT (1),
    [PriceSyncEnabled]         BIT                NOT NULL CONSTRAINT [DF_Shops_PriceSyncEnabled] DEFAULT (0),
    [ListingSyncEnabled]       BIT                NOT NULL CONSTRAINT [DF_Shops_ListingSyncEnabled] DEFAULT (0),
    [StockAllocationMode]      VARCHAR(20)        NOT NULL CONSTRAINT [DF_Shops_StockAllocationMode] DEFAULT ('Shared'),
    [StockAllocationPct]       DECIMAL(5,2)       NULL,
    [BuyerDataRetentionDays]   INT                NOT NULL CONSTRAINT [DF_Shops_BuyerDataRetentionDays] DEFAULT (30),  -- purge/mask buyer PII after order closed
    [LastOrderSyncAt]          DATETIME2          NULL,
    [LastStockSyncAt]          DATETIME2          NULL,
    [LastOrderReceivedAt]      DATETIME2          NULL,  -- silent-disconnect monitor
    [CreatedAt]                DATETIME2          NOT NULL CONSTRAINT [DF_Shops_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                DATETIME2          NULL,
    [CreatedBy]                UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                UNIQUEIDENTIFIER   NULL,
    [Version]                  INT                NOT NULL CONSTRAINT [DF_Shops_Version] DEFAULT (0),
    CONSTRAINT [PK_Shops] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Shops_ShopCode] UNIQUE ([ShopCode]),
    CONSTRAINT [FK_Shops_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_Shops_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_Shops_DefaultCustomer] FOREIGN KEY ([DefaultCustomerId]) REFERENCES [master].[Customers] ([Id]),
    CONSTRAINT [FK_Shops_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Shops_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Shops_Status] CHECK ([Status] IN ('PendingAuth', 'Active', 'ReauthRequired', 'Paused', 'Disconnected')),
    CONSTRAINT [CK_Shops_IncompleteStockMode] CHECK ([IncompleteStockMode] IN ('Inherit', 'AutoSplit', 'HoldForDecision')),
    CONSTRAINT [CK_Shops_StockAllocationMode] CHECK ([StockAllocationMode] IN ('Shared', 'Percentage', 'Fixed')),
    CONSTRAINT [CK_Shops_AllocationPct] CHECK ([StockAllocationPct] IS NULL OR ([StockAllocationPct] > 0 AND [StockAllocationPct] <= 100))
);
CREATE INDEX [IX_Shops_Owner] ON [oms].[Shops] ([OwnerId], [Status]);
CREATE UNIQUE INDEX [UX_Shops_Channel_ExternalShop] ON [oms].[Shops] ([ChannelId], [ExternalShopId]) WHERE [ExternalShopId] IS NOT NULL;");

        Execute.Sql(@"-- oms.ShopWarehouses
--   Warehouses a shop may ship from. Sellable qty for the shop sums only these.
CREATE TABLE [oms].[ShopWarehouses] (
    [Id]            UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ShopWarehouses_Id] DEFAULT (NEWID()),
    [ShopId]        UNIQUEIDENTIFIER   NOT NULL,
    [WarehouseId]   UNIQUEIDENTIFIER   NOT NULL,
    [Priority]      INT                NOT NULL CONSTRAINT [DF_ShopWarehouses_Priority] DEFAULT (100),
    [IsActive]      BIT                NOT NULL CONSTRAINT [DF_ShopWarehouses_IsActive] DEFAULT (1),
    [CreatedAt]     DATETIME2          NOT NULL CONSTRAINT [DF_ShopWarehouses_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]     DATETIME2          NULL,
    [CreatedBy]     UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]     UNIQUEIDENTIFIER   NULL,
    [Version]       INT                NOT NULL CONSTRAINT [DF_ShopWarehouses_Version] DEFAULT (0),
    CONSTRAINT [PK_ShopWarehouses] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ShopWarehouses_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ShopWarehouses_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_ShopWarehouses_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ShopWarehouses_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_ShopWarehouses_Shop_Warehouse] ON [oms].[ShopWarehouses] ([ShopId], [WarehouseId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.ShopWarehouses', N'U') IS NOT NULL DROP TABLE [oms].[ShopWarehouses];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.Shops', N'U') IS NOT NULL DROP TABLE [oms].[Shops];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.WarehouseSettings', N'U') IS NOT NULL DROP TABLE [oms].[WarehouseSettings];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerWarehouseSettings', N'U') IS NOT NULL DROP TABLE [oms].[OwnerWarehouseSettings];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerSettings', N'U') IS NOT NULL DROP TABLE [oms].[OwnerSettings];");
    }
}
