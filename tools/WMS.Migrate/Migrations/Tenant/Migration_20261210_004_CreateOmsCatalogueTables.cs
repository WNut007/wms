using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 2: Product catalogue: listing master, channel listings, channel items, SKU mapping, bundles, price (9 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210004L)]
[Tags("Tenant")]
public class Migration_20261210_004_CreateOmsCatalogueTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.ProductListings
--   PRODUCT CATALOGUE master: the listing content an Owner maintains once and publishes to many shops (title, description, images, variants).
CREATE TABLE [oms].[ProductListings] (
    [Id]                UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ProductListings_Id] DEFAULT (NEWID()),
    [OwnerId]           UNIQUEIDENTIFIER   NOT NULL,
    [ListingCode]       VARCHAR(50)        NOT NULL,  -- internal listing id (ISKU group)
    [Title]             NVARCHAR(500)      NOT NULL,
    [Description]       NVARCHAR(MAX)      NULL,
    [Brand]             NVARCHAR(100)      NULL,
    [CategoryPath]      NVARCHAR(300)      NULL,  -- our own category, mapped per channel in ChannelListings
    [HasVariants]       BIT                NOT NULL CONSTRAINT [DF_ProductListings_HasVariants] DEFAULT (0),
    [PackageWeightKg]   DECIMAL(10,3)      NULL,
    [PackageLengthCm]   DECIMAL(10,2)      NULL,
    [PackageWidthCm]    DECIMAL(10,2)      NULL,
    [PackageHeightCm]   DECIMAL(10,2)      NULL,
    [Status]            VARCHAR(10)        NOT NULL CONSTRAINT [DF_ProductListings_Status] DEFAULT ('Draft'),
    [CreatedAt]         DATETIME2          NOT NULL CONSTRAINT [DF_ProductListings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2          NULL,
    [CreatedBy]         UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER   NULL,
    [Version]           INT                NOT NULL CONSTRAINT [DF_ProductListings_Version] DEFAULT (0),
    CONSTRAINT [PK_ProductListings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ProductListings_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ProductListings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ProductListings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ProductListings_Status] CHECK ([Status] IN ('Draft', 'Active', 'Archived'))
);
CREATE UNIQUE INDEX [UX_ProductListings_Owner_Code] ON [oms].[ProductListings] ([OwnerId], [ListingCode]);");

        Execute.Sql(@"-- oms.ProductListingItems
--   Variants of a listing: each points at one warehouse product + UOM (kit/bundle listings map through SkuMappings).
CREATE TABLE [oms].[ProductListingItems] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ProductListingItems_Id] DEFAULT (NEWID()),
    [ProductListingId]   UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]          UNIQUEIDENTIFIER   NOT NULL,
    [UomId]              UNIQUEIDENTIFIER   NOT NULL,
    [VariantOption1]     NVARCHAR(100)      NULL,  -- e.g. colour
    [VariantOption2]     NVARCHAR(100)      NULL,  -- e.g. size
    [SortOrder]          INT                NOT NULL CONSTRAINT [DF_ProductListingItems_SortOrder] DEFAULT (0),
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_ProductListingItems_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]          DATETIME2          NULL,
    [CreatedBy]          UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER   NULL,
    [Version]            INT                NOT NULL CONSTRAINT [DF_ProductListingItems_Version] DEFAULT (0),
    CONSTRAINT [PK_ProductListingItems] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ProductListingItems_ProductListing] FOREIGN KEY ([ProductListingId]) REFERENCES [oms].[ProductListings] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ProductListingItems_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_ProductListingItems_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [FK_ProductListingItems_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ProductListingItems_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_ProductListingItems_Listing_Product_Uom] ON [oms].[ProductListingItems] ([ProductListingId], [ProductId], [UomId]);");

        Execute.Sql(@"-- oms.ProductListingImages
--   Listing images (files live in documents.Files).
CREATE TABLE [oms].[ProductListingImages] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ProductListingImages_Id] DEFAULT (NEWID()),
    [ProductListingId]   UNIQUEIDENTIFIER   NOT NULL,
    [FileId]             UNIQUEIDENTIFIER   NOT NULL,
    [SortOrder]          INT                NOT NULL CONSTRAINT [DF_ProductListingImages_SortOrder] DEFAULT (0),
    [IsCover]            BIT                NOT NULL CONSTRAINT [DF_ProductListingImages_IsCover] DEFAULT (0),
    CONSTRAINT [PK_ProductListingImages] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ProductListingImages_ProductListing] FOREIGN KEY ([ProductListingId]) REFERENCES [oms].[ProductListings] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ProductListingImages_File] FOREIGN KEY ([FileId]) REFERENCES [documents].[Files] ([Id])
);
CREATE INDEX [IX_ProductListingImages_Listing] ON [oms].[ProductListingImages] ([ProductListingId], [SortOrder]);");

        Execute.Sql(@"-- oms.ChannelListings
--   One listing on one shop: channel category/attributes, overrides, and the publish state (Draft -> ReadyToList -> UnderReview -> Live / Failed).
CREATE TABLE [oms].[ChannelListings] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelListings_Id] DEFAULT (NEWID()),
    [ProductListingId]      UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]                UNIQUEIDENTIFIER   NOT NULL,
    [ExternalItemId]        VARCHAR(100)       NULL,  -- set once the platform accepts it
    [ChannelCategoryId]     VARCHAR(100)       NULL,
    [ChannelCategoryName]   NVARCHAR(300)      NULL,
    [AttributesJson]        NVARCHAR(MAX)      NULL,  -- channel-specific attributes; differs per platform
    [TitleOverride]         NVARCHAR(500)      NULL,
    [DescriptionOverride]   NVARCHAR(MAX)      NULL,
    [Status]                VARCHAR(15)        NOT NULL CONSTRAINT [DF_ChannelListings_Status] DEFAULT ('Draft'),
    [LastError]             NVARCHAR(1000)     NULL,
    [LastPushedAt]          DATETIME2          NULL,
    [LastPulledAt]          DATETIME2          NULL,  -- platform -> us sync of edited fields
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_ChannelListings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_ChannelListings_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelListings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelListings_ProductListing] FOREIGN KEY ([ProductListingId]) REFERENCES [oms].[ProductListings] ([Id]),
    CONSTRAINT [FK_ChannelListings_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ChannelListings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelListings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelListings_Status] CHECK ([Status] IN ('Draft', 'ReadyToList', 'UnderReview', 'Live', 'Failed', 'Inactive', 'Deleted'))
);
CREATE UNIQUE INDEX [UX_ChannelListings_Listing_Shop] ON [oms].[ChannelListings] ([ProductListingId], [ShopId]);
CREATE INDEX [IX_ChannelListings_Shop_Status] ON [oms].[ChannelListings] ([ShopId], [Status]);");

        Execute.Sql(@"-- oms.ChannelItems
--   One sellable unit on a channel (item + variation). Mapping key is the platform ids, never SellerSku.
CREATE TABLE [oms].[ChannelItems] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelItems_Id] DEFAULT (NEWID()),
    [ShopId]                UNIQUEIDENTIFIER   NOT NULL,
    [ChannelListingId]      UNIQUEIDENTIFIER   NULL,  -- NULL = found on the platform, not created from our catalogue
    [ExternalItemId]        VARCHAR(100)       NOT NULL,
    [ExternalVariationId]   VARCHAR(100)       NOT NULL CONSTRAINT [DF_ChannelItems_ExternalVariationId] DEFAULT (''''),  -- '' when the item has no variation
    [SellerSku]             VARCHAR(100)       NULL,  -- used only to suggest a match
    [ItemName]              NVARCHAR(500)      NOT NULL,
    [VariationName]         NVARCHAR(200)      NULL,
    [ImageUrl]              VARCHAR(1000)      NULL,
    [ListingStatus]         VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelItems_ListingStatus] DEFAULT ('Live'),
    [ListingError]          NVARCHAR(1000)     NULL,
    [LivePrice]             DECIMAL(18,2)      NULL,  -- price currently on the platform
    [LiveSalePrice]         DECIMAL(18,2)      NULL,
    [TargetPrice]           DECIMAL(18,2)      NULL,  -- price we want (from PriceRules / manual); pushed when differs
    [PriceSyncStatus]       VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelItems_PriceSyncStatus] DEFAULT ('NotManaged'),
    [LastPriceSyncAt]       DATETIME2          NULL,
    [MappingStatus]         VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelItems_MappingStatus] DEFAULT ('Unmapped'),
    [PlatformDataJson]      NVARCHAR(MAX)      NULL,  -- attributes, logistics options, dimensions exactly as the platform returns them
    [LastSeenAt]            DATETIME2          NULL,
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_ChannelItems_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_ChannelItems_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelItems] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelItems_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ChannelItems_ChannelListing] FOREIGN KEY ([ChannelListingId]) REFERENCES [oms].[ChannelListings] ([Id]),
    CONSTRAINT [FK_ChannelItems_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelItems_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelItems_ListingStatus] CHECK ([ListingStatus] IN ('Draft', 'ReadyToList', 'UnderReview', 'Live', 'Failed', 'Inactive', 'Deleted')),
    CONSTRAINT [CK_ChannelItems_PriceSyncStatus] CHECK ([PriceSyncStatus] IN ('NotManaged', 'InSync', 'Pending', 'Failed', 'BlockedByPlatform')),
    CONSTRAINT [CK_ChannelItems_MappingStatus] CHECK ([MappingStatus] IN ('Unmapped', 'Suggested', 'Mapped', 'Ignored'))
);
CREATE UNIQUE INDEX [UX_ChannelItems_Shop_Item_Variation] ON [oms].[ChannelItems] ([ShopId], [ExternalItemId], [ExternalVariationId]);
CREATE INDEX [IX_ChannelItems_Mapping] ON [oms].[ChannelItems] ([ShopId], [MappingStatus]);
CREATE INDEX [IX_ChannelItems_Listing] ON [oms].[ChannelItems] ([ShopId], [ListingStatus]) INCLUDE ([SellerSku], [LivePrice], [TargetPrice], [PriceSyncStatus]);
CREATE INDEX [IX_ChannelItems_PriceSync] ON [oms].[ChannelItems] ([PriceSyncStatus]) WHERE [PriceSyncStatus] IN ('Pending','Failed');
CREATE INDEX [IX_ChannelItems_SellerSku] ON [oms].[ChannelItems] ([SellerSku]) WHERE [SellerSku] IS NOT NULL;");

        Execute.Sql(@"-- oms.SkuMappings
--   ChannelItem -> (Owner, Product, UOM, qty). Versioned by effective date so old orders keep their meaning.
CREATE TABLE [oms].[SkuMappings] (
    [Id]                UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_SkuMappings_Id] DEFAULT (NEWID()),
    [ChannelItemId]     UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]           UNIQUEIDENTIFIER   NOT NULL,
    [MappingType]       VARCHAR(10)        NOT NULL CONSTRAINT [DF_SkuMappings_MappingType] DEFAULT ('Single'),
    [ProductId]         UNIQUEIDENTIFIER   NULL,  -- Single only
    [UomId]             UNIQUEIDENTIFIER   NULL,  -- Single only
    [PackConfigId]      UNIQUEIDENTIFIER   NULL,  -- FK to be added when pack-config lands in WMS (Block 4.4.1-amend)
    [QuantityPerUnit]   DECIMAL(18,4)      NULL,  -- Single only: WMS qty per 1 unit sold on the channel
    [EffectiveFrom]     DATETIME2          NOT NULL CONSTRAINT [DF_SkuMappings_EffectiveFrom] DEFAULT (SYSUTCDATETIME()),
    [EffectiveTo]       DATETIME2          NULL,  -- NULL = current
    [Status]            VARCHAR(12)        NOT NULL CONSTRAINT [DF_SkuMappings_Status] DEFAULT ('Active'),
    [MatchMethod]       VARCHAR(12)        NOT NULL CONSTRAINT [DF_SkuMappings_MatchMethod] DEFAULT ('Manual'),
    [MappedBySide]      VARCHAR(10)        NOT NULL CONSTRAINT [DF_SkuMappings_MappedBySide] DEFAULT ('Operator'),  -- who did it: warehouse team or client portal
    [CreatedAt]         DATETIME2          NOT NULL CONSTRAINT [DF_SkuMappings_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2          NULL,
    [CreatedBy]         UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER   NULL,
    [Version]           INT                NOT NULL CONSTRAINT [DF_SkuMappings_Version] DEFAULT (0),
    CONSTRAINT [PK_SkuMappings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_SkuMappings_ChannelItem] FOREIGN KEY ([ChannelItemId]) REFERENCES [oms].[ChannelItems] ([Id]),
    CONSTRAINT [FK_SkuMappings_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_SkuMappings_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_SkuMappings_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [FK_SkuMappings_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_SkuMappings_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_SkuMappings_MappingType] CHECK ([MappingType] IN ('Single', 'Bundle')),
    CONSTRAINT [CK_SkuMappings_Status] CHECK ([Status] IN ('Active', 'Superseded', 'Disabled')),
    CONSTRAINT [CK_SkuMappings_MatchMethod] CHECK ([MatchMethod] IN ('AutoSku', 'Manual', 'Import')),
    CONSTRAINT [CK_SkuMappings_MappedBySide] CHECK ([MappedBySide] IN ('Operator', 'Owner')),
    CONSTRAINT [CK_SkuMappings_SingleShape] CHECK (([MappingType] = 'Bundle' AND [ProductId] IS NULL) OR ([MappingType] = 'Single' AND [ProductId] IS NOT NULL AND [UomId] IS NOT NULL AND [QuantityPerUnit] > 0)),
    CONSTRAINT [CK_SkuMappings_Effective] CHECK ([EffectiveTo] IS NULL OR [EffectiveTo] > [EffectiveFrom])
);
CREATE UNIQUE INDEX [UX_SkuMappings_Current] ON [oms].[SkuMappings] ([ChannelItemId]) WHERE [EffectiveTo] IS NULL AND [Status] = 'Active';
CREATE INDEX [IX_SkuMappings_Product] ON [oms].[SkuMappings] ([OwnerId], [ProductId]);");

        Execute.Sql(@"-- oms.SkuMappingComponents
--   Components of a Bundle mapping. Bundle sellable qty = MIN(component stock / Quantity).
CREATE TABLE [oms].[SkuMappingComponents] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_SkuMappingComponents_Id] DEFAULT (NEWID()),
    [SkuMappingId]   UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]      UNIQUEIDENTIFIER   NOT NULL,
    [UomId]          UNIQUEIDENTIFIER   NOT NULL,
    [Quantity]       DECIMAL(18,4)      NOT NULL,
    [IsGift]         BIT                NOT NULL CONSTRAINT [DF_SkuMappingComponents_IsGift] DEFAULT (0),
    CONSTRAINT [PK_SkuMappingComponents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_SkuMappingComponents_SkuMapping] FOREIGN KEY ([SkuMappingId]) REFERENCES [oms].[SkuMappings] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_SkuMappingComponents_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_SkuMappingComponents_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [CK_SkuMappingComponents_Quantity] CHECK ([Quantity] > 0)
);
CREATE UNIQUE INDEX [UX_SkuMappingComponents_Mapping_Product] ON [oms].[SkuMappingComponents] ([SkuMappingId], [ProductId], [UomId]);");

        Execute.Sql(@"-- oms.PriceRules
--   Price per platform. Most specific rule wins: Product+Shop > Product+Channel > Shop > Channel > Owner.
CREATE TABLE [oms].[PriceRules] (
    [Id]              UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PriceRules_Id] DEFAULT (NEWID()),
    [OwnerId]         UNIQUEIDENTIFIER   NOT NULL,
    [ChannelId]       UNIQUEIDENTIFIER   NULL,
    [ShopId]          UNIQUEIDENTIFIER   NULL,
    [ProductId]       UNIQUEIDENTIFIER   NULL,
    [Method]          VARCHAR(12)        NOT NULL,  -- applied on OwnerProductPrices.BasePrice unless Fixed
    [Value]           DECIMAL(18,2)      NOT NULL,
    [RoundingRule]    VARCHAR(12)        NOT NULL CONSTRAINT [DF_PriceRules_RoundingRule] DEFAULT ('None'),
    [EffectiveFrom]   DATETIME2          NOT NULL CONSTRAINT [DF_PriceRules_EffectiveFrom] DEFAULT (SYSUTCDATETIME()),
    [EffectiveTo]     DATETIME2          NULL,
    [IsActive]        BIT                NOT NULL CONSTRAINT [DF_PriceRules_IsActive] DEFAULT (1),
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_PriceRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]       DATETIME2          NULL,
    [CreatedBy]       UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]       UNIQUEIDENTIFIER   NULL,
    [Version]         INT                NOT NULL CONSTRAINT [DF_PriceRules_Version] DEFAULT (0),
    CONSTRAINT [PK_PriceRules] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PriceRules_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_PriceRules_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_PriceRules_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_PriceRules_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_PriceRules_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PriceRules_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PriceRules_Method] CHECK ([Method] IN ('Fixed', 'MarkupPct', 'MarkupAmt')),
    CONSTRAINT [CK_PriceRules_RoundingRule] CHECK ([RoundingRule] IN ('None', 'Whole', 'End9', 'End0'))
);
CREATE INDEX [IX_PriceRules_Lookup] ON [oms].[PriceRules] ([OwnerId], [ProductId], [ShopId], [ChannelId]);");

        Execute.Sql(@"-- oms.OwnerProductPrices
--   Base selling price of a product for an Owner (source for MarkupPct / MarkupAmt rules).
CREATE TABLE [oms].[OwnerProductPrices] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerProductPrices_Id] DEFAULT (NEWID()),
    [OwnerId]     UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]   UNIQUEIDENTIFIER   NOT NULL,
    [UomId]       UNIQUEIDENTIFIER   NOT NULL,
    [BasePrice]   DECIMAL(18,2)      NOT NULL,
    [Currency]    VARCHAR(3)         NOT NULL CONSTRAINT [DF_OwnerProductPrices_Currency] DEFAULT ('THB'),
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_OwnerProductPrices_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2          NULL,
    [CreatedBy]   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER   NULL,
    [Version]     INT                NOT NULL CONSTRAINT [DF_OwnerProductPrices_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerProductPrices] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerProductPrices_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerProductPrices_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_OwnerProductPrices_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [FK_OwnerProductPrices_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerProductPrices_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_OwnerProductPrices_Owner_Product_Uom] ON [oms].[OwnerProductPrices] ([OwnerId], [ProductId], [UomId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerProductPrices', N'U') IS NOT NULL DROP TABLE [oms].[OwnerProductPrices];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.PriceRules', N'U') IS NOT NULL DROP TABLE [oms].[PriceRules];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.SkuMappingComponents', N'U') IS NOT NULL DROP TABLE [oms].[SkuMappingComponents];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.SkuMappings', N'U') IS NOT NULL DROP TABLE [oms].[SkuMappings];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelItems', N'U') IS NOT NULL DROP TABLE [oms].[ChannelItems];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelListings', N'U') IS NOT NULL DROP TABLE [oms].[ChannelListings];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ProductListingImages', N'U') IS NOT NULL DROP TABLE [oms].[ProductListingImages];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ProductListingItems', N'U') IS NOT NULL DROP TABLE [oms].[ProductListingItems];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ProductListings', N'U') IS NOT NULL DROP TABLE [oms].[ProductListings];");
    }
}
