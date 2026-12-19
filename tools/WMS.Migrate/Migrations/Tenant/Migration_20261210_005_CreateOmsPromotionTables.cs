using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 3: Promotions (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210005L)]
[Tags("Tenant")]
public class Migration_20261210_005_CreateOmsPromotionTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.Promotions
--   A promotion planned centrally and pushed to selected shops. Drives the promotion calendar.
CREATE TABLE [oms].[Promotions] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Promotions_Id] DEFAULT (NEWID()),
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [PromotionCode]        VARCHAR(30)        NOT NULL,
    [Name]                 NVARCHAR(200)      NOT NULL,
    [PromoType]            VARCHAR(20)        NOT NULL,  -- GiftWithPurchase = buy X get Y free; AddOnDeal = buy X, add Y at a special price
    [ConditionType]        VARCHAR(12)        NOT NULL CONSTRAINT [DF_Promotions_ConditionType] DEFAULT ('None'),
    [ConditionValue]       DECIMAL(18,2)      NULL,  -- e.g. buy 2 pieces / spend 500
    [AppliesTo]            VARCHAR(12)        NOT NULL CONSTRAINT [DF_Promotions_AppliesTo] DEFAULT ('Items'),
    [UsageLimitTotal]      INT                NULL,
    [UsageLimitPerBuyer]   INT                NULL,
    [CreatedBySide]        VARCHAR(10)        NOT NULL CONSTRAINT [DF_Promotions_CreatedBySide] DEFAULT ('Operator'),  -- Owner = keyed in the customer portal
    [ApprovalStatus]       VARCHAR(12)        NOT NULL CONSTRAINT [DF_Promotions_ApprovalStatus] DEFAULT ('NotRequired'),  -- optional review of portal-created promotions
    [GiftFulfilment]       VARCHAR(20)        NOT NULL CONSTRAINT [DF_Promotions_GiftFulfilment] DEFAULT ('PlatformLine'),  -- platform sends the gift as an order line, or OMS must add it (off-platform)
    [DiscountType]         VARCHAR(12)        NULL,
    [DiscountValue]        DECIMAL(18,2)      NULL,
    [StartsAt]             DATETIME2          NOT NULL,
    [EndsAt]               DATETIME2          NOT NULL,
    [Status]               VARCHAR(12)        NOT NULL CONSTRAINT [DF_Promotions_Status] DEFAULT ('Draft'),
    [Notes]                NVARCHAR(1000)     NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_Promotions_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]            DATETIME2          NULL,
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]            UNIQUEIDENTIFIER   NULL,
    [Version]              INT                NOT NULL CONSTRAINT [DF_Promotions_Version] DEFAULT (0),
    CONSTRAINT [PK_Promotions] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_Promotions_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_Promotions_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Promotions_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Promotions_PromoType] CHECK ([PromoType] IN ('Discount', 'GiftWithPurchase', 'Bundle', 'AddOnDeal', 'BuyMoreSaveMore', 'FlashSale', 'Voucher', 'PreOrder', 'Wholesale')),
    CONSTRAINT [CK_Promotions_ConditionType] CHECK ([ConditionType] IN ('None', 'MinQuantity', 'MinSpend')),
    CONSTRAINT [CK_Promotions_AppliesTo] CHECK ([AppliesTo] IN ('Items', 'AllProducts', 'Category')),
    CONSTRAINT [CK_Promotions_CreatedBySide] CHECK ([CreatedBySide] IN ('Operator', 'Owner')),
    CONSTRAINT [CK_Promotions_ApprovalStatus] CHECK ([ApprovalStatus] IN ('NotRequired', 'Pending', 'Approved', 'Rejected')),
    CONSTRAINT [CK_Promotions_GiftFulfilment] CHECK ([GiftFulfilment] IN ('PlatformLine', 'OmsAddsLine')),
    CONSTRAINT [CK_Promotions_DiscountType] CHECK ([DiscountType] IS NULL OR [DiscountType] IN ('Percentage', 'Amount', 'FixedPrice')),
    CONSTRAINT [CK_Promotions_Status] CHECK ([Status] IN ('Draft', 'Upcoming', 'Live', 'Completed', 'Cancelled')),
    CONSTRAINT [CK_Promotions_Period] CHECK ([EndsAt] > [StartsAt])
);
CREATE UNIQUE INDEX [UX_Promotions_Owner_Code] ON [oms].[Promotions] ([OwnerId], [PromotionCode]);
CREATE INDEX [IX_Promotions_Calendar] ON [oms].[Promotions] ([OwnerId], [StartsAt], [EndsAt]);");

        Execute.Sql(@"-- oms.PromotionTiers
--   Steps of a tiered promotion: buy 2 -> 5%, buy 3 -> 10%; or spend 500 -> gift A, spend 1,000 -> gift B.
CREATE TABLE [oms].[PromotionTiers] (
    [Id]              UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PromotionTiers_Id] DEFAULT (NEWID()),
    [PromotionId]     UNIQUEIDENTIFIER   NOT NULL,
    [TierNo]          INT                NOT NULL,
    [MinQuantity]     DECIMAL(18,4)      NULL,
    [MinSpend]        DECIMAL(18,2)      NULL,
    [DiscountType]    VARCHAR(12)        NULL,
    [DiscountValue]   DECIMAL(18,2)      NULL,
    [GiftProductId]   UNIQUEIDENTIFIER   NULL,
    [GiftUomId]       UNIQUEIDENTIFIER   NULL,
    [GiftQuantity]    DECIMAL(18,4)      NULL,
    CONSTRAINT [PK_PromotionTiers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PromotionTiers_Promotion] FOREIGN KEY ([PromotionId]) REFERENCES [oms].[Promotions] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_PromotionTiers_GiftProduct] FOREIGN KEY ([GiftProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_PromotionTiers_GiftUom] FOREIGN KEY ([GiftUomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [CK_PromotionTiers_DiscountType] CHECK ([DiscountType] IS NULL OR [DiscountType] IN ('Percentage', 'Amount', 'FixedPrice'))
);
CREATE UNIQUE INDEX [UX_PromotionTiers_Promotion_TierNo] ON [oms].[PromotionTiers] ([PromotionId], [TierNo]);");

        Execute.Sql(@"-- oms.PromotionShops
--   Which shops a promotion runs on, and its sync state on each platform.
CREATE TABLE [oms].[PromotionShops] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PromotionShops_Id] DEFAULT (NEWID()),
    [PromotionId]           UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]                UNIQUEIDENTIFIER   NOT NULL,
    [ExternalPromotionId]   VARCHAR(100)       NULL,
    [SyncStatus]            VARCHAR(20)        NOT NULL CONSTRAINT [DF_PromotionShops_SyncStatus] DEFAULT ('Pending'),
    [SyncError]             NVARCHAR(1000)     NULL,
    [LastSyncAt]            DATETIME2          NULL,
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_PromotionShops_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_PromotionShops_Version] DEFAULT (0),
    CONSTRAINT [PK_PromotionShops] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PromotionShops_Promotion] FOREIGN KEY ([PromotionId]) REFERENCES [oms].[Promotions] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_PromotionShops_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_PromotionShops_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PromotionShops_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PromotionShops_SyncStatus] CHECK ([SyncStatus] IN ('Pending', 'Synced', 'Failed', 'NotSupported', 'Ended'))
);
CREATE UNIQUE INDEX [UX_PromotionShops_Promotion_Shop] ON [oms].[PromotionShops] ([PromotionId], [ShopId]);");

        Execute.Sql(@"-- oms.PromotionItems
--   Items in a promotion; price/limits can differ per shop (ShopId NULL = all shops of the promotion).
CREATE TABLE [oms].[PromotionItems] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PromotionItems_Id] DEFAULT (NEWID()),
    [PromotionId]             UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]               UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]                  UNIQUEIDENTIFIER   NULL,
    [PromoPrice]              DECIMAL(18,2)      NULL,
    [DiscountValueOverride]   DECIMAL(18,2)      NULL,
    [StockLimit]              DECIMAL(18,4)      NULL,  -- reserved promo stock (feeds Fixed allocation)
    [PurchaseLimitPerBuyer]   INT                NULL,
    [Role]                    VARCHAR(10)        NOT NULL CONSTRAINT [DF_PromotionItems_Role] DEFAULT ('Main'),  -- what the item is inside the promotion
    [GiftProductId]           UNIQUEIDENTIFIER   NULL,
    [GiftQuantity]            DECIMAL(18,4)      NULL,
    [GiftStockReserved]       DECIMAL(18,4)      NULL,  -- gift stock set aside so the promotion cannot outsell its gifts
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_PromotionItems_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_PromotionItems_Version] DEFAULT (0),
    CONSTRAINT [PK_PromotionItems] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PromotionItems_Promotion] FOREIGN KEY ([PromotionId]) REFERENCES [oms].[Promotions] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_PromotionItems_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_PromotionItems_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_PromotionItems_GiftProduct] FOREIGN KEY ([GiftProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_PromotionItems_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PromotionItems_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PromotionItems_Role] CHECK ([Role] IN ('Main', 'Gift', 'AddOn', 'Component'))
);
CREATE INDEX [IX_PromotionItems_Promotion] ON [oms].[PromotionItems] ([PromotionId], [ProductId], [ShopId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.PromotionItems', N'U') IS NOT NULL DROP TABLE [oms].[PromotionItems];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.PromotionShops', N'U') IS NOT NULL DROP TABLE [oms].[PromotionShops];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.PromotionTiers', N'U') IS NOT NULL DROP TABLE [oms].[PromotionTiers];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.Promotions', N'U') IS NOT NULL DROP TABLE [oms].[Promotions];");
    }
}
