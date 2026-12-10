/* =====================================================================================
   OMS MODULE - DATABASE SCHEMA v1.2 (design draft for review)
   Target   : WMS tenant database (DB-per-tenant, SQL Server), same DB as the WMS ledger
   Style    : follows tools/WMS.Migrate conventions - lowercase schemas, PascalCase plural tables,
              UNIQUEIDENTIFIER PK DEFAULT NEWID(), DATETIME2 UTC (SYSUTCDATETIME), audit columns
              CreatedAt/UpdatedAt/CreatedBy/UpdatedBy/Version with FK to security.Users,
              CK_ enum guards, IX_/UX_/FK_/CK_/DF_ naming.
   Deviation: append-only queue/log tables use BIGINT IDENTITY (insert-ordered clustered key)
              instead of NEWID(): InboundMessages, OutboundJobs, OutboxEvents, ApiCallLog,
              StockSyncLog, BillableActivities, ChargeLines, status/tracking history.
   Use      : this file is the reviewable design. Convert to FluentMigrator migrations
              ([Tags("Tenant")]) - do NOT run it against a live tenant as-is.
   Tenancy  : tenant = the 3PL operator (one DB). Owner = the 3PL's client, inside the tenant.
              Every OMS business table carries OwnerId; every query filters by it.

   PERFORMANCE RULES (apply in repositories; the indexes below are designed for them)
     1. Every list is paged AND filtered on the server. Never load a full list to page in the browser.
     2. Big lists (orders, events, logs) page by KEYSET (WHERE (OrderedAt, Id) < (@lastOrderedAt, @lastId)
        ORDER BY OrderedAt DESC, Id DESC, TOP n). OFFSET/FETCH only for small masters. 'Go to page N'
        on a big list = keyset from a bookmark, or cap the depth.
     3. Filters must be sargable: equality on OwnerId / ShopId / Status first, then a range on date.
        No leading-wildcard LIKE; search order number / tracking by prefix or exact match.
     4. Tab counts (New / OnHold / ...) come from one grouped query on the Owner+Status index, cached
        for a few seconds; never one COUNT(*) per tab.
     5. Each list screen has ONE covering index for its default filter+sort (see IX_*_List style
        indexes with INCLUDE). Add an index only for a measured query, and drop unused ones.
     6. Filtered indexes keep queues tiny (unprocessed inbox / outbox, pending pushes, open holds).
     7. Append-only tables use BIGINT IDENTITY clustered keys, PAGE compression, and a retention job
        (ApiCallLog, StockSyncLog, InboundMessages payloads). Consider monthly partitions when large.
     8. Enable READ_COMMITTED_SNAPSHOT on the tenant DB so list reads never block order writes.
     9. High-insert GUID tables (ChannelOrders, lines, FulfillmentOrders, Parcels) fragment with
        NEWID(); use NEWSEQUENTIALID() defaults or app-generated sequential GUIDs for them.
    10. These indexes are a designed starting point, NOT a measured optimum: verify each list query
        with actual execution plans and Query Store on production-like volume before go-live.

   PART A  new schemas + tables (sections 0-12)
   PART B  seed rows for master.Channels
   PART C  changes needed on EXISTING WMS tables (review each before migrating)
   ===================================================================================== */

-- PART A ---------------------------------------------------------------------------------

IF SCHEMA_ID(N'oms') IS NULL EXEC(N'CREATE SCHEMA [oms]');
GO
IF SCHEMA_ID(N'shipping') IS NULL EXEC(N'CREATE SCHEMA [shipping]');
GO
IF SCHEMA_ID(N'returns') IS NULL EXEC(N'CREATE SCHEMA [returns]');
GO
IF SCHEMA_ID(N'billing') IS NULL EXEC(N'CREATE SCHEMA [billing]');
GO
IF SCHEMA_ID(N'taxdoc') IS NULL EXEC(N'CREATE SCHEMA [taxdoc]');
GO
IF SCHEMA_ID(N'integration') IS NULL EXEC(N'CREATE SCHEMA [integration]');
GO
IF SCHEMA_ID(N'ai') IS NULL EXEC(N'CREATE SCHEMA [ai]');
GO

/* --------------------------------------------------------------------------------------
   0. Address reference data (clean, cascading Thai addresses: postal code -> sub-district -> district -> province)
   -------------------------------------------------------------------------------------- */

-- master.GeoProvinces
--   Province master (official code).
CREATE TABLE [master].[GeoProvinces] (
    [Id]       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoProvinces_Id] DEFAULT (NEWID()),
    [Code]     VARCHAR(2)         NOT NULL,  -- official 2-digit province code
    [NameTh]   NVARCHAR(100)      NOT NULL,
    [NameEn]   NVARCHAR(100)      NOT NULL,
    [Region]   VARCHAR(20)        NULL,
    CONSTRAINT [PK_GeoProvinces] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoProvinces_Code] UNIQUE ([Code])
);
GO

-- master.GeoDistricts
--   District / khet master.
CREATE TABLE [master].[GeoDistricts] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoDistricts_Id] DEFAULT (NEWID()),
    [ProvinceId]   UNIQUEIDENTIFIER   NOT NULL,
    [Code]         VARCHAR(4)         NOT NULL,
    [NameTh]       NVARCHAR(100)      NOT NULL,
    [NameEn]       NVARCHAR(100)      NOT NULL,
    CONSTRAINT [PK_GeoDistricts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoDistricts_Code] UNIQUE ([Code]),
    CONSTRAINT [FK_GeoDistricts_Province] FOREIGN KEY ([ProvinceId]) REFERENCES [master].[GeoProvinces] ([Id])
);
CREATE INDEX [IX_GeoDistricts_Province] ON [master].[GeoDistricts] ([ProvinceId]);
GO

-- master.GeoSubDistricts
--   Sub-district / khwaeng master.
CREATE TABLE [master].[GeoSubDistricts] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoSubDistricts_Id] DEFAULT (NEWID()),
    [DistrictId]   UNIQUEIDENTIFIER   NOT NULL,
    [Code]         VARCHAR(6)         NOT NULL,
    [NameTh]       NVARCHAR(100)      NOT NULL,
    [NameEn]       NVARCHAR(100)      NOT NULL,
    CONSTRAINT [PK_GeoSubDistricts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoSubDistricts_Code] UNIQUE ([Code]),
    CONSTRAINT [FK_GeoSubDistricts_District] FOREIGN KEY ([DistrictId]) REFERENCES [master].[GeoDistricts] ([Id])
);
CREATE INDEX [IX_GeoSubDistricts_District] ON [master].[GeoSubDistricts] ([DistrictId]);
GO

-- master.GeoPostalCodes
--   Postal code <-> sub-district (many-to-many: one code covers several sub-districts, sometimes across districts). Drives the entry cascade: type postal code first, pick the sub-district, district and province fill themselves.
CREATE TABLE [master].[GeoPostalCodes] (
    [Id]              UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoPostalCodes_Id] DEFAULT (NEWID()),
    [PostalCode]      VARCHAR(5)         NOT NULL,
    [SubDistrictId]   UNIQUEIDENTIFIER   NOT NULL,
    CONSTRAINT [PK_GeoPostalCodes] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_GeoPostalCodes_SubDistrict] FOREIGN KEY ([SubDistrictId]) REFERENCES [master].[GeoSubDistricts] ([Id])
);
CREATE UNIQUE INDEX [UX_GeoPostalCodes_Code_SubDistrict] ON [master].[GeoPostalCodes] ([PostalCode], [SubDistrictId]);
CREATE INDEX [IX_GeoPostalCodes_SubDistrict] ON [master].[GeoPostalCodes] ([SubDistrictId]);
GO

/* --------------------------------------------------------------------------------------
   1. Tenancy: Owner settings, shops, warehouses
   -------------------------------------------------------------------------------------- */

-- oms.OwnerSettings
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
);
GO

-- oms.OwnerWarehouseSettings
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
CREATE UNIQUE INDEX [UX_OwnerWarehouseSettings_Owner_Warehouse] ON [oms].[OwnerWarehouseSettings] ([OwnerId], [WarehouseId]);
GO

-- oms.WarehouseSettings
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
);
GO

-- oms.Shops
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
CREATE UNIQUE INDEX [UX_Shops_Channel_ExternalShop] ON [oms].[Shops] ([ChannelId], [ExternalShopId]) WHERE [ExternalShopId] IS NOT NULL;
GO

-- oms.ShopWarehouses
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
CREATE UNIQUE INDEX [UX_ShopWarehouses_Shop_Warehouse] ON [oms].[ShopWarehouses] ([ShopId], [WarehouseId]);
GO

/* --------------------------------------------------------------------------------------
   2. Product catalogue: listing master, channel listings, channel items, SKU mapping, bundles, price
   -------------------------------------------------------------------------------------- */

-- oms.ProductListings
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
CREATE UNIQUE INDEX [UX_ProductListings_Owner_Code] ON [oms].[ProductListings] ([OwnerId], [ListingCode]);
GO

-- oms.ProductListingItems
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
CREATE UNIQUE INDEX [UX_ProductListingItems_Listing_Product_Uom] ON [oms].[ProductListingItems] ([ProductListingId], [ProductId], [UomId]);
GO

-- oms.ProductListingImages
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
CREATE INDEX [IX_ProductListingImages_Listing] ON [oms].[ProductListingImages] ([ProductListingId], [SortOrder]);
GO

-- oms.ChannelListings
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
CREATE INDEX [IX_ChannelListings_Shop_Status] ON [oms].[ChannelListings] ([ShopId], [Status]);
GO

-- oms.ChannelItems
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
CREATE INDEX [IX_ChannelItems_SellerSku] ON [oms].[ChannelItems] ([SellerSku]) WHERE [SellerSku] IS NOT NULL;
GO

-- oms.SkuMappings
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
CREATE INDEX [IX_SkuMappings_Product] ON [oms].[SkuMappings] ([OwnerId], [ProductId]);
GO

-- oms.SkuMappingComponents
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
CREATE UNIQUE INDEX [UX_SkuMappingComponents_Mapping_Product] ON [oms].[SkuMappingComponents] ([SkuMappingId], [ProductId], [UomId]);
GO

-- oms.PriceRules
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
CREATE INDEX [IX_PriceRules_Lookup] ON [oms].[PriceRules] ([OwnerId], [ProductId], [ShopId], [ChannelId]);
GO

-- oms.OwnerProductPrices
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
CREATE UNIQUE INDEX [UX_OwnerProductPrices_Owner_Product_Uom] ON [oms].[OwnerProductPrices] ([OwnerId], [ProductId], [UomId]);
GO

/* --------------------------------------------------------------------------------------
   3. Promotions (per platform, scheduled)
   -------------------------------------------------------------------------------------- */

-- oms.Promotions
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
CREATE INDEX [IX_Promotions_Calendar] ON [oms].[Promotions] ([OwnerId], [StartsAt], [EndsAt]);
GO

-- oms.PromotionTiers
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
CREATE UNIQUE INDEX [UX_PromotionTiers_Promotion_TierNo] ON [oms].[PromotionTiers] ([PromotionId], [TierNo]);
GO

-- oms.PromotionShops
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
CREATE UNIQUE INDEX [UX_PromotionShops_Promotion_Shop] ON [oms].[PromotionShops] ([PromotionId], [ShopId]);
GO

-- oms.PromotionItems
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
CREATE INDEX [IX_PromotionItems_Promotion] ON [oms].[PromotionItems] ([PromotionId], [ProductId], [ShopId]);
GO

/* --------------------------------------------------------------------------------------
   4. Orders: channel order -> fulfillment order -> WMS sales order
   -------------------------------------------------------------------------------------- */

-- oms.ChannelOrders
--   The order as the channel sees it (1 row per platform order). Status is derived from its FulfillmentOrders.
CREATE TABLE [oms].[ChannelOrders] (
    [Id]                            UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelOrders_Id] DEFAULT (NEWID()),
    [OwnerId]                       UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]                        UNIQUEIDENTIFIER   NOT NULL,
    [ChannelId]                     UNIQUEIDENTIFIER   NOT NULL,
    [ExternalOrderId]               VARCHAR(100)       NOT NULL,  -- platform order id; generated for Manual/Import/API
    [ExternalOrderNumber]           VARCHAR(100)       NULL,
    [IntakeSource]                  VARCHAR(10)        NOT NULL CONSTRAINT [DF_ChannelOrders_IntakeSource] DEFAULT ('Platform'),
    [IdempotencyKey]                VARCHAR(100)       NULL,  -- required for Api intake
    [Status]                        VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelOrders_Status] DEFAULT ('Received'),
    [ExternalStatus]                VARCHAR(50)        NULL,  -- raw platform status
    [PlatformUpdatedAt]             DATETIME2          NULL,  -- ordering guard: older messages are skipped
    [OrderedAt]                     DATETIME2          NOT NULL,
    [PaidAt]                        DATETIME2          NULL,
    [ShipByDeadline]                DATETIME2          NULL,  -- platform SLA; WMS uses it for pick priority
    [PaymentMethod]                 VARCHAR(10)        NOT NULL CONSTRAINT [DF_ChannelOrders_PaymentMethod] DEFAULT ('Prepaid'),  -- Transfer = buyer pays by bank transfer and sends a slip (off-platform)
    [PaymentStatus]                 VARCHAR(15)        NOT NULL CONSTRAINT [DF_ChannelOrders_PaymentStatus] DEFAULT ('NotRequired'),
    [VerificationStatus]            VARCHAR(12)        NOT NULL CONSTRAINT [DF_ChannelOrders_VerificationStatus] DEFAULT ('NotChecked'),  -- outcome of the AI / rule checks
    [CodAmount]                     DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_CodAmount] DEFAULT (0),
    [Currency]                      VARCHAR(3)         NOT NULL CONSTRAINT [DF_ChannelOrders_Currency] DEFAULT ('THB'),
    [ItemsSubtotal]                 DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_ItemsSubtotal] DEFAULT (0),
    [ShippingFeeBuyer]              DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_ShippingFeeBuyer] DEFAULT (0),
    [SellerDiscount]                DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_SellerDiscount] DEFAULT (0),
    [PlatformDiscount]              DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_PlatformDiscount] DEFAULT (0),
    [TotalAmount]                   DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_TotalAmount] DEFAULT (0),
    [DeliveryMethod]                VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelOrders_DeliveryMethod] DEFAULT ('PlatformLogistics'),
    [PlatformCarrierName]           NVARCHAR(100)      NULL,
    [RecipientName]                 NVARCHAR(200)      NULL,  -- buyer PII block: masked by platform, purged by retention job
    [RecipientPhone]                VARCHAR(30)        NULL,
    [AddressLine]                   NVARCHAR(500)      NULL,  -- house no / building / road only - never the sub-district, district or province
    [PostalCode]                    VARCHAR(5)         NULL,
    [SubDistrictId]                 UNIQUEIDENTIFIER   NULL,  -- structured address: the single source for district + province
    [DistrictId]                    UNIQUEIDENTIFIER   NULL,
    [ProvinceId]                    UNIQUEIDENTIFIER   NULL,
    [SubDistrict]                   NVARCHAR(100)      NULL,  -- text as received from the platform (kept for audit / when not resolvable)
    [District]                      NVARCHAR(100)      NULL,
    [Province]                      NVARCHAR(100)      NULL,
    [AddressQuality]                VARCHAR(12)        NOT NULL CONSTRAINT [DF_ChannelOrders_AddressQuality] DEFAULT ('Raw'),  -- Structured = keyed via cascade; Parsed = platform text matched to master
    [Country]                       VARCHAR(2)         NOT NULL CONSTRAINT [DF_ChannelOrders_Country] DEFAULT ('TH'),
    [BuyerNote]                     NVARCHAR(1000)     NULL,
    [IsBuyerDataMasked]             BIT                NOT NULL CONSTRAINT [DF_ChannelOrders_IsBuyerDataMasked] DEFAULT (0),
    [BuyerDataPurgeAfter]           DATETIME2          NULL,
    [BuyerDataPurgedAt]             DATETIME2          NULL,
    [BuyerInvoiceRequested]         BIT                NOT NULL CONSTRAINT [DF_ChannelOrders_BuyerInvoiceRequested] DEFAULT (0),  -- platform flag: buyer asked for a tax invoice
    [CancelRequestedAt]             DATETIME2          NULL,
    [CancelReason]                  NVARCHAR(500)      NULL,
    [SourceInboundMessageId]        BIGINT             NULL,
    [ExternalBuyerId]               VARCHAR(100)       NULL,  -- platform buyer id (not PII by itself; used for repeat-buyer rules)
    [BuyerUsername]                 NVARCHAR(100)      NULL,  -- purged with buyer data
    [FulfilledBy]                   VARCHAR(10)        NOT NULL CONSTRAINT [DF_ChannelOrders_FulfilledBy] DEFAULT ('Seller'),  -- Platform = FBS / FBL / Fulfilled by TikTok: we do not pick it
    [DaysToShip]                    INT                NULL,
    [PickupDoneAt]                  DATETIME2          NULL,
    [EstDeliveryFrom]               DATETIME2          NULL,
    [EstDeliveryTo]                 DATETIME2          NULL,
    [ShippingFeeEstimated]          DECIMAL(18,2)      NULL,
    [ShippingFeeActual]             DECIMAL(18,2)      NULL,
    [ReverseShippingFee]            DECIMAL(18,2)      NULL,
    [ShippingFeeDiscountSeller]     DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_ShippingFeeDiscountSeller] DEFAULT (0),
    [ShippingFeeDiscountPlatform]   DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_ShippingFeeDiscountPlatform] DEFAULT (0),
    [VoucherSeller]                 DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_VoucherSeller] DEFAULT (0),
    [VoucherPlatform]               DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_VoucherPlatform] DEFAULT (0),
    [TaxAmount]                     DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrders_TaxAmount] DEFAULT (0),
    [ChargeableWeightGram]          INT                NULL,
    [CancelledBy]                   VARCHAR(30)        NULL,  -- buyer / seller / system / platform
    [IsSplitByPlatform]             BIT                NOT NULL CONSTRAINT [DF_ChannelOrders_IsSplitByPlatform] DEFAULT (0),
    [ExternalBookingId]             VARCHAR(100)       NULL,
    [OrderFlagsCsv]                 VARCHAR(200)       NULL,  -- Sample, PreOrder, Gift, International, ... as the platform flags them
    [SellerNote]                    NVARCHAR(1000)     NULL,
    [PlatformWarehouseCode]         VARCHAR(100)       NULL,
    [PlatformDataJson]              NVARCHAR(MAX)      NULL,  -- every remaining platform field, PII removed - nothing a platform sends is lost
    [CreatedAt]                     DATETIME2          NOT NULL CONSTRAINT [DF_ChannelOrders_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                     DATETIME2          NULL,
    [CreatedBy]                     UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                     UNIQUEIDENTIFIER   NULL,
    [Version]                       INT                NOT NULL CONSTRAINT [DF_ChannelOrders_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelOrders] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelOrders_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ChannelOrders_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ChannelOrders_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_ChannelOrders_SubDistrict] FOREIGN KEY ([SubDistrictId]) REFERENCES [master].[GeoSubDistricts] ([Id]),
    CONSTRAINT [FK_ChannelOrders_District] FOREIGN KEY ([DistrictId]) REFERENCES [master].[GeoDistricts] ([Id]),
    CONSTRAINT [FK_ChannelOrders_Province] FOREIGN KEY ([ProvinceId]) REFERENCES [master].[GeoProvinces] ([Id]),
    CONSTRAINT [FK_ChannelOrders_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelOrders_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelOrders_IntakeSource] CHECK ([IntakeSource] IN ('Platform', 'Manual', 'Import', 'Api')),
    CONSTRAINT [CK_ChannelOrders_Status] CHECK ([Status] IN ('Received', 'OnHold', 'Routed', 'InFulfillment', 'PartiallyShipped', 'Shipped', 'Delivered', 'CancelRequested', 'Cancelled', 'ReturnRequested', 'Returned')),
    CONSTRAINT [CK_ChannelOrders_PaymentMethod] CHECK ([PaymentMethod] IN ('Prepaid', 'COD', 'Transfer')),
    CONSTRAINT [CK_ChannelOrders_PaymentStatus] CHECK ([PaymentStatus] IN ('NotRequired', 'AwaitingSlip', 'Verifying', 'Verified', 'Rejected')),
    CONSTRAINT [CK_ChannelOrders_VerificationStatus] CHECK ([VerificationStatus] IN ('NotChecked', 'Passed', 'Flagged', 'Failed')),
    CONSTRAINT [CK_ChannelOrders_DeliveryMethod] CHECK ([DeliveryMethod] IN ('PlatformLogistics', 'Carrier', 'SelfPickup')),
    CONSTRAINT [CK_ChannelOrders_AddressQuality] CHECK ([AddressQuality] IN ('Structured', 'Parsed', 'Raw', 'Masked')),
    CONSTRAINT [CK_ChannelOrders_FulfilledBy] CHECK ([FulfilledBy] IN ('Seller', 'Platform')),
    CONSTRAINT [CK_ChannelOrders_Cod] CHECK (([PaymentMethod] = 'COD' AND [CodAmount] > 0) OR ([PaymentMethod] <> 'COD' AND [CodAmount] = 0))
);
CREATE UNIQUE INDEX [UX_ChannelOrders_Shop_ExternalOrder] ON [oms].[ChannelOrders] ([ShopId], [ExternalOrderId]);
CREATE UNIQUE INDEX [UX_ChannelOrders_Shop_IdempotencyKey] ON [oms].[ChannelOrders] ([ShopId], [IdempotencyKey]) WHERE [IdempotencyKey] IS NOT NULL;
CREATE INDEX [IX_ChannelOrders_Status_ShipBy] ON [oms].[ChannelOrders] ([Status], [ShipByDeadline]) INCLUDE ([OwnerId], [ShopId], [OrderedAt], [TotalAmount], [PaymentMethod]);
CREATE INDEX [IX_ChannelOrders_Owner_Status_OrderedAt] ON [oms].[ChannelOrders] ([OwnerId], [Status], [OrderedAt] DESC) INCLUDE ([ShopId], [ChannelId], [ExternalOrderNumber], [ShipByDeadline], [TotalAmount], [PaymentMethod], [DeliveryMethod]);
CREATE INDEX [IX_ChannelOrders_Owner_OrderedAt] ON [oms].[ChannelOrders] ([OwnerId], [OrderedAt] DESC);
CREATE INDEX [IX_ChannelOrders_Shop_OrderedAt] ON [oms].[ChannelOrders] ([ShopId], [OrderedAt] DESC) INCLUDE ([Status], [TotalAmount]);
CREATE INDEX [IX_ChannelOrders_Province] ON [oms].[ChannelOrders] ([ProvinceId], [OrderedAt] DESC) WHERE [ProvinceId] IS NOT NULL;
CREATE INDEX [IX_ChannelOrders_ExternalOrderNumber] ON [oms].[ChannelOrders] ([ExternalOrderNumber]) WHERE [ExternalOrderNumber] IS NOT NULL;
CREATE INDEX [IX_ChannelOrders_Verification] ON [oms].[ChannelOrders] ([VerificationStatus], [OrderedAt] DESC) WHERE [VerificationStatus] IN ('Flagged','Failed');
CREATE INDEX [IX_ChannelOrders_PurgeDue] ON [oms].[ChannelOrders] ([BuyerDataPurgeAfter]) WHERE [BuyerDataPurgedAt] IS NULL AND [BuyerDataPurgeAfter] IS NOT NULL;
GO

-- oms.ChannelOrderLines
--   Lines as sold on the channel (listing units, before mapping to warehouse products).
CREATE TABLE [oms].[ChannelOrderLines] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelOrderLines_Id] DEFAULT (NEWID()),
    [ChannelOrderId]        UNIQUEIDENTIFIER   NOT NULL,
    [LineNumber]            INT                NOT NULL,
    [ExternalLineId]        VARCHAR(100)       NULL,
    [ChannelItemId]         UNIQUEIDENTIFIER   NULL,
    [ExternalItemId]        VARCHAR(100)       NULL,
    [ExternalVariationId]   VARCHAR(100)       NULL,
    [SellerSku]             VARCHAR(100)       NULL,
    [ItemName]              NVARCHAR(500)      NOT NULL,
    [Quantity]              DECIMAL(18,4)      NOT NULL,
    [UnitPrice]             DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_UnitPrice] DEFAULT (0),
    [LineDiscount]          DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_LineDiscount] DEFAULT (0),
    [LineTotal]             DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_LineTotal] DEFAULT (0),
    [SkuMappingId]          UNIQUEIDENTIFIER   NULL,  -- mapping version used when the line was resolved
    [IsGift]                BIT                NOT NULL CONSTRAINT [DF_ChannelOrderLines_IsGift] DEFAULT (0),
    [Status]                VARCHAR(10)        NOT NULL CONSTRAINT [DF_ChannelOrderLines_Status] DEFAULT ('Active'),
    [ExternalPackageId]     VARCHAR(100)       NULL,  -- platform package the line belongs to
    [OriginalPrice]         DECIMAL(18,2)      NULL,
    [PlatformDiscount]      DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_PlatformDiscount] DEFAULT (0),
    [WeightKg]              DECIMAL(10,3)      NULL,
    [PromotionType]         VARCHAR(40)        NULL,
    [ExternalPromotionId]   VARCHAR(100)       NULL,
    [IsAddOnDeal]           BIT                NOT NULL CONSTRAINT [DF_ChannelOrderLines_IsAddOnDeal] DEFAULT (0),
    [IsMainItem]            BIT                NOT NULL CONSTRAINT [DF_ChannelOrderLines_IsMainItem] DEFAULT (0),
    [CancelledQty]          DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_CancelledQty] DEFAULT (0),
    [ReturnedQty]           DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_ChannelOrderLines_ReturnedQty] DEFAULT (0),
    [PlatformDataJson]      NVARCHAR(MAX)      NULL,
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_ChannelOrderLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_ChannelOrderLines_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelOrderLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelOrderLines_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ChannelOrderLines_ChannelItem] FOREIGN KEY ([ChannelItemId]) REFERENCES [oms].[ChannelItems] ([Id]),
    CONSTRAINT [FK_ChannelOrderLines_SkuMapping] FOREIGN KEY ([SkuMappingId]) REFERENCES [oms].[SkuMappings] ([Id]),
    CONSTRAINT [FK_ChannelOrderLines_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelOrderLines_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelOrderLines_Status] CHECK ([Status] IN ('Active', 'Cancelled')),
    CONSTRAINT [CK_ChannelOrderLines_Quantity] CHECK ([Quantity] > 0)
);
CREATE UNIQUE INDEX [UX_ChannelOrderLines_Order_LineNumber] ON [oms].[ChannelOrderLines] ([ChannelOrderId], [LineNumber]);
CREATE INDEX [IX_ChannelOrderLines_ChannelItem] ON [oms].[ChannelOrderLines] ([ChannelItemId]);
GO

-- oms.ChannelOrderHolds
--   Why an order is OnHold. Coded reasons give one work queue per cause; resolving the last open hold releases the order.
CREATE TABLE [oms].[ChannelOrderHolds] (
    [Id]                       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelOrderHolds_Id] DEFAULT (NEWID()),
    [ChannelOrderId]           UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderLineId]       UNIQUEIDENTIFIER   NULL,
    [ReasonCode]               VARCHAR(30)        NOT NULL,
    [Detail]                   NVARCHAR(500)      NULL,
    [Status]                   VARCHAR(10)        NOT NULL CONSTRAINT [DF_ChannelOrderHolds_Status] DEFAULT ('Open'),
    [ResolutionAction]         VARCHAR(20)        NULL,
    [RelatedTransferOrderId]   UNIQUEIDENTIFIER   NULL,
    [ResolvedAt]               DATETIME2          NULL,
    [ResolvedBy]               UNIQUEIDENTIFIER   NULL,
    [CreatedAt]                DATETIME2          NOT NULL CONSTRAINT [DF_ChannelOrderHolds_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                DATETIME2          NULL,
    [CreatedBy]                UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                UNIQUEIDENTIFIER   NULL,
    [Version]                  INT                NOT NULL CONSTRAINT [DF_ChannelOrderHolds_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelOrderHolds] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelOrderHolds_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ChannelOrderHolds_ChannelOrderLine] FOREIGN KEY ([ChannelOrderLineId]) REFERENCES [oms].[ChannelOrderLines] ([Id]),
    CONSTRAINT [FK_ChannelOrderHolds_RelatedTransferOrder] FOREIGN KEY ([RelatedTransferOrderId]) REFERENCES [inventory].[TransferOrders] ([Id]),
    CONSTRAINT [FK_ChannelOrderHolds_ResolvedBy] FOREIGN KEY ([ResolvedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelOrderHolds_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelOrderHolds_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelOrderHolds_ReasonCode] CHECK ([ReasonCode] IN ('UnmappedSku', 'InsufficientStock', 'SplitNotAllowed', 'AwaitingSplitDecision', 'InvalidAddress', 'CodLimitExceeded', 'PaymentUnverified', 'AiFlagged', 'ShopNotActive', 'DuplicateSuspect', 'ManualHold', 'Other')),
    CONSTRAINT [CK_ChannelOrderHolds_Status] CHECK ([Status] IN ('Open', 'Resolved', 'Dismissed')),
    CONSTRAINT [CK_ChannelOrderHolds_ResolutionAction] CHECK ([ResolutionAction] IS NULL OR [ResolutionAction] IN ('Mapped', 'Split', 'TransferCreated', 'Edited', 'Released', 'Cancelled'))
);
CREATE INDEX [IX_ChannelOrderHolds_Queue] ON [oms].[ChannelOrderHolds] ([Status], [ReasonCode]);
CREATE INDEX [IX_ChannelOrderHolds_Order] ON [oms].[ChannelOrderHolds] ([ChannelOrderId]);
GO

-- oms.ChannelOrderStatusHistory
--   Append-only status trail.
CREATE TABLE [oms].[ChannelOrderStatusHistory] (
    [Id]               BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelOrderId]   UNIQUEIDENTIFIER   NOT NULL,
    [FromStatus]       VARCHAR(20)        NULL,
    [ToStatus]         VARCHAR(20)        NOT NULL,
    [Source]           VARCHAR(10)        NOT NULL,
    [Note]             NVARCHAR(500)      NULL,
    [ChangedAt]        DATETIME2          NOT NULL CONSTRAINT [DF_ChannelOrderStatusHistory_ChangedAt] DEFAULT (SYSUTCDATETIME()),
    [ChangedBy]        UNIQUEIDENTIFIER   NULL,
    CONSTRAINT [PK_ChannelOrderStatusHistory] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelOrderStatusHistory_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ChannelOrderStatusHistory_ChangedBy] FOREIGN KEY ([ChangedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelOrderStatusHistory_Source] CHECK ([Source] IN ('Platform', 'System', 'User'))
);
CREATE INDEX [IX_ChannelOrderStatusHistory_Order] ON [oms].[ChannelOrderStatusHistory] ([ChannelOrderId], [ChangedAt]);
GO

-- oms.ChannelOrderFees
--   Fee/charge lines exactly as the platform itemises them (not forced into one shape). Captured from day one; reconciliation uses them later.
CREATE TABLE [oms].[ChannelOrderFees] (
    [Id]               BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelOrderId]   UNIQUEIDENTIFIER   NOT NULL,
    [FeeType]          VARCHAR(60)        NOT NULL,  -- platform fee code as-is
    [FeeName]          NVARCHAR(200)      NULL,
    [Amount]           DECIMAL(18,2)      NOT NULL,
    [Source]           VARCHAR(12)        NOT NULL CONSTRAINT [DF_ChannelOrderFees_Source] DEFAULT ('Order'),
    [CreatedAt]        DATETIME2          NOT NULL CONSTRAINT [DF_ChannelOrderFees_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ChannelOrderFees] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelOrderFees_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_ChannelOrderFees_Source] CHECK ([Source] IN ('Order', 'Settlement'))
);
CREATE INDEX [IX_ChannelOrderFees_Order] ON [oms].[ChannelOrderFees] ([ChannelOrderId]);
GO

-- oms.FulfillmentOrders
--   The part of a channel order shipped from ONE warehouse. 1 ChannelOrder -> N FulfillmentOrders; 1 FulfillmentOrder -> 1 outbound.SalesOrder.
CREATE TABLE [oms].[FulfillmentOrders] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_FulfillmentOrders_Id] DEFAULT (NEWID()),
    [FulfillmentNumber]      VARCHAR(50)        NOT NULL,  -- FO-YYYYMMDD-NNNN
    [ChannelOrderId]         UNIQUEIDENTIFIER   NOT NULL,
    [Sequence]               INT                NOT NULL CONSTRAINT [DF_FulfillmentOrders_Sequence] DEFAULT (1),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [WarehouseId]            UNIQUEIDENTIFIER   NOT NULL,
    [SalesOrderId]           UNIQUEIDENTIFIER   NULL,  -- set when WMS accepts it
    [Status]                 VARCHAR(20)        NOT NULL CONSTRAINT [DF_FulfillmentOrders_Status] DEFAULT ('Pending'),
    [DeliveryMethod]         VARCHAR(20)        NOT NULL,
    [CodAmount]              DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_FulfillmentOrders_CodAmount] DEFAULT (0),
    [RoutingStrategy]        VARCHAR(40)        NULL,  -- strategy that produced this split
    [RoutedAt]               DATETIME2          NULL,
    [CancelRequestedAt]      DATETIME2          NULL,
    [WmsCancelResult]        VARCHAR(20)        NULL,  -- two-step cancel: WMS answers
    [WmsCancelConfirmedAt]   DATETIME2          NULL,
    [ShippedAt]              DATETIME2          NULL,
    [DeliveredAt]            DATETIME2          NULL,
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_FulfillmentOrders_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_FulfillmentOrders_Version] DEFAULT (0),
    CONSTRAINT [PK_FulfillmentOrders] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_FulfillmentOrders_FulfillmentNumber] UNIQUE ([FulfillmentNumber]),
    CONSTRAINT [FK_FulfillmentOrders_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]),
    CONSTRAINT [FK_FulfillmentOrders_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_FulfillmentOrders_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_FulfillmentOrders_SalesOrder] FOREIGN KEY ([SalesOrderId]) REFERENCES [outbound].[SalesOrders] ([Id]),
    CONSTRAINT [FK_FulfillmentOrders_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_FulfillmentOrders_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_FulfillmentOrders_Status] CHECK ([Status] IN ('Pending', 'SentToWms', 'Allocated', 'Picking', 'Packed', 'ReadyToShip', 'Shipped', 'Delivered', 'CancelRequested', 'Cancelled', 'Returned')),
    CONSTRAINT [CK_FulfillmentOrders_DeliveryMethod] CHECK ([DeliveryMethod] IN ('PlatformLogistics', 'Carrier', 'SelfPickup')),
    CONSTRAINT [CK_FulfillmentOrders_WmsCancelResult] CHECK ([WmsCancelResult] IS NULL OR [WmsCancelResult] IN ('Stopped', 'AlreadyShipped'))
);
CREATE UNIQUE INDEX [UX_FulfillmentOrders_Order_Sequence] ON [oms].[FulfillmentOrders] ([ChannelOrderId], [Sequence]);
CREATE UNIQUE INDEX [UX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders] ([SalesOrderId]) WHERE [SalesOrderId] IS NOT NULL;
CREATE INDEX [IX_FulfillmentOrders_Warehouse_Status] ON [oms].[FulfillmentOrders] ([WarehouseId], [Status]) INCLUDE ([ChannelOrderId], [OwnerId]);
CREATE INDEX [IX_FulfillmentOrders_Owner_Status] ON [oms].[FulfillmentOrders] ([OwnerId], [Status]);
GO

-- oms.FulfillmentOrderLines
--   Warehouse-level lines (bundles already exploded into components). Mirrors outbound.SalesOrderLines keys.
CREATE TABLE [oms].[FulfillmentOrderLines] (
    [Id]                       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_FulfillmentOrderLines_Id] DEFAULT (NEWID()),
    [FulfillmentOrderId]       UNIQUEIDENTIFIER   NOT NULL,
    [LineNumber]               INT                NOT NULL,
    [ChannelOrderLineId]       UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]                UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]                  UNIQUEIDENTIFIER   NOT NULL,
    [UomId]                    UNIQUEIDENTIFIER   NOT NULL,
    [Quantity]                 DECIMAL(18,4)      NOT NULL,
    [FromBundleSkuMappingId]   UNIQUEIDENTIFIER   NULL,  -- set when the line is a bundle component
    [SalesOrderLineId]         UNIQUEIDENTIFIER   NULL,
    CONSTRAINT [PK_FulfillmentOrderLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_FulfillmentOrderLines_ChannelOrderLine] FOREIGN KEY ([ChannelOrderLineId]) REFERENCES [oms].[ChannelOrderLines] ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_FromBundleSkuMapping] FOREIGN KEY ([FromBundleSkuMappingId]) REFERENCES [oms].[SkuMappings] ([Id]),
    CONSTRAINT [FK_FulfillmentOrderLines_SalesOrderLine] FOREIGN KEY ([SalesOrderLineId]) REFERENCES [outbound].[SalesOrderLines] ([Id]),
    CONSTRAINT [CK_FulfillmentOrderLines_Quantity] CHECK ([Quantity] > 0)
);
CREATE UNIQUE INDEX [UX_FulfillmentOrderLines_FO_LineNumber] ON [oms].[FulfillmentOrderLines] ([FulfillmentOrderId], [LineNumber]);
CREATE INDEX [IX_FulfillmentOrderLines_Reserved] ON [oms].[FulfillmentOrderLines] ([OwnerId], [ProductId]);
GO

/* --------------------------------------------------------------------------------------
   4b. AI-assisted verification of orders and payment slips (rules are configured, AI extracts + checks, a person decides on anything flagged)
   -------------------------------------------------------------------------------------- */

-- oms.OwnerBankAccounts
--   Accounts an Owner receives transfers into - the reference for the 'receiver account must match' rule. Number encrypted; only last 4 shown.
CREATE TABLE [oms].[OwnerBankAccounts] (
    [Id]                       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerBankAccounts_Id] DEFAULT (NEWID()),
    [OwnerId]                  UNIQUEIDENTIFIER   NOT NULL,
    [BankCode]                 VARCHAR(20)        NOT NULL,
    [AccountName]              NVARCHAR(200)      NOT NULL,
    [AccountNumberEncrypted]   VARBINARY(MAX)     NOT NULL,
    [AccountLast4]             VARCHAR(4)         NOT NULL,
    [IsActive]                 BIT                NOT NULL CONSTRAINT [DF_OwnerBankAccounts_IsActive] DEFAULT (1),
    [CreatedAt]                DATETIME2          NOT NULL CONSTRAINT [DF_OwnerBankAccounts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                DATETIME2          NULL,
    [CreatedBy]                UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                UNIQUEIDENTIFIER   NULL,
    [Version]                  INT                NOT NULL CONSTRAINT [DF_OwnerBankAccounts_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerBankAccounts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerBankAccounts_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerBankAccounts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerBankAccounts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE INDEX [IX_OwnerBankAccounts_Owner] ON [oms].[OwnerBankAccounts] ([OwnerId], [IsActive]);
GO

-- oms.VerificationRules
--   A configured condition. Built-in types take parameters; Custom takes a plain-language condition the AI evaluates. Most specific scope wins (Shop > Owner > all).
CREATE TABLE [oms].[VerificationRules] (
    [Id]                  UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_VerificationRules_Id] DEFAULT (NEWID()),
    [OwnerId]             UNIQUEIDENTIFIER   NULL,
    [ShopId]              UNIQUEIDENTIFIER   NULL,
    [Name]                NVARCHAR(200)      NOT NULL,
    [RuleType]            VARCHAR(25)        NOT NULL,
    [ParamsJson]          NVARCHAR(MAX)      NULL,  -- e.g. {"toleranceBaht":0,"maxAgeHours":48}
    [ConditionText]       NVARCHAR(MAX)      NULL,  -- Custom only: the condition in plain language
    [OnFail]              VARCHAR(12)        NOT NULL CONSTRAINT [DF_VerificationRules_OnFail] DEFAULT ('Hold'),  -- what a failed check does to the order
    [OnPassAutoRelease]   BIT                NOT NULL CONSTRAINT [DF_VerificationRules_OnPassAutoRelease] DEFAULT (0),  -- all rules pass -> release without a person
    [MinConfidencePct]    DECIMAL(5,2)       NOT NULL CONSTRAINT [DF_VerificationRules_MinConfidencePct] DEFAULT (90),  -- below this the result is treated as Flag, never as Pass
    [Priority]            INT                NOT NULL CONSTRAINT [DF_VerificationRules_Priority] DEFAULT (100),
    [IsActive]            BIT                NOT NULL CONSTRAINT [DF_VerificationRules_IsActive] DEFAULT (1),
    [CreatedAt]           DATETIME2          NOT NULL CONSTRAINT [DF_VerificationRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]           DATETIME2          NULL,
    [CreatedBy]           UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]           UNIQUEIDENTIFIER   NULL,
    [Version]             INT                NOT NULL CONSTRAINT [DF_VerificationRules_Version] DEFAULT (0),
    CONSTRAINT [PK_VerificationRules] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_VerificationRules_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_VerificationRules_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_VerificationRules_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_VerificationRules_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_VerificationRules_RuleType] CHECK ([RuleType] IN ('SlipAmountMatch', 'SlipDateWithin', 'SlipReceiverAccount', 'SlipDuplicate', 'AddressComplete', 'HighValue', 'QuantityAnomaly', 'RepeatRefuser', 'Custom')),
    CONSTRAINT [CK_VerificationRules_OnFail] CHECK ([OnFail] IN ('Flag', 'Hold', 'Reject'))
);
CREATE INDEX [IX_VerificationRules_Scope] ON [oms].[VerificationRules] ([OwnerId], [ShopId], [IsActive]);
GO

-- oms.PaymentSlips
--   A transfer slip attached to an order, with what the AI read from it. The image stays in documents.Files; sender data is stored masked.
CREATE TABLE [oms].[PaymentSlips] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PaymentSlips_Id] DEFAULT (NEWID()),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderId]         UNIQUEIDENTIFIER   NOT NULL,
    [FileId]                 UNIQUEIDENTIFIER   NOT NULL,
    [Source]                 VARCHAR(10)        NOT NULL CONSTRAINT [DF_PaymentSlips_Source] DEFAULT ('Upload'),
    [ExtractedAmount]        DECIMAL(18,2)      NULL,
    [ExtractedPaidAt]        DATETIME2          NULL,
    [ExtractedRef]           VARCHAR(100)       NULL,  -- bank transaction reference (duplicate detection)
    [ExtractedBank]          VARCHAR(50)        NULL,
    [ReceiverAccountLast4]   VARCHAR(4)         NULL,
    [ReceiverName]           NVARCHAR(200)      NULL,
    [SenderNameMasked]       NVARCHAR(200)      NULL,
    [ConfidencePct]          DECIMAL(5,2)       NULL,
    [DuplicateOfSlipId]      UNIQUEIDENTIFIER   NULL,
    [MatchStatus]            VARCHAR(15)        NOT NULL CONSTRAINT [DF_PaymentSlips_MatchStatus] DEFAULT ('Pending'),  -- Approved/Rejected = decided by a person
    [ReviewedBy]             UNIQUEIDENTIFIER   NULL,
    [ReviewedAt]             DATETIME2          NULL,
    [ReviewNote]             NVARCHAR(500)      NULL,
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_PaymentSlips_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_PaymentSlips_Version] DEFAULT (0),
    CONSTRAINT [PK_PaymentSlips] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PaymentSlips_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_PaymentSlips_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]),
    CONSTRAINT [FK_PaymentSlips_File] FOREIGN KEY ([FileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_PaymentSlips_DuplicateOfSlip] FOREIGN KEY ([DuplicateOfSlipId]) REFERENCES [oms].[PaymentSlips] ([Id]),
    CONSTRAINT [FK_PaymentSlips_ReviewedBy] FOREIGN KEY ([ReviewedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PaymentSlips_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PaymentSlips_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PaymentSlips_Source] CHECK ([Source] IN ('Upload', 'Chat', 'Api')),
    CONSTRAINT [CK_PaymentSlips_MatchStatus] CHECK ([MatchStatus] IN ('Pending', 'Matched', 'Mismatch', 'Duplicate', 'Unreadable', 'Approved', 'Rejected'))
);
CREATE INDEX [IX_PaymentSlips_Order] ON [oms].[PaymentSlips] ([ChannelOrderId]);
CREATE INDEX [IX_PaymentSlips_Ref] ON [oms].[PaymentSlips] ([OwnerId], [ExtractedRef]) WHERE [ExtractedRef] IS NOT NULL;
CREATE INDEX [IX_PaymentSlips_Queue] ON [oms].[PaymentSlips] ([MatchStatus], [CreatedAt]);
GO

-- oms.OrderVerifications
--   One row per rule per check: result, reason, confidence, and any human override. The audit trail of every AI decision.
CREATE TABLE [oms].[OrderVerifications] (
    [Id]                   BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelOrderId]       UNIQUEIDENTIFIER   NOT NULL,
    [VerificationRuleId]   UNIQUEIDENTIFIER   NOT NULL,
    [PaymentSlipId]        UNIQUEIDENTIFIER   NULL,
    [Result]               VARCHAR(10)        NOT NULL,
    [Detail]               NVARCHAR(1000)     NULL,  -- human-readable reason shown to the reviewer
    [ConfidencePct]        DECIMAL(5,2)       NULL,
    [ModelName]            VARCHAR(60)        NULL,
    [CheckedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_OrderVerifications_CheckedAt] DEFAULT (SYSUTCDATETIME()),
    [OverriddenBy]         UNIQUEIDENTIFIER   NULL,
    [OverriddenAt]         DATETIME2          NULL,
    [OverrideNote]         NVARCHAR(500)      NULL,
    CONSTRAINT [PK_OrderVerifications] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OrderVerifications_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_OrderVerifications_VerificationRule] FOREIGN KEY ([VerificationRuleId]) REFERENCES [oms].[VerificationRules] ([Id]),
    CONSTRAINT [FK_OrderVerifications_PaymentSlip] FOREIGN KEY ([PaymentSlipId]) REFERENCES [oms].[PaymentSlips] ([Id]),
    CONSTRAINT [FK_OrderVerifications_OverriddenBy] FOREIGN KEY ([OverriddenBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OrderVerifications_Result] CHECK ([Result] IN ('Pass', 'Flag', 'Fail', 'Error'))
);
CREATE INDEX [IX_OrderVerifications_Order] ON [oms].[OrderVerifications] ([ChannelOrderId], [CheckedAt]);
GO

/* --------------------------------------------------------------------------------------
   5. Stock sync (outbound only; WMS ledger is the single source of truth)
   -------------------------------------------------------------------------------------- */

-- oms.StockBufferRules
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
CREATE UNIQUE INDEX [UX_StockBufferRules_Scope] ON [oms].[StockBufferRules] ([OwnerId], [ShopId], [ProductId]);
GO

-- oms.ShopStockAllocations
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
CREATE UNIQUE INDEX [UX_ShopStockAllocations_Shop_Product] ON [oms].[ShopStockAllocations] ([ShopId], [ProductId]);
GO

-- oms.ChannelStockLevels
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
CREATE INDEX [IX_ChannelStockLevels_NeedsPush] ON [oms].[ChannelStockLevels] ([NeedsPush], [LastComputedAt]) WHERE [NeedsPush] = 1;
GO

-- oms.StockSyncLog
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
CREATE INDEX [IX_StockSyncLog_CreatedAt] ON [oms].[StockSyncLog] ([CreatedAt]);
GO

/* --------------------------------------------------------------------------------------
   6. Shipping: carrier accounts, parcels, manifests, self-pickup, COD
   -------------------------------------------------------------------------------------- */

-- shipping.CarrierAccounts
--   A contract/account with a carrier. OwnerId NULL = operator shared account. CodRemitTo decides who receives COD money.
CREATE TABLE [shipping].[CarrierAccounts] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_CarrierAccounts_Id] DEFAULT (NEWID()),
    [CarrierId]              UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]                UNIQUEIDENTIFIER   NULL,
    [AccountCode]            VARCHAR(50)        NOT NULL,
    [AccountName]            NVARCHAR(200)      NOT NULL,
    [CredentialsEncrypted]   VARBINARY(MAX)     NULL,
    [CodEnabled]             BIT                NOT NULL CONSTRAINT [DF_CarrierAccounts_CodEnabled] DEFAULT (0),
    [CodRemitTo]             VARCHAR(10)        NOT NULL CONSTRAINT [DF_CarrierAccounts_CodRemitTo] DEFAULT ('None'),  -- Owner = money goes straight to the client (preferred)
    [IsDefault]              BIT                NOT NULL CONSTRAINT [DF_CarrierAccounts_IsDefault] DEFAULT (0),
    [IsActive]               BIT                NOT NULL CONSTRAINT [DF_CarrierAccounts_IsActive] DEFAULT (1),
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_CarrierAccounts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_CarrierAccounts_Version] DEFAULT (0),
    CONSTRAINT [PK_CarrierAccounts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_CarrierAccounts_Carrier] FOREIGN KEY ([CarrierId]) REFERENCES [master].[Carriers] ([Id]),
    CONSTRAINT [FK_CarrierAccounts_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_CarrierAccounts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_CarrierAccounts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_CarrierAccounts_CodRemitTo] CHECK ([CodRemitTo] IN ('None', 'Owner', 'Operator'))
);
CREATE UNIQUE INDEX [UX_CarrierAccounts_Carrier_Code] ON [shipping].[CarrierAccounts] ([CarrierId], [AccountCode]);
CREATE INDEX [IX_CarrierAccounts_Owner] ON [shipping].[CarrierAccounts] ([OwnerId], [IsActive]);
GO

-- shipping.CarrierSelectionRules
--   Off-platform orders: ordered rules that pick the carrier account. First match wins.
CREATE TABLE [shipping].[CarrierSelectionRules] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_CarrierSelectionRules_Id] DEFAULT (NEWID()),
    [OwnerId]            UNIQUEIDENTIFIER   NULL,  -- NULL = default for all owners
    [Priority]           INT                NOT NULL CONSTRAINT [DF_CarrierSelectionRules_Priority] DEFAULT (100),
    [Province]           NVARCHAR(100)      NULL,
    [PostalCodeFrom]     VARCHAR(10)        NULL,
    [PostalCodeTo]       VARCHAR(10)        NULL,
    [WeightFromKg]       DECIMAL(10,3)      NULL,
    [WeightToKg]         DECIMAL(10,3)      NULL,  -- exclusive
    [IsCod]              BIT                NULL,
    [Strategy]           VARCHAR(15)        NOT NULL CONSTRAINT [DF_CarrierSelectionRules_Strategy] DEFAULT ('FixedCarrier'),
    [CarrierAccountId]   UNIQUEIDENTIFIER   NULL,
    [IsActive]           BIT                NOT NULL CONSTRAINT [DF_CarrierSelectionRules_IsActive] DEFAULT (1),
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_CarrierSelectionRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]          DATETIME2          NULL,
    [CreatedBy]          UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER   NULL,
    [Version]            INT                NOT NULL CONSTRAINT [DF_CarrierSelectionRules_Version] DEFAULT (0),
    CONSTRAINT [PK_CarrierSelectionRules] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_CarrierSelectionRules_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_CarrierSelectionRules_CarrierAccount] FOREIGN KEY ([CarrierAccountId]) REFERENCES [shipping].[CarrierAccounts] ([Id]),
    CONSTRAINT [FK_CarrierSelectionRules_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_CarrierSelectionRules_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_CarrierSelectionRules_Strategy] CHECK ([Strategy] IN ('FixedCarrier', 'Cheapest'))
);
CREATE INDEX [IX_CarrierSelectionRules_Owner_Priority] ON [shipping].[CarrierSelectionRules] ([OwnerId], [Priority]);
GO

-- shipping.Manifests
--   Handover list per carrier pickup; the driver signs it.
CREATE TABLE [shipping].[Manifests] (
    [Id]                UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Manifests_Id] DEFAULT (NEWID()),
    [ManifestNumber]    VARCHAR(50)        NOT NULL,
    [WarehouseId]       UNIQUEIDENTIFIER   NOT NULL,
    [CarrierId]         UNIQUEIDENTIFIER   NULL,
    [CarrierNameText]   NVARCHAR(100)      NULL,  -- platform logistics name when no master carrier
    [Status]            VARCHAR(12)        NOT NULL CONSTRAINT [DF_Manifests_Status] DEFAULT ('Open'),
    [ParcelCount]       INT                NOT NULL CONSTRAINT [DF_Manifests_ParcelCount] DEFAULT (0),
    [HandedOverAt]      DATETIME2          NULL,
    [DriverName]        NVARCHAR(100)      NULL,
    [SignatureFileId]   UNIQUEIDENTIFIER   NULL,
    [CreatedAt]         DATETIME2          NOT NULL CONSTRAINT [DF_Manifests_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2          NULL,
    [CreatedBy]         UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER   NULL,
    [Version]           INT                NOT NULL CONSTRAINT [DF_Manifests_Version] DEFAULT (0),
    CONSTRAINT [PK_Manifests] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Manifests_ManifestNumber] UNIQUE ([ManifestNumber]),
    CONSTRAINT [FK_Manifests_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_Manifests_Carrier] FOREIGN KEY ([CarrierId]) REFERENCES [master].[Carriers] ([Id]),
    CONSTRAINT [FK_Manifests_SignatureFile] FOREIGN KEY ([SignatureFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_Manifests_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Manifests_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Manifests_Status] CHECK ([Status] IN ('Open', 'Closed', 'HandedOver'))
);
GO

-- shipping.Parcels
--   One physical box with its label/tracking. Platform orders: label from the platform. Off-platform: label from the carrier.
CREATE TABLE [shipping].[Parcels] (
    [Id]                        UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Parcels_Id] DEFAULT (NEWID()),
    [ParcelNumber]              VARCHAR(50)        NOT NULL,
    [FulfillmentOrderId]        UNIQUEIDENTIFIER   NOT NULL,
    [ShipmentId]                UNIQUEIDENTIFIER   NULL,
    [CartonId]                  UNIQUEIDENTIFIER   NULL,
    [LabelSource]               VARCHAR(10)        NOT NULL,
    [CarrierId]                 UNIQUEIDENTIFIER   NULL,
    [CarrierAccountId]          UNIQUEIDENTIFIER   NULL,
    [CarrierNameText]           NVARCHAR(100)      NULL,
    [TrackingNumber]            VARCHAR(100)       NULL,
    [ExternalPackageId]         VARCHAR(100)       NULL,  -- Shopee package_number / Lazada package_id / TikTok package id
    [LogisticsChannelId]        VARCHAR(100)       NULL,
    [PlatformLogisticsStatus]   VARCHAR(50)        NULL,
    [SortingGroup]              VARCHAR(50)        NULL,
    [WeightKg]                  DECIMAL(10,3)      NULL,  -- actual, weighed at pack
    [LengthCm]                  DECIMAL(10,2)      NULL,
    [WidthCm]                   DECIMAL(10,2)      NULL,
    [HeightCm]                  DECIMAL(10,2)      NULL,
    [VolumetricWeightKg]        DECIMAL(10,3)      NULL,
    [LabelStatus]               VARCHAR(15)        NOT NULL CONSTRAINT [DF_Parcels_LabelStatus] DEFAULT ('NotRequested'),
    [LabelRequestedAt]          DATETIME2          NULL,
    [LabelFileId]               UNIQUEIDENTIFIER   NULL,
    [Status]                    VARCHAR(20)        NOT NULL CONSTRAINT [DF_Parcels_Status] DEFAULT ('Created'),
    [ShippingCost]              DECIMAL(18,2)      NULL,  -- actual cost, billed to the Owner (pass-through)
    [CodAmount]                 DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_Parcels_CodAmount] DEFAULT (0),
    [ManifestId]                UNIQUEIDENTIFIER   NULL,
    [HandedOverAt]              DATETIME2          NULL,
    [DeliveredAt]               DATETIME2          NULL,
    [CreatedAt]                 DATETIME2          NOT NULL CONSTRAINT [DF_Parcels_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                 DATETIME2          NULL,
    [CreatedBy]                 UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                 UNIQUEIDENTIFIER   NULL,
    [Version]                   INT                NOT NULL CONSTRAINT [DF_Parcels_Version] DEFAULT (0),
    CONSTRAINT [PK_Parcels] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Parcels_ParcelNumber] UNIQUE ([ParcelNumber]),
    CONSTRAINT [FK_Parcels_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]),
    CONSTRAINT [FK_Parcels_Shipment] FOREIGN KEY ([ShipmentId]) REFERENCES [outbound].[Shipments] ([Id]),
    CONSTRAINT [FK_Parcels_Carton] FOREIGN KEY ([CartonId]) REFERENCES [outbound].[Cartons] ([Id]),
    CONSTRAINT [FK_Parcels_Carrier] FOREIGN KEY ([CarrierId]) REFERENCES [master].[Carriers] ([Id]),
    CONSTRAINT [FK_Parcels_CarrierAccount] FOREIGN KEY ([CarrierAccountId]) REFERENCES [shipping].[CarrierAccounts] ([Id]),
    CONSTRAINT [FK_Parcels_LabelFile] FOREIGN KEY ([LabelFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_Parcels_Manifest] FOREIGN KEY ([ManifestId]) REFERENCES [shipping].[Manifests] ([Id]),
    CONSTRAINT [FK_Parcels_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Parcels_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Parcels_LabelSource] CHECK ([LabelSource] IN ('Platform', 'Carrier', 'None')),
    CONSTRAINT [CK_Parcels_LabelStatus] CHECK ([LabelStatus] IN ('NotRequested', 'Requested', 'Ready', 'Failed', 'Cancelled')),
    CONSTRAINT [CK_Parcels_Status] CHECK ([Status] IN ('Created', 'LabelReady', 'HandedOver', 'InTransit', 'Delivered', 'Returning', 'ReturnedToSender', 'Lost', 'Cancelled'))
);
CREATE INDEX [IX_Parcels_Tracking] ON [shipping].[Parcels] ([TrackingNumber]) WHERE [TrackingNumber] IS NOT NULL;
CREATE INDEX [IX_Parcels_FulfillmentOrder] ON [shipping].[Parcels] ([FulfillmentOrderId]);
CREATE INDEX [IX_Parcels_Status] ON [shipping].[Parcels] ([Status], [HandedOverAt]) INCLUDE ([CarrierId], [TrackingNumber]);
CREATE UNIQUE INDEX [UX_Parcels_Carton] ON [shipping].[Parcels] ([CartonId]) WHERE [CartonId] IS NOT NULL;
GO

-- shipping.ParcelTrackingEvents
--   Tracking timeline from platform/carrier.
CREATE TABLE [shipping].[ParcelTrackingEvents] (
    [Id]            BIGINT             IDENTITY(1,1) NOT NULL,
    [ParcelId]      UNIQUEIDENTIFIER   NOT NULL,
    [EventCode]     VARCHAR(50)        NOT NULL,
    [Description]   NVARCHAR(500)      NULL,
    [Location]      NVARCHAR(200)      NULL,
    [OccurredAt]    DATETIME2          NOT NULL,
    [ReceivedAt]    DATETIME2          NOT NULL CONSTRAINT [DF_ParcelTrackingEvents_ReceivedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ParcelTrackingEvents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ParcelTrackingEvents_Parcel] FOREIGN KEY ([ParcelId]) REFERENCES [shipping].[Parcels] ([Id]) ON DELETE CASCADE
);
CREATE UNIQUE INDEX [UX_ParcelTrackingEvents_Dedup] ON [shipping].[ParcelTrackingEvents] ([ParcelId], [EventCode], [OccurredAt]);
GO

-- shipping.PickupHandovers
--   Self-pickup at the warehouse: no carrier, no tracking. Verified by pickup code + signature.
CREATE TABLE [shipping].[PickupHandovers] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PickupHandovers_Id] DEFAULT (NEWID()),
    [FulfillmentOrderId]   UNIQUEIDENTIFIER   NOT NULL,
    [PickupCode]           VARCHAR(12)        NOT NULL,
    [Status]               VARCHAR(12)        NOT NULL CONSTRAINT [DF_PickupHandovers_Status] DEFAULT ('Preparing'),
    [ReadyAt]              DATETIME2          NULL,
    [NotifiedAt]           DATETIME2          NULL,
    [ExpiresAt]            DATETIME2          NULL,
    [PickedUpAt]           DATETIME2          NULL,
    [ReceiverName]         NVARCHAR(200)      NULL,
    [SignatureFileId]      UNIQUEIDENTIFIER   NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_PickupHandovers_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]            DATETIME2          NULL,
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]            UNIQUEIDENTIFIER   NULL,
    [Version]              INT                NOT NULL CONSTRAINT [DF_PickupHandovers_Version] DEFAULT (0),
    CONSTRAINT [PK_PickupHandovers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_PickupHandovers_FulfillmentOrderId] UNIQUE ([FulfillmentOrderId]),
    CONSTRAINT [FK_PickupHandovers_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]),
    CONSTRAINT [FK_PickupHandovers_SignatureFile] FOREIGN KEY ([SignatureFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_PickupHandovers_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PickupHandovers_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PickupHandovers_Status] CHECK ([Status] IN ('Preparing', 'Ready', 'PickedUp', 'Expired', 'Cancelled'))
);
GO

-- shipping.CarrierRemittances
--   A COD remittance statement imported from a carrier (matched per parcel by tracking number).
CREATE TABLE [shipping].[CarrierRemittances] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_CarrierRemittances_Id] DEFAULT (NEWID()),
    [CarrierAccountId]   UNIQUEIDENTIFIER   NOT NULL,
    [RemittanceRef]      VARCHAR(100)       NOT NULL,
    [RemittedAt]         DATETIME2          NOT NULL,
    [TotalAmount]        DECIMAL(18,2)      NOT NULL,
    [Status]             VARCHAR(20)        NOT NULL CONSTRAINT [DF_CarrierRemittances_Status] DEFAULT ('Imported'),
    [SourceFileId]       UNIQUEIDENTIFIER   NULL,
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_CarrierRemittances_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]          DATETIME2          NULL,
    [CreatedBy]          UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER   NULL,
    [Version]            INT                NOT NULL CONSTRAINT [DF_CarrierRemittances_Version] DEFAULT (0),
    CONSTRAINT [PK_CarrierRemittances] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_CarrierRemittances_CarrierAccount] FOREIGN KEY ([CarrierAccountId]) REFERENCES [shipping].[CarrierAccounts] ([Id]),
    CONSTRAINT [FK_CarrierRemittances_SourceFile] FOREIGN KEY ([SourceFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_CarrierRemittances_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_CarrierRemittances_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_CarrierRemittances_Status] CHECK ([Status] IN ('Imported', 'Matched', 'PartiallyMatched'))
);
CREATE UNIQUE INDEX [UX_CarrierRemittances_Account_Ref] ON [shipping].[CarrierRemittances] ([CarrierAccountId], [RemittanceRef]);
GO

-- shipping.OwnerCodPayouts   [only if CodRemitTo = Operator is used]
--   Only for accounts where CodRemitTo = Operator: money we pass on to the Owner.
CREATE TABLE [shipping].[OwnerCodPayouts] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerCodPayouts_Id] DEFAULT (NEWID()),
    [PayoutNumber]   VARCHAR(50)        NOT NULL,
    [OwnerId]        UNIQUEIDENTIFIER   NOT NULL,
    [PeriodFrom]     DATE               NOT NULL,
    [PeriodTo]       DATE               NOT NULL,
    [GrossCod]       DECIMAL(18,2)      NOT NULL,
    [Deductions]     DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_OwnerCodPayouts_Deductions] DEFAULT (0),
    [NetAmount]      DECIMAL(18,2)      NOT NULL,
    [Status]         VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerCodPayouts_Status] DEFAULT ('Draft'),
    [PaidAt]         DATETIME2          NULL,
    [PaymentRef]     VARCHAR(100)       NULL,
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_OwnerCodPayouts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_OwnerCodPayouts_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerCodPayouts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_OwnerCodPayouts_PayoutNumber] UNIQUE ([PayoutNumber]),
    CONSTRAINT [FK_OwnerCodPayouts_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerCodPayouts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerCodPayouts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerCodPayouts_Status] CHECK ([Status] IN ('Draft', 'Approved', 'Paid'))
);
GO

-- shipping.CodCollections
--   COD money per parcel: due -> collected -> remitted. Auto-closed as NotCollected when the parcel is returned.
CREATE TABLE [shipping].[CodCollections] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_CodCollections_Id] DEFAULT (NEWID()),
    [ParcelId]              UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]               UNIQUEIDENTIFIER   NOT NULL,
    [RemitTo]               VARCHAR(10)        NOT NULL,
    [AmountDue]             DECIMAL(18,2)      NOT NULL,
    [AmountCollected]       DECIMAL(18,2)      NULL,
    [Status]                VARCHAR(15)        NOT NULL CONSTRAINT [DF_CodCollections_Status] DEFAULT ('Pending'),
    [CollectedAt]           DATETIME2          NULL,
    [CarrierRemittanceId]   UNIQUEIDENTIFIER   NULL,
    [OwnerCodPayoutId]      UNIQUEIDENTIFIER   NULL,
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_CodCollections_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_CodCollections_Version] DEFAULT (0),
    CONSTRAINT [PK_CodCollections] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_CodCollections_ParcelId] UNIQUE ([ParcelId]),
    CONSTRAINT [FK_CodCollections_Parcel] FOREIGN KEY ([ParcelId]) REFERENCES [shipping].[Parcels] ([Id]),
    CONSTRAINT [FK_CodCollections_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_CodCollections_CarrierRemittance] FOREIGN KEY ([CarrierRemittanceId]) REFERENCES [shipping].[CarrierRemittances] ([Id]),
    CONSTRAINT [FK_CodCollections_OwnerCodPayout] FOREIGN KEY ([OwnerCodPayoutId]) REFERENCES [shipping].[OwnerCodPayouts] ([Id]),
    CONSTRAINT [FK_CodCollections_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_CodCollections_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_CodCollections_RemitTo] CHECK ([RemitTo] IN ('Platform', 'Owner', 'Operator')),
    CONSTRAINT [CK_CodCollections_Status] CHECK ([Status] IN ('Pending', 'Collected', 'Remitted', 'NotCollected', 'Disputed'))
);
CREATE INDEX [IX_CodCollections_Owner_Status] ON [shipping].[CodCollections] ([OwnerId], [Status]);
GO

/* --------------------------------------------------------------------------------------
   7. Returns
   -------------------------------------------------------------------------------------- */

-- returns.ReturnRequests
--   Something is coming back: RTS (delivery failed / COD refused), buyer return, or cancel-after-ship.
CREATE TABLE [returns].[ReturnRequests] (
    [Id]                       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ReturnRequests_Id] DEFAULT (NEWID()),
    [ReturnNumber]             VARCHAR(50)        NOT NULL,
    [OwnerId]                  UNIQUEIDENTIFIER   NULL,  -- NULL only while Unmatched
    [ReturnType]               VARCHAR(20)        NOT NULL,  -- RefundOnly = money back, nothing comes back to the warehouse
    [RefundStatus]             VARCHAR(12)        NOT NULL CONSTRAINT [DF_ReturnRequests_RefundStatus] DEFAULT ('None'),
    [ChannelOrderId]           UNIQUEIDENTIFIER   NULL,
    [FulfillmentOrderId]       UNIQUEIDENTIFIER   NULL,
    [OriginalParcelId]         UNIQUEIDENTIFIER   NULL,
    [ExternalReturnId]         VARCHAR(100)       NULL,
    [ReasonCode]               VARCHAR(50)        NULL,
    [ReasonText]               NVARCHAR(500)      NULL,
    [ReturnTrackingNumber]     VARCHAR(100)       NULL,
    [ExpectedWarehouseId]      UNIQUEIDENTIFIER   NULL,
    [Status]                   VARCHAR(15)        NOT NULL CONSTRAINT [DF_ReturnRequests_Status] DEFAULT ('Requested'),
    [PlatformDecisionStatus]   VARCHAR(50)        NULL,
    [RefundAmount]             DECIMAL(18,2)      NULL,
    [CreatedAt]                DATETIME2          NOT NULL CONSTRAINT [DF_ReturnRequests_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                DATETIME2          NULL,
    [CreatedBy]                UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                UNIQUEIDENTIFIER   NULL,
    [Version]                  INT                NOT NULL CONSTRAINT [DF_ReturnRequests_Version] DEFAULT (0),
    CONSTRAINT [PK_ReturnRequests] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ReturnRequests_ReturnNumber] UNIQUE ([ReturnNumber]),
    CONSTRAINT [FK_ReturnRequests_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ReturnRequests_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]),
    CONSTRAINT [FK_ReturnRequests_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]),
    CONSTRAINT [FK_ReturnRequests_OriginalParcel] FOREIGN KEY ([OriginalParcelId]) REFERENCES [shipping].[Parcels] ([Id]),
    CONSTRAINT [FK_ReturnRequests_ExpectedWarehouse] FOREIGN KEY ([ExpectedWarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_ReturnRequests_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ReturnRequests_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ReturnRequests_ReturnType] CHECK ([ReturnType] IN ('RTS', 'BuyerReturn', 'CancelAfterShip', 'RefundOnly')),
    CONSTRAINT [CK_ReturnRequests_RefundStatus] CHECK ([RefundStatus] IN ('None', 'Requested', 'Approved', 'Rejected', 'Refunded')),
    CONSTRAINT [CK_ReturnRequests_Status] CHECK ([Status] IN ('Requested', 'InTransit', 'Received', 'Inspected', 'Completed', 'Cancelled', 'Unmatched'))
);
CREATE INDEX [IX_ReturnRequests_Tracking] ON [returns].[ReturnRequests] ([ReturnTrackingNumber]) WHERE [ReturnTrackingNumber] IS NOT NULL;
CREATE INDEX [IX_ReturnRequests_Status] ON [returns].[ReturnRequests] ([Status], [ReturnType]);
GO

-- returns.ReturnRequestLines
--   What is expected back.
CREATE TABLE [returns].[ReturnRequestLines] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ReturnRequestLines_Id] DEFAULT (NEWID()),
    [ReturnRequestId]      UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderLineId]   UNIQUEIDENTIFIER   NULL,
    [ProductId]            UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [UomId]                UNIQUEIDENTIFIER   NOT NULL,
    [ExpectedQuantity]     DECIMAL(18,4)      NOT NULL,
    CONSTRAINT [PK_ReturnRequestLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ReturnRequestLines_ReturnRequest] FOREIGN KEY ([ReturnRequestId]) REFERENCES [returns].[ReturnRequests] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ReturnRequestLines_ChannelOrderLine] FOREIGN KEY ([ChannelOrderLineId]) REFERENCES [oms].[ChannelOrderLines] ([Id]),
    CONSTRAINT [FK_ReturnRequestLines_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_ReturnRequestLines_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ReturnRequestLines_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id])
);
GO

-- returns.ReturnReceipts
--   What physically arrived. Can exist before its request is known (ReturnRequestId NULL = unmatched).
CREATE TABLE [returns].[ReturnReceipts] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ReturnReceipts_Id] DEFAULT (NEWID()),
    [ReceiptNumber]           VARCHAR(50)        NOT NULL,
    [ReturnRequestId]         UNIQUEIDENTIFIER   NULL,
    [WarehouseId]             UNIQUEIDENTIFIER   NOT NULL,
    [ScannedTrackingNumber]   VARCHAR(100)       NULL,
    [Status]                  VARCHAR(12)        NOT NULL CONSTRAINT [DF_ReturnReceipts_Status] DEFAULT ('Received'),
    [ReceivedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_ReturnReceipts_ReceivedAt] DEFAULT (SYSUTCDATETIME()),
    [ReceivedBy]              UNIQUEIDENTIFIER   NULL,
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_ReturnReceipts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_ReturnReceipts_Version] DEFAULT (0),
    CONSTRAINT [PK_ReturnReceipts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ReturnReceipts_ReceiptNumber] UNIQUE ([ReceiptNumber]),
    CONSTRAINT [FK_ReturnReceipts_ReturnRequest] FOREIGN KEY ([ReturnRequestId]) REFERENCES [returns].[ReturnRequests] ([Id]),
    CONSTRAINT [FK_ReturnReceipts_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_ReturnReceipts_ReceivedBy] FOREIGN KEY ([ReceivedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ReturnReceipts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ReturnReceipts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ReturnReceipts_Status] CHECK ([Status] IN ('Received', 'Inspecting', 'Completed'))
);
CREATE INDEX [IX_ReturnReceipts_Request] ON [returns].[ReturnReceipts] ([ReturnRequestId]);
CREATE INDEX [IX_ReturnReceipts_Tracking] ON [returns].[ReturnReceipts] ([ScannedTrackingNumber]);
GO

-- returns.ReturnReceiptLines
--   Per-item inspection result. Lot goes back to the ORIGINAL lot. Photos live in documents.Files (EntityType = ReturnReceiptLine).
CREATE TABLE [returns].[ReturnReceiptLines] (
    [Id]                    UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ReturnReceiptLines_Id] DEFAULT (NEWID()),
    [ReturnReceiptId]       UNIQUEIDENTIFIER   NOT NULL,
    [ReturnRequestLineId]   UNIQUEIDENTIFIER   NULL,
    [ProductId]             UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]               UNIQUEIDENTIFIER   NOT NULL,
    [UomId]                 UNIQUEIDENTIFIER   NOT NULL,
    [LotId]                 UNIQUEIDENTIFIER   NULL,
    [Quantity]              DECIMAL(18,4)      NOT NULL,
    [Grade]                 VARCHAR(10)        NOT NULL,
    [Disposition]           VARCHAR(20)        NOT NULL,
    [OwnerApprovalStatus]   VARCHAR(12)        NOT NULL CONSTRAINT [DF_ReturnReceiptLines_OwnerApprovalStatus] DEFAULT ('NotRequired'),
    [RestockedAt]           DATETIME2          NULL,
    [InspectionNote]        NVARCHAR(500)      NULL,
    [CreatedAt]             DATETIME2          NOT NULL CONSTRAINT [DF_ReturnReceiptLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]             DATETIME2          NULL,
    [CreatedBy]             UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]             UNIQUEIDENTIFIER   NULL,
    [Version]               INT                NOT NULL CONSTRAINT [DF_ReturnReceiptLines_Version] DEFAULT (0),
    CONSTRAINT [PK_ReturnReceiptLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_ReturnReceipt] FOREIGN KEY ([ReturnReceiptId]) REFERENCES [returns].[ReturnReceipts] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ReturnReceiptLines_ReturnRequestLine] FOREIGN KEY ([ReturnRequestLineId]) REFERENCES [returns].[ReturnRequestLines] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_Lot] FOREIGN KEY ([LotId]) REFERENCES [inventory].[Lots] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ReturnReceiptLines_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ReturnReceiptLines_Grade] CHECK ([Grade] IN ('Sellable', 'Repack', 'Damaged', 'Mismatch')),
    CONSTRAINT [CK_ReturnReceiptLines_Disposition] CHECK ([Disposition] IN ('Restock', 'RepackArea', 'DamagedHold', 'Quarantine')),
    CONSTRAINT [CK_ReturnReceiptLines_OwnerApprovalStatus] CHECK ([OwnerApprovalStatus] IN ('NotRequired', 'Pending', 'Approved', 'Rejected'))
);
CREATE INDEX [IX_ReturnReceiptLines_Receipt] ON [returns].[ReturnReceiptLines] ([ReturnReceiptId]);
GO

/* --------------------------------------------------------------------------------------
   8. 3PL service billing: rate cards, activities, charges, invoices
   -------------------------------------------------------------------------------------- */

-- billing.RateCards
--   Price list for one Owner, valid for a date range. The rate at the ACTIVITY date applies, not the invoice date.
CREATE TABLE [billing].[RateCards] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_RateCards_Id] DEFAULT (NEWID()),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [Code]                   VARCHAR(30)        NOT NULL,
    [Name]                   NVARCHAR(200)      NOT NULL,
    [EffectiveFrom]          DATE               NOT NULL,
    [EffectiveTo]            DATE               NULL,
    [Currency]               VARCHAR(3)         NOT NULL CONSTRAINT [DF_RateCards_Currency] DEFAULT ('THB'),
    [MinimumMonthlyCharge]   DECIMAL(18,2)      NULL,
    [Status]                 VARCHAR(10)        NOT NULL CONSTRAINT [DF_RateCards_Status] DEFAULT ('Draft'),
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_RateCards_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_RateCards_Version] DEFAULT (0),
    CONSTRAINT [PK_RateCards] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_RateCards_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_RateCards_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_RateCards_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_RateCards_Status] CHECK ([Status] IN ('Draft', 'Active', 'Expired'))
);
CREATE UNIQUE INDEX [UX_RateCards_Owner_Code] ON [billing].[RateCards] ([OwnerId], [Code]);
CREATE INDEX [IX_RateCards_Owner_Effective] ON [billing].[RateCards] ([OwnerId], [EffectiveFrom], [EffectiveTo]);
GO

-- billing.RateCardLines
--   How one activity type is priced. PerOrderTiered = flat price of the band the piece count falls in (slab, not graduated).
CREATE TABLE [billing].[RateCardLines] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_RateCardLines_Id] DEFAULT (NEWID()),
    [RateCardId]     UNIQUEIDENTIFIER   NOT NULL,
    [ActivityType]   VARCHAR(40)        NOT NULL,  -- Receiving / Storage / PickOrder / PickPiece / Pack / PackMaterial / Shipping / ReturnHandling / Inspection / ...
    [Basis]          VARCHAR(16)        NOT NULL,
    [UnitPrice]      DECIMAL(18,2)      NULL,  -- NULL for PerOrderTiered / PassThrough
    [TierMeasure]    VARCHAR(20)        NULL,
    [StorageUnit]    VARCHAR(10)        NULL,
    [MarkupPct]      DECIMAL(5,2)       NULL,  -- PassThrough only
    [Description]    NVARCHAR(200)      NULL,
    [IsActive]       BIT                NOT NULL CONSTRAINT [DF_RateCardLines_IsActive] DEFAULT (1),
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_RateCardLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_RateCardLines_Version] DEFAULT (0),
    CONSTRAINT [PK_RateCardLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_RateCardLines_RateCard] FOREIGN KEY ([RateCardId]) REFERENCES [billing].[RateCards] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_RateCardLines_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_RateCardLines_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_RateCardLines_Basis] CHECK ([Basis] IN ('PerEach', 'PerOrder', 'PerOrderTiered', 'PerParcel', 'PerDay', 'Flat', 'PassThrough')),
    CONSTRAINT [CK_RateCardLines_TierMeasure] CHECK ([TierMeasure] IS NULL OR [TierMeasure] IN ('PiecesPerOrder', 'LinesPerOrder')),
    CONSTRAINT [CK_RateCardLines_StorageUnit] CHECK ([StorageUnit] IS NULL OR [StorageUnit] IN ('Pallet', 'Location', 'CBM'))
);
CREATE UNIQUE INDEX [UX_RateCardLines_Card_Activity] ON [billing].[RateCardLines] ([RateCardId], [ActivityType]);
GO

-- billing.RateCardTiers
--   Bands for PerOrderTiered. Range is [RangeFrom, RangeTo): from inclusive, to exclusive. Service validates no overlap / no gap.
CREATE TABLE [billing].[RateCardTiers] (
    [Id]               UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_RateCardTiers_Id] DEFAULT (NEWID()),
    [RateCardLineId]   UNIQUEIDENTIFIER   NOT NULL,
    [RangeFrom]        DECIMAL(18,4)      NOT NULL,
    [RangeTo]          DECIMAL(18,4)      NULL,  -- NULL = and above
    [Price]            DECIMAL(18,2)      NOT NULL,  -- flat price for the whole order in this band
    CONSTRAINT [PK_RateCardTiers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_RateCardTiers_RateCardLine] FOREIGN KEY ([RateCardLineId]) REFERENCES [billing].[RateCardLines] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_RateCardTiers_Range] CHECK ([RangeTo] IS NULL OR [RangeTo] > [RangeFrom])
);
CREATE UNIQUE INDEX [UX_RateCardTiers_Line_From] ON [billing].[RateCardTiers] ([RateCardLineId], [RangeFrom]);
GO

-- billing.SurchargeRules
--   Conditional add-ons: IF [Measure] in [RangeFrom, RangeTo) THEN add Amount. e.g. ParcelWeightKg 25-30 -> +30 THB, assessed per parcel.
CREATE TABLE [billing].[SurchargeRules] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_SurchargeRules_Id] DEFAULT (NEWID()),
    [RateCardId]              UNIQUEIDENTIFIER   NOT NULL,
    [Code]                    VARCHAR(30)        NOT NULL,
    [Name]                    NVARCHAR(200)      NOT NULL,
    [AppliesToActivityType]   VARCHAR(40)        NULL,
    [Measure]                 VARCHAR(24)        NOT NULL,
    [WeightBasis]             VARCHAR(12)        NOT NULL CONSTRAINT [DF_SurchargeRules_WeightBasis] DEFAULT ('Actual'),
    [Scope]                   VARCHAR(10)        NOT NULL CONSTRAINT [DF_SurchargeRules_Scope] DEFAULT ('PerParcel'),
    [RangeFrom]               DECIMAL(18,4)      NULL,
    [RangeTo]                 DECIMAL(18,4)      NULL,  -- exclusive
    [MatchText]               NVARCHAR(100)      NULL,  -- for Province
    [AmountType]              VARCHAR(10)        NOT NULL CONSTRAINT [DF_SurchargeRules_AmountType] DEFAULT ('Fixed'),
    [Amount]                  DECIMAL(18,2)      NOT NULL,
    [IsActive]                BIT                NOT NULL CONSTRAINT [DF_SurchargeRules_IsActive] DEFAULT (1),
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_SurchargeRules_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_SurchargeRules_Version] DEFAULT (0),
    CONSTRAINT [PK_SurchargeRules] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_SurchargeRules_RateCard] FOREIGN KEY ([RateCardId]) REFERENCES [billing].[RateCards] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_SurchargeRules_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_SurchargeRules_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_SurchargeRules_Measure] CHECK ([Measure] IN ('ParcelWeightKg', 'ParcelLongestSideCm', 'CodAmount', 'Province', 'IsExpress', 'IsColdChain')),
    CONSTRAINT [CK_SurchargeRules_WeightBasis] CHECK ([WeightBasis] IN ('Actual', 'Volumetric', 'Greater')),
    CONSTRAINT [CK_SurchargeRules_Scope] CHECK ([Scope] IN ('PerParcel', 'PerOrder')),
    CONSTRAINT [CK_SurchargeRules_AmountType] CHECK ([AmountType] IN ('Fixed', 'Percent'))
);
CREATE UNIQUE INDEX [UX_SurchargeRules_Card_Code] ON [billing].[SurchargeRules] ([RateCardId], [Code]);
GO

-- billing.BillingRuns
--   One billing period for one Owner: Draft -> Calculated -> Confirmed (locks activities + charges) -> Invoiced.
CREATE TABLE [billing].[BillingRuns] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_BillingRuns_Id] DEFAULT (NEWID()),
    [RunNumber]      VARCHAR(50)        NOT NULL,
    [OwnerId]        UNIQUEIDENTIFIER   NOT NULL,
    [PeriodFrom]     DATE               NOT NULL,
    [PeriodTo]       DATE               NOT NULL,
    [Status]         VARCHAR(12)        NOT NULL CONSTRAINT [DF_BillingRuns_Status] DEFAULT ('Draft'),
    [CalculatedAt]   DATETIME2          NULL,
    [ConfirmedAt]    DATETIME2          NULL,
    [ConfirmedBy]    UNIQUEIDENTIFIER   NULL,
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_BillingRuns_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_BillingRuns_Version] DEFAULT (0),
    CONSTRAINT [PK_BillingRuns] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_BillingRuns_RunNumber] UNIQUE ([RunNumber]),
    CONSTRAINT [FK_BillingRuns_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BillingRuns_ConfirmedBy] FOREIGN KEY ([ConfirmedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BillingRuns_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BillingRuns_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_BillingRuns_Status] CHECK ([Status] IN ('Draft', 'Calculated', 'Confirmed', 'Invoiced', 'Voided'))
);
CREATE INDEX [IX_BillingRuns_Owner_Period] ON [billing].[BillingRuns] ([OwnerId], [PeriodFrom]);
GO

-- billing.BillableActivities
--   FACTS only (what happened, measured), never prices. Written by every module from day one. Priced later by the rate card.
CREATE TABLE [billing].[BillableActivities] (
    [Id]                   BIGINT             IDENTITY(1,1) NOT NULL,
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [WarehouseId]          UNIQUEIDENTIFIER   NULL,
    [ActivityType]         VARCHAR(40)        NOT NULL,
    [ActivityDate]         DATE               NOT NULL,
    [OccurredAt]           DATETIME2          NOT NULL CONSTRAINT [DF_BillableActivities_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [Quantity]             DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_BillableActivities_Quantity] DEFAULT (1),
    [Unit]                 VARCHAR(20)        NULL,
    [PieceCount]           DECIMAL(18,4)      NULL,  -- pieces in the order (tier lookup)
    [ParcelCount]          INT                NULL,
    [WeightKg]             DECIMAL(10,3)      NULL,  -- per-parcel activities: actual weight at pack
    [VolumetricWeightKg]   DECIMAL(10,3)      NULL,
    [LongestSideCm]        DECIMAL(10,2)      NULL,
    [CodAmount]            DECIMAL(18,2)      NULL,
    [Province]             NVARCHAR(100)      NULL,
    [PassThroughCost]      DECIMAL(18,2)      NULL,  -- e.g. actual shipping cost
    [SourceType]           VARCHAR(40)        NOT NULL,  -- FulfillmentOrder / Parcel / ReceivingHeader / ReturnReceipt / StorageSnapshot / Manual
    [SourceId]             UNIQUEIDENTIFIER   NULL,
    [SourceNumber]         VARCHAR(50)        NULL,
    [IdempotencyKey]       VARCHAR(150)       NOT NULL,  -- SourceType:SourceId:ActivityType
    [BillingRunId]         UNIQUEIDENTIFIER   NULL,  -- set when locked into a run
    [IsManual]             BIT                NOT NULL CONSTRAINT [DF_BillableActivities_IsManual] DEFAULT (0),
    [Note]                 NVARCHAR(500)      NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_BillableActivities_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    CONSTRAINT [PK_BillableActivities] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_BillableActivities_IdempotencyKey] UNIQUE ([IdempotencyKey]),
    CONSTRAINT [FK_BillableActivities_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BillableActivities_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_BillableActivities_BillingRun] FOREIGN KEY ([BillingRunId]) REFERENCES [billing].[BillingRuns] ([Id]),
    CONSTRAINT [FK_BillableActivities_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE INDEX [IX_BillableActivities_Unbilled] ON [billing].[BillableActivities] ([OwnerId], [ActivityDate]) WHERE [BillingRunId] IS NULL;
CREATE INDEX [IX_BillableActivities_Run] ON [billing].[BillableActivities] ([BillingRunId]);
GO

-- billing.Invoices
--   Service invoice issued to the Owner from the WMS.
CREATE TABLE [billing].[Invoices] (
    [Id]               UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Invoices_Id] DEFAULT (NEWID()),
    [InvoiceNumber]    VARCHAR(50)        NOT NULL,
    [OwnerId]          UNIQUEIDENTIFIER   NOT NULL,
    [BillingRunId]     UNIQUEIDENTIFIER   NOT NULL,
    [InvoiceDate]      DATE               NOT NULL,
    [DueDate]          DATE               NULL,
    [SubTotal]         DECIMAL(18,2)      NOT NULL,
    [VatRate]          DECIMAL(5,2)       NOT NULL CONSTRAINT [DF_Invoices_VatRate] DEFAULT (7),
    [VatAmount]        DECIMAL(18,2)      NOT NULL,
    [WhtRate]          DECIMAL(5,2)       NOT NULL CONSTRAINT [DF_Invoices_WhtRate] DEFAULT (0),
    [WhtAmount]        DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_Invoices_WhtAmount] DEFAULT (0),
    [GrandTotal]       DECIMAL(18,2)      NOT NULL,
    [NetPayable]       DECIMAL(18,2)      NOT NULL,
    [Status]           VARCHAR(10)        NOT NULL CONSTRAINT [DF_Invoices_Status] DEFAULT ('Draft'),
    [DocumentFileId]   UNIQUEIDENTIFIER   NULL,
    [CreatedAt]        DATETIME2          NOT NULL CONSTRAINT [DF_Invoices_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]        DATETIME2          NULL,
    [CreatedBy]        UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]        UNIQUEIDENTIFIER   NULL,
    [Version]          INT                NOT NULL CONSTRAINT [DF_Invoices_Version] DEFAULT (0),
    CONSTRAINT [PK_Invoices] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Invoices_InvoiceNumber] UNIQUE ([InvoiceNumber]),
    CONSTRAINT [FK_Invoices_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_Invoices_BillingRun] FOREIGN KEY ([BillingRunId]) REFERENCES [billing].[BillingRuns] ([Id]),
    CONSTRAINT [FK_Invoices_DocumentFile] FOREIGN KEY ([DocumentFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_Invoices_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Invoices_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Invoices_Status] CHECK ([Status] IN ('Draft', 'Issued', 'Paid', 'Void'))
);
CREATE INDEX [IX_Invoices_Owner_Date] ON [billing].[Invoices] ([OwnerId], [InvoiceDate] DESC);
GO

-- billing.InvoiceLines
--   Invoice lines (charges summarised per activity type).
CREATE TABLE [billing].[InvoiceLines] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_InvoiceLines_Id] DEFAULT (NEWID()),
    [InvoiceId]      UNIQUEIDENTIFIER   NOT NULL,
    [LineNumber]     INT                NOT NULL,
    [ActivityType]   VARCHAR(40)        NULL,
    [Description]    NVARCHAR(300)      NOT NULL,
    [Quantity]       DECIMAL(18,4)      NULL,
    [UnitPrice]      DECIMAL(18,2)      NULL,
    [Amount]         DECIMAL(18,2)      NOT NULL,
    CONSTRAINT [PK_InvoiceLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_InvoiceLines_Invoice] FOREIGN KEY ([InvoiceId]) REFERENCES [billing].[Invoices] ([Id]) ON DELETE CASCADE
);
CREATE UNIQUE INDEX [UX_InvoiceLines_Invoice_LineNumber] ON [billing].[InvoiceLines] ([InvoiceId], [LineNumber]);
GO

-- billing.ChargeLines
--   Priced result. Every line traces back to the activity + the rate/tier/surcharge that produced it.
CREATE TABLE [billing].[ChargeLines] (
    [Id]                   BIGINT             IDENTITY(1,1) NOT NULL,
    [BillingRunId]         UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [BillableActivityId]   BIGINT             NULL,
    [ChargeType]           VARCHAR(15)        NOT NULL,
    [RateCardLineId]       UNIQUEIDENTIFIER   NULL,
    [RateCardTierId]       UNIQUEIDENTIFIER   NULL,
    [SurchargeRuleId]      UNIQUEIDENTIFIER   NULL,
    [Description]          NVARCHAR(300)      NOT NULL,
    [Quantity]             DECIMAL(18,4)      NOT NULL CONSTRAINT [DF_ChargeLines_Quantity] DEFAULT (1),
    [UnitPrice]            DECIMAL(18,2)      NOT NULL,
    [Amount]               DECIMAL(18,2)      NOT NULL,
    [InvoiceLineId]        UNIQUEIDENTIFIER   NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_ChargeLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ChargeLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChargeLines_BillingRun] FOREIGN KEY ([BillingRunId]) REFERENCES [billing].[BillingRuns] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ChargeLines_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ChargeLines_BillableActivity] FOREIGN KEY ([BillableActivityId]) REFERENCES [billing].[BillableActivities] ([Id]),
    CONSTRAINT [FK_ChargeLines_RateCardLine] FOREIGN KEY ([RateCardLineId]) REFERENCES [billing].[RateCardLines] ([Id]),
    CONSTRAINT [FK_ChargeLines_RateCardTier] FOREIGN KEY ([RateCardTierId]) REFERENCES [billing].[RateCardTiers] ([Id]),
    CONSTRAINT [FK_ChargeLines_SurchargeRule] FOREIGN KEY ([SurchargeRuleId]) REFERENCES [billing].[SurchargeRules] ([Id]),
    CONSTRAINT [FK_ChargeLines_InvoiceLine] FOREIGN KEY ([InvoiceLineId]) REFERENCES [billing].[InvoiceLines] ([Id]),
    CONSTRAINT [CK_ChargeLines_ChargeType] CHECK ([ChargeType] IN ('Base', 'Surcharge', 'PassThrough', 'MinimumTopUp', 'Manual'))
);
CREATE INDEX [IX_ChargeLines_Run] ON [billing].[ChargeLines] ([BillingRunId], [ChargeType]);
CREATE INDEX [IX_ChargeLines_Activity] ON [billing].[ChargeLines] ([BillableActivityId]);
GO

-- billing.CreditNotes
--   The only way to change a confirmed/issued invoice.
CREATE TABLE [billing].[CreditNotes] (
    [Id]                 UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_CreditNotes_Id] DEFAULT (NEWID()),
    [CreditNoteNumber]   VARCHAR(50)        NOT NULL,
    [InvoiceId]          UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]            UNIQUEIDENTIFIER   NOT NULL,
    [Reason]             NVARCHAR(500)      NOT NULL,
    [Amount]             DECIMAL(18,2)      NOT NULL,
    [VatAmount]          DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_CreditNotes_VatAmount] DEFAULT (0),
    [Status]             VARCHAR(10)        NOT NULL CONSTRAINT [DF_CreditNotes_Status] DEFAULT ('Draft'),
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_CreditNotes_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]          DATETIME2          NULL,
    [CreatedBy]          UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]          UNIQUEIDENTIFIER   NULL,
    [Version]            INT                NOT NULL CONSTRAINT [DF_CreditNotes_Version] DEFAULT (0),
    CONSTRAINT [PK_CreditNotes] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_CreditNotes_CreditNoteNumber] UNIQUE ([CreditNoteNumber]),
    CONSTRAINT [FK_CreditNotes_Invoice] FOREIGN KEY ([InvoiceId]) REFERENCES [billing].[Invoices] ([Id]),
    CONSTRAINT [FK_CreditNotes_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_CreditNotes_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_CreditNotes_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_CreditNotes_Status] CHECK ([Status] IN ('Draft', 'Issued', 'Void'))
);
GO

/* --------------------------------------------------------------------------------------
   9. Buyer documents: receipt / abbreviated tax invoice in the box, QR request, full tax invoice
   -------------------------------------------------------------------------------------- */

-- taxdoc.OwnerDocProfiles
--   The Owner is the legal issuer of buyer documents. Seller identity, document choice and numbering are per Owner.
CREATE TABLE [taxdoc].[OwnerDocProfiles] (
    [Id]                             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerDocProfiles_Id] DEFAULT (NEWID()),
    [OwnerId]                        UNIQUEIDENTIFIER   NOT NULL,
    [IsVatRegistered]                BIT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_IsVatRegistered] DEFAULT (0),
    [SellerLegalName]                NVARCHAR(200)      NULL,
    [SellerTaxId]                    VARCHAR(20)        NULL,
    [SellerBranchCode]               VARCHAR(10)        NULL,
    [SellerAddress]                  NVARCHAR(500)      NULL,
    [BoxDocumentType]                VARCHAR(25)        NOT NULL CONSTRAINT [DF_OwnerDocProfiles_BoxDocumentType] DEFAULT ('PackingSlip'),  -- layer 1: printed at pack station
    [PrintRequestQr]                 BIT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_PrintRequestQr] DEFAULT (1),  -- layer 2: QR on the box document
    [QrRequiresDelivered]            BIT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_QrRequiresDelivered] DEFAULT (0),  -- QR usable only after delivery confirmed
    [AutoIssueFromPlatformRequest]   BIT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_AutoIssueFromPlatformRequest] DEFAULT (1),  -- layer 3: Shopee/Lazada buyer requests
    [VatIncludedInPrice]             BIT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_VatIncludedInPrice] DEFAULT (1),
    [ETaxProvider]                   VARCHAR(40)        NULL,  -- external e-Tax service, if the Owner uses one
    [ETaxCredentialsEncrypted]       VARBINARY(MAX)     NULL,
    [TemplateFileId]                 UNIQUEIDENTIFIER   NULL,
    [CreatedAt]                      DATETIME2          NOT NULL CONSTRAINT [DF_OwnerDocProfiles_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                      DATETIME2          NULL,
    [CreatedBy]                      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                      UNIQUEIDENTIFIER   NULL,
    [Version]                        INT                NOT NULL CONSTRAINT [DF_OwnerDocProfiles_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerDocProfiles] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_OwnerDocProfiles_OwnerId] UNIQUE ([OwnerId]),
    CONSTRAINT [FK_OwnerDocProfiles_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerDocProfiles_TemplateFile] FOREIGN KEY ([TemplateFileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_OwnerDocProfiles_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerDocProfiles_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerDocProfiles_BoxDocumentType] CHECK ([BoxDocumentType] IN ('None', 'PackingSlip', 'Receipt', 'AbbreviatedTaxInvoice'))
);
GO

-- taxdoc.DocumentSequences
--   Running numbers per Owner + document type + period.
CREATE TABLE [taxdoc].[DocumentSequences] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_DocumentSequences_Id] DEFAULT (NEWID()),
    [OwnerId]      UNIQUEIDENTIFIER   NOT NULL,
    [DocType]      VARCHAR(25)        NOT NULL,
    [Prefix]       VARCHAR(20)        NOT NULL,
    [PeriodKey]    VARCHAR(10)        NOT NULL,  -- e.g. 202612
    [NextNumber]   INT                NOT NULL CONSTRAINT [DF_DocumentSequences_NextNumber] DEFAULT (1),
    CONSTRAINT [PK_DocumentSequences] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_DocumentSequences_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [CK_DocumentSequences_DocType] CHECK ([DocType] IN ('Receipt', 'AbbreviatedTaxInvoice', 'FullTaxInvoice', 'CreditNote'))
);
CREATE UNIQUE INDEX [UX_DocumentSequences_Owner_Type_Period] ON [taxdoc].[DocumentSequences] ([OwnerId], [DocType], [PeriodKey]);
GO

-- taxdoc.BuyerInvoiceRequests
--   Buyer details for a FULL tax invoice. Kept apart from order shipping data: this is data the buyer gave for the invoice, retained per tax rules.
CREATE TABLE [taxdoc].[BuyerInvoiceRequests] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_Id] DEFAULT (NEWID()),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderId]         UNIQUEIDENTIFIER   NOT NULL,
    [Source]                 VARCHAR(15)        NOT NULL,
    [RequestToken]           VARCHAR(64)        NULL,  -- QR token
    [BuyerType]              VARCHAR(12)        NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_BuyerType] DEFAULT ('Individual'),
    [BuyerName]              NVARCHAR(200)      NOT NULL,
    [BuyerTaxIdEncrypted]    VARBINARY(MAX)     NULL,  -- encrypted at rest; never logged
    [BuyerTaxIdLast4]        VARCHAR(4)         NULL,
    [BuyerBranchCode]        VARCHAR(10)        NULL,
    [BuyerAddress]           NVARCHAR(500)      NOT NULL,
    [CompanyBranchName]      NVARCHAR(200)      NULL,
    [IsHeadOffice]           BIT                NULL,
    [AddressBreakdownJson]   NVARCHAR(MAX)      NULL,  -- structured address when the platform provides one
    [BuyerEmail]             VARCHAR(200)       NULL,
    [BuyerPhone]             VARCHAR(30)        NULL,
    [Status]                 VARCHAR(10)        NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_Status] DEFAULT ('Pending'),
    [SubmittedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_SubmittedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_BuyerInvoiceRequests_Version] DEFAULT (0),
    CONSTRAINT [PK_BuyerInvoiceRequests] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BuyerInvoiceRequests_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BuyerInvoiceRequests_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]),
    CONSTRAINT [FK_BuyerInvoiceRequests_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BuyerInvoiceRequests_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_BuyerInvoiceRequests_Source] CHECK ([Source] IN ('PlatformApi', 'BuyerForm', 'StaffEntry')),
    CONSTRAINT [CK_BuyerInvoiceRequests_BuyerType] CHECK ([BuyerType] IN ('Individual', 'Company')),
    CONSTRAINT [CK_BuyerInvoiceRequests_Status] CHECK ([Status] IN ('Pending', 'Issued', 'Rejected', 'Cancelled'))
);
CREATE UNIQUE INDEX [UX_BuyerInvoiceRequests_Token] ON [taxdoc].[BuyerInvoiceRequests] ([RequestToken]) WHERE [RequestToken] IS NOT NULL;
CREATE INDEX [IX_BuyerInvoiceRequests_Order] ON [taxdoc].[BuyerInvoiceRequests] ([ChannelOrderId]);
CREATE INDEX [IX_BuyerInvoiceRequests_Queue] ON [taxdoc].[BuyerInvoiceRequests] ([OwnerId], [Status]);
GO

-- taxdoc.BuyerDocuments
--   Every document issued to a buyer. Returned orders cancel it or issue a credit note against it.
CREATE TABLE [taxdoc].[BuyerDocuments] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_BuyerDocuments_Id] DEFAULT (NEWID()),
    [OwnerId]                 UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderId]          UNIQUEIDENTIFIER   NOT NULL,
    [FulfillmentOrderId]      UNIQUEIDENTIFIER   NULL,
    [BuyerInvoiceRequestId]   UNIQUEIDENTIFIER   NULL,
    [DocType]                 VARCHAR(25)        NOT NULL,
    [DocNumber]               VARCHAR(50)        NOT NULL,
    [IssueDate]               DATE               NOT NULL,
    [SubTotal]                DECIMAL(18,2)      NOT NULL,
    [VatAmount]               DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_BuyerDocuments_VatAmount] DEFAULT (0),
    [GrandTotal]              DECIMAL(18,2)      NOT NULL,
    [Status]                  VARCHAR(10)        NOT NULL CONSTRAINT [DF_BuyerDocuments_Status] DEFAULT ('Issued'),
    [ReplacesDocumentId]      UNIQUEIDENTIFIER   NULL,
    [CancelledAt]             DATETIME2          NULL,
    [CancelReason]            NVARCHAR(500)      NULL,
    [QrToken]                 VARCHAR(64)        NULL,
    [FileId]                  UNIQUEIDENTIFIER   NULL,
    [PrintedAt]               DATETIME2          NULL,
    [DeliveredVia]            VARCHAR(15)        NULL,
    [ETaxStatus]              VARCHAR(15)        NULL,
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_BuyerDocuments_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_BuyerDocuments_Version] DEFAULT (0),
    CONSTRAINT [PK_BuyerDocuments] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BuyerDocuments_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_BuyerInvoiceRequest] FOREIGN KEY ([BuyerInvoiceRequestId]) REFERENCES [taxdoc].[BuyerInvoiceRequests] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_ReplacesDocument] FOREIGN KEY ([ReplacesDocumentId]) REFERENCES [taxdoc].[BuyerDocuments] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_File] FOREIGN KEY ([FileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BuyerDocuments_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_BuyerDocuments_DocType] CHECK ([DocType] IN ('Receipt', 'AbbreviatedTaxInvoice', 'FullTaxInvoice', 'CreditNote')),
    CONSTRAINT [CK_BuyerDocuments_Status] CHECK ([Status] IN ('Issued', 'Cancelled', 'Replaced')),
    CONSTRAINT [CK_BuyerDocuments_DeliveredVia] CHECK ([DeliveredVia] IS NULL OR [DeliveredVia] IN ('InBox', 'PlatformUpload', 'ChatLink', 'Email')),
    CONSTRAINT [CK_BuyerDocuments_ETaxStatus] CHECK ([ETaxStatus] IS NULL OR [ETaxStatus] IN ('NotApplicable', 'Pending', 'Submitted', 'Failed'))
);
CREATE UNIQUE INDEX [UX_BuyerDocuments_Owner_Type_Number] ON [taxdoc].[BuyerDocuments] ([OwnerId], [DocType], [DocNumber]);
CREATE INDEX [IX_BuyerDocuments_Order] ON [taxdoc].[BuyerDocuments] ([ChannelOrderId]);
CREATE UNIQUE INDEX [UX_BuyerDocuments_QrToken] ON [taxdoc].[BuyerDocuments] ([QrToken]) WHERE [QrToken] IS NOT NULL;
GO

/* --------------------------------------------------------------------------------------
   10. Integration plumbing: apps, tokens, inbox, outbox, jobs, cursors, blackouts, logs
   -------------------------------------------------------------------------------------- */

-- integration.PlatformApps
--   Our developer app per platform (one app, many shops authorise it).
CREATE TABLE [integration].[PlatformApps] (
    [Id]                          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PlatformApps_Id] DEFAULT (NEWID()),
    [ChannelId]                   UNIQUEIDENTIFIER   NOT NULL,
    [Environment]                 VARCHAR(12)        NOT NULL CONSTRAINT [DF_PlatformApps_Environment] DEFAULT ('Production'),
    [AppKey]                      VARCHAR(200)       NOT NULL,
    [AppSecretEncrypted]          VARBINARY(MAX)     NOT NULL,
    [WebhookSecretEncrypted]      VARBINARY(MAX)     NULL,
    [ApiBaseUrl]                  VARCHAR(500)       NOT NULL,
    [RateLimitPerMinutePerShop]   INT                NOT NULL CONSTRAINT [DF_PlatformApps_RateLimitPerMinutePerShop] DEFAULT (600),
    [IsActive]                    BIT                NOT NULL CONSTRAINT [DF_PlatformApps_IsActive] DEFAULT (1),
    [CreatedAt]                   DATETIME2          NOT NULL CONSTRAINT [DF_PlatformApps_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                   DATETIME2          NULL,
    [CreatedBy]                   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                   UNIQUEIDENTIFIER   NULL,
    [Version]                     INT                NOT NULL CONSTRAINT [DF_PlatformApps_Version] DEFAULT (0),
    CONSTRAINT [PK_PlatformApps] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PlatformApps_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_PlatformApps_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PlatformApps_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PlatformApps_Environment] CHECK ([Environment] IN ('Sandbox', 'Production'))
);
CREATE UNIQUE INDEX [UX_PlatformApps_Channel_Env] ON [integration].[PlatformApps] ([ChannelId], [Environment]);
GO

-- integration.ShopCredentials
--   OAuth tokens per shop. Encrypted; never written to logs.
CREATE TABLE [integration].[ShopCredentials] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ShopCredentials_Id] DEFAULT (NEWID()),
    [ShopId]                  UNIQUEIDENTIFIER   NOT NULL,
    [AccessTokenEncrypted]    VARBINARY(MAX)     NULL,
    [RefreshTokenEncrypted]   VARBINARY(MAX)     NULL,
    [AccessTokenExpiresAt]    DATETIME2          NULL,
    [RefreshTokenExpiresAt]   DATETIME2          NULL,
    [Status]                  VARCHAR(15)        NOT NULL CONSTRAINT [DF_ShopCredentials_Status] DEFAULT ('Valid'),
    [LastRefreshedAt]         DATETIME2          NULL,
    [RefreshFailCount]        INT                NOT NULL CONSTRAINT [DF_ShopCredentials_RefreshFailCount] DEFAULT (0),
    [LastRefreshError]        NVARCHAR(500)      NULL,
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_ShopCredentials_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_ShopCredentials_Version] DEFAULT (0),
    CONSTRAINT [PK_ShopCredentials] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ShopCredentials_ShopId] UNIQUE ([ShopId]),
    CONSTRAINT [FK_ShopCredentials_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ShopCredentials_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ShopCredentials_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ShopCredentials_Status] CHECK ([Status] IN ('Valid', 'RefreshFailed', 'Revoked'))
);
CREATE INDEX [IX_ShopCredentials_Expiry] ON [integration].[ShopCredentials] ([AccessTokenExpiresAt]);
GO

-- integration.ApiClients
--   API keys for Owners who push orders into us (off-platform API intake).
CREATE TABLE [integration].[ApiClients] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ApiClients_Id] DEFAULT (NEWID()),
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]               UNIQUEIDENTIFIER   NOT NULL,  -- the API-type shop orders land in
    [Name]                 NVARCHAR(100)      NOT NULL,
    [KeyPrefix]            VARCHAR(12)        NOT NULL,
    [KeyHash]              VARBINARY(64)      NOT NULL,
    [RateLimitPerMinute]   INT                NOT NULL CONSTRAINT [DF_ApiClients_RateLimitPerMinute] DEFAULT (120),
    [IsActive]             BIT                NOT NULL CONSTRAINT [DF_ApiClients_IsActive] DEFAULT (1),
    [ExpiresAt]            DATETIME2          NULL,
    [LastUsedAt]           DATETIME2          NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_ApiClients_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]            DATETIME2          NULL,
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]            UNIQUEIDENTIFIER   NULL,
    [Version]              INT                NOT NULL CONSTRAINT [DF_ApiClients_Version] DEFAULT (0),
    CONSTRAINT [PK_ApiClients] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ApiClients_KeyPrefix] UNIQUE ([KeyPrefix]),
    CONSTRAINT [FK_ApiClients_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ApiClients_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ApiClients_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ApiClients_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
GO

-- integration.InboundMessages
--   Raw inbox. Receive fast (store + ACK), process later. DedupKey makes webhook + polling duplicates harmless.
CREATE TABLE [integration].[InboundMessages] (
    [Id]                  BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelId]           UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]              UNIQUEIDENTIFIER   NULL,
    [Source]              VARCHAR(10)        NOT NULL,
    [MessageType]         VARCHAR(50)        NOT NULL,  -- OrderCreated / OrderUpdated / OrderCancelled / ReturnRequested / TrackingUpdate / ...
    [ExternalRef]         VARCHAR(100)       NULL,
    [PlatformTimestamp]   DATETIME2          NULL,
    [DedupKey]            VARCHAR(250)       NOT NULL,  -- channel:shop:type:ref:platformTimestamp
    [Payload]             NVARCHAR(MAX)      NULL,  -- purged with buyer data
    [ContainsBuyerData]   BIT                NOT NULL CONSTRAINT [DF_InboundMessages_ContainsBuyerData] DEFAULT (1),
    [PayloadPurgedAt]     DATETIME2          NULL,
    [Status]              VARCHAR(12)        NOT NULL CONSTRAINT [DF_InboundMessages_Status] DEFAULT ('Pending'),
    [AttemptCount]        INT                NOT NULL CONSTRAINT [DF_InboundMessages_AttemptCount] DEFAULT (0),
    [NextAttemptAt]       DATETIME2          NULL,
    [LastError]           NVARCHAR(1000)     NULL,
    [ReceivedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_InboundMessages_ReceivedAt] DEFAULT (SYSUTCDATETIME()),
    [ProcessedAt]         DATETIME2          NULL,
    CONSTRAINT [PK_InboundMessages] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_InboundMessages_DedupKey] UNIQUE ([DedupKey]),
    CONSTRAINT [FK_InboundMessages_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_InboundMessages_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [CK_InboundMessages_Source] CHECK ([Source] IN ('Webhook', 'Polling', 'Import', 'Api')),
    CONSTRAINT [CK_InboundMessages_Status] CHECK ([Status] IN ('Pending', 'Processing', 'Processed', 'Skipped', 'Failed', 'DeadLetter'))
);
CREATE INDEX [IX_InboundMessages_Queue] ON [integration].[InboundMessages] ([Status], [NextAttemptAt]) WHERE [Status] IN ('Pending','Failed');
CREATE INDEX [IX_InboundMessages_Ref] ON [integration].[InboundMessages] ([ShopId], [ExternalRef]);
CREATE INDEX [IX_InboundMessages_Purge] ON [integration].[InboundMessages] ([ReceivedAt]) WHERE [PayloadPurgedAt] IS NULL AND [ContainsBuyerData] = 1;
GO

-- integration.OutboundJobs
--   Every call we owe a platform/carrier. Retried with backoff; failure kinds never mix: Transient (retry), Blackout (wait), Permanent (human).
CREATE TABLE [integration].[OutboundJobs] (
    [Id]                 BIGINT             IDENTITY(1,1) NOT NULL,
    [ShopId]             UNIQUEIDENTIFIER   NULL,
    [CarrierAccountId]   UNIQUEIDENTIFIER   NULL,
    [JobType]            VARCHAR(40)        NOT NULL,  -- PushStock / PushPrice / PushPromotion / ConfirmShipment / RequestLabel / CancelLabel / AckCancel / UploadInvoice / CreateParcel / ...
    [EntityType]         VARCHAR(40)        NULL,
    [EntityId]           UNIQUEIDENTIFIER   NULL,
    [IdempotencyKey]     VARCHAR(200)       NOT NULL,
    [Payload]            NVARCHAR(MAX)      NULL,
    [Priority]           INT                NOT NULL CONSTRAINT [DF_OutboundJobs_Priority] DEFAULT (100),
    [Status]             VARCHAR(16)        NOT NULL CONSTRAINT [DF_OutboundJobs_Status] DEFAULT ('Pending'),
    [FailureKind]        VARCHAR(10)        NULL,
    [AttemptCount]       INT                NOT NULL CONSTRAINT [DF_OutboundJobs_AttemptCount] DEFAULT (0),
    [MaxAttempts]        INT                NOT NULL CONSTRAINT [DF_OutboundJobs_MaxAttempts] DEFAULT (8),
    [NextAttemptAt]      DATETIME2          NULL,
    [LastError]          NVARCHAR(1000)     NULL,
    [LockedBy]           VARCHAR(100)       NULL,
    [LockedAt]           DATETIME2          NULL,
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_OutboundJobs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CompletedAt]        DATETIME2          NULL,
    CONSTRAINT [PK_OutboundJobs] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_OutboundJobs_IdempotencyKey] UNIQUE ([IdempotencyKey]),
    CONSTRAINT [FK_OutboundJobs_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_OutboundJobs_CarrierAccount] FOREIGN KEY ([CarrierAccountId]) REFERENCES [shipping].[CarrierAccounts] ([Id]),
    CONSTRAINT [CK_OutboundJobs_Status] CHECK ([Status] IN ('Pending', 'InProgress', 'Succeeded', 'RetryScheduled', 'WaitingBlackout', 'DeadLetter', 'Cancelled')),
    CONSTRAINT [CK_OutboundJobs_FailureKind] CHECK ([FailureKind] IS NULL OR [FailureKind] IN ('Transient', 'Blackout', 'Permanent'))
);
CREATE INDEX [IX_OutboundJobs_Queue] ON [integration].[OutboundJobs] ([Status], [Priority], [NextAttemptAt]) WHERE [Status] IN ('Pending','RetryScheduled','WaitingBlackout');
CREATE INDEX [IX_OutboundJobs_Shop] ON [integration].[OutboundJobs] ([ShopId], [Status]);
CREATE INDEX [IX_OutboundJobs_Entity] ON [integration].[OutboundJobs] ([EntityType], [EntityId]);
GO

-- integration.OutboxEvents
--   WMS -> OMS events, written in the SAME transaction as the ledger/SO change (StockChanged, SoAllocated, SoPacked, SoShipped, SoCancelConfirmed, ReturnReceived...).
CREATE TABLE [integration].[OutboxEvents] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [EventType]       VARCHAR(60)        NOT NULL,
    [AggregateType]   VARCHAR(40)        NOT NULL,
    [AggregateId]     UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]         UNIQUEIDENTIFIER   NULL,
    [ProductId]       UNIQUEIDENTIFIER   NULL,
    [WarehouseId]     UNIQUEIDENTIFIER   NULL,
    [Payload]         NVARCHAR(MAX)      NULL,
    [OccurredAt]      DATETIME2          NOT NULL CONSTRAINT [DF_OutboxEvents_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [ProcessedAt]     DATETIME2          NULL,
    [AttemptCount]    INT                NOT NULL CONSTRAINT [DF_OutboxEvents_AttemptCount] DEFAULT (0),
    [LastError]       NVARCHAR(1000)     NULL,
    CONSTRAINT [PK_OutboxEvents] PRIMARY KEY CLUSTERED ([Id])
);
CREATE INDEX [IX_OutboxEvents_Unprocessed] ON [integration].[OutboxEvents] ([Id]) WHERE [ProcessedAt] IS NULL;
CREATE INDEX [IX_OutboxEvents_Stock] ON [integration].[OutboxEvents] ([OwnerId], [ProductId]) WHERE [ProcessedAt] IS NULL AND [EventType] = 'StockChanged';
GO

-- integration.SyncCursors
--   Where polling got to, per shop + resource. Windows overlap slightly so nothing falls through.
CREATE TABLE [integration].[SyncCursors] (
    [Id]               UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_SyncCursors_Id] DEFAULT (NEWID()),
    [ShopId]           UNIQUEIDENTIFIER   NOT NULL,
    [Resource]         VARCHAR(40)        NOT NULL,  -- Orders / Returns / Items / Settlements / InvoiceRequests
    [CursorValue]      NVARCHAR(400)      NULL,
    [LastWindowFrom]   DATETIME2          NULL,
    [LastWindowTo]     DATETIME2          NULL,
    [LastRunAt]        DATETIME2          NULL,
    [LastRunStatus]    VARCHAR(12)        NULL,
    [LastError]        NVARCHAR(500)      NULL,
    CONSTRAINT [PK_SyncCursors] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_SyncCursors_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_SyncCursors_LastRunStatus] CHECK ([LastRunStatus] IS NULL OR [LastRunStatus] IN ('Ok', 'Failed', 'Skipped'))
);
CREATE UNIQUE INDEX [UX_SyncCursors_Shop_Resource] ON [integration].[SyncCursors] ([ShopId], [Resource]);
GO

-- integration.PlatformBlackouts
--   Announced windows when a platform disables APIs (e.g. Lazada stock/price/listing APIs around 11.11). Jobs wait instead of failing.
CREATE TABLE [integration].[PlatformBlackouts] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PlatformBlackouts_Id] DEFAULT (NEWID()),
    [ChannelId]   UNIQUEIDENTIFIER   NOT NULL,
    [Region]      VARCHAR(2)         NOT NULL CONSTRAINT [DF_PlatformBlackouts_Region] DEFAULT ('TH'),
    [ApiGroup]    VARCHAR(12)        NOT NULL,
    [StartsAt]    DATETIME2          NOT NULL,
    [EndsAt]      DATETIME2          NOT NULL,
    [Title]       NVARCHAR(200)      NOT NULL,
    [SourceUrl]   VARCHAR(500)       NULL,
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_PlatformBlackouts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2          NULL,
    [CreatedBy]   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER   NULL,
    [Version]     INT                NOT NULL CONSTRAINT [DF_PlatformBlackouts_Version] DEFAULT (0),
    CONSTRAINT [PK_PlatformBlackouts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PlatformBlackouts_ApiGroup] CHECK ([ApiGroup] IN ('Stock', 'Price', 'Listing', 'Image', 'All')),
    CONSTRAINT [CK_PlatformBlackouts_Window] CHECK ([EndsAt] > [StartsAt])
);
CREATE INDEX [IX_PlatformBlackouts_Window] ON [integration].[PlatformBlackouts] ([ChannelId], [StartsAt], [EndsAt]);
GO

-- integration.ApiCallLog
--   Short-retention call log (no payloads, no tokens).
CREATE TABLE [integration].[ApiCallLog] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelId]       UNIQUEIDENTIFIER   NULL,
    [CarrierId]       UNIQUEIDENTIFIER   NULL,
    [ShopId]          UNIQUEIDENTIFIER   NULL,
    [Direction]       VARCHAR(10)        NOT NULL,
    [Endpoint]        VARCHAR(200)       NOT NULL,
    [HttpStatus]      INT                NULL,
    [DurationMs]      INT                NULL,
    [ErrorCode]       VARCHAR(60)        NULL,
    [RequestId]       VARCHAR(100)       NULL,
    [OutboundJobId]   BIGINT             NULL,
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_ApiCallLog_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ApiCallLog] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_ApiCallLog_Direction] CHECK ([Direction] IN ('Outbound', 'Inbound'))
);
CREATE INDEX [IX_ApiCallLog_CreatedAt] ON [integration].[ApiCallLog] ([CreatedAt]);
CREATE INDEX [IX_ApiCallLog_Shop] ON [integration].[ApiCallLog] ([ShopId], [CreatedAt] DESC);
GO

/* --------------------------------------------------------------------------------------
   10b. Owner portal: who may log in for an Owner, and the event stream they see
   -------------------------------------------------------------------------------------- */

-- oms.OwnerPortalUsers
--   Links a login (security.Users) to the Owner it may see. A portal user sees ONLY rows of their Owner(s).
CREATE TABLE [oms].[OwnerPortalUsers] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerPortalUsers_Id] DEFAULT (NEWID()),
    [UserId]       UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]      UNIQUEIDENTIFIER   NOT NULL,
    [PortalRole]   VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerPortalUsers_PortalRole] DEFAULT ('Viewer'),  -- Operator: map SKU, key orders; Admin: manage shops + users
    [IsActive]     BIT                NOT NULL CONSTRAINT [DF_OwnerPortalUsers_IsActive] DEFAULT (1),
    [CreatedAt]    DATETIME2          NOT NULL CONSTRAINT [DF_OwnerPortalUsers_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]    DATETIME2          NULL,
    [CreatedBy]    UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER   NULL,
    [Version]      INT                NOT NULL CONSTRAINT [DF_OwnerPortalUsers_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerPortalUsers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerPortalUsers_PortalRole] CHECK ([PortalRole] IN ('Viewer', 'Operator', 'Admin'))
);
CREATE UNIQUE INDEX [UX_OwnerPortalUsers_User_Owner] ON [oms].[OwnerPortalUsers] ([UserId], [OwnerId]);
GO

-- oms.DashboardLayouts
--   Per-user dashboard: which widgets are shown, their order and size. Operators and portal users each keep their own.
CREATE TABLE [oms].[DashboardLayouts] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_DashboardLayouts_Id] DEFAULT (NEWID()),
    [UserId]         UNIQUEIDENTIFIER   NOT NULL,
    [DashboardKey]   VARCHAR(30)        NOT NULL CONSTRAINT [DF_DashboardLayouts_DashboardKey] DEFAULT ('overview'),  -- overview / shipping / portal
    [Name]           NVARCHAR(100)      NULL,
    [LayoutJson]     NVARCHAR(MAX)      NOT NULL,  -- [{widget, x, y, w, h, settings}]
    [IsDefault]      BIT                NOT NULL CONSTRAINT [DF_DashboardLayouts_IsDefault] DEFAULT (1),
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_DashboardLayouts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_DashboardLayouts_Version] DEFAULT (0),
    CONSTRAINT [PK_DashboardLayouts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_DashboardLayouts_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_DashboardLayouts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_DashboardLayouts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_DashboardLayouts_User_Key_Name] ON [oms].[DashboardLayouts] ([UserId], [DashboardKey], [Name]);
GO

-- oms.OwnerEvents
--   Owner-facing event stream (append-only). Projected from integration.OutboxEvents + OMS actions into plain business events; internal-only events are never written here.
CREATE TABLE [oms].[OwnerEvents] (
    [Id]                 BIGINT             IDENTITY(1,1) NOT NULL,
    [OwnerId]            UNIQUEIDENTIFIER   NOT NULL,
    [EventType]          VARCHAR(60)        NOT NULL,  -- OrderReceived / OrderOnHold / OrderShipped / Delivered / ReturnReceived / StockLow / StockSyncFailed / ShopReauthRequired / SlipFlagged / InvoiceIssued / ...
    [Category]           VARCHAR(15)        NOT NULL,
    [Severity]           VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerEvents_Severity] DEFAULT ('Info'),
    [Title]              NVARCHAR(300)      NOT NULL,
    [Detail]             NVARCHAR(1000)     NULL,
    [ShopId]             UNIQUEIDENTIFIER   NULL,
    [WarehouseId]        UNIQUEIDENTIFIER   NULL,
    [EntityType]         VARCHAR(40)        NULL,
    [EntityId]           UNIQUEIDENTIFIER   NULL,
    [EntityNumber]       VARCHAR(100)       NULL,  -- order no / tracking / SKU shown in the feed
    [NeedsOwnerAction]   BIT                NOT NULL CONSTRAINT [DF_OwnerEvents_NeedsOwnerAction] DEFAULT (0),  -- e.g. map SKU, re-connect shop, approve return
    [ResolvedAt]         DATETIME2          NULL,
    [OccurredAt]         DATETIME2          NOT NULL CONSTRAINT [DF_OwnerEvents_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_OwnerEvents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerEvents_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerEvents_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_OwnerEvents_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [CK_OwnerEvents_Category] CHECK ([Category] IN ('Order', 'Stock', 'Return', 'Shipping', 'Payment', 'Billing', 'Connection', 'Catalogue')),
    CONSTRAINT [CK_OwnerEvents_Severity] CHECK ([Severity] IN ('Info', 'Success', 'Warning', 'Error'))
);
CREATE INDEX [IX_OwnerEvents_Stream] ON [oms].[OwnerEvents] ([OwnerId], [Id] DESC);
CREATE INDEX [IX_OwnerEvents_Action] ON [oms].[OwnerEvents] ([OwnerId], [NeedsOwnerAction]) WHERE [NeedsOwnerAction] = 1 AND [ResolvedAt] IS NULL;
CREATE INDEX [IX_OwnerEvents_Entity] ON [oms].[OwnerEvents] ([EntityType], [EntityId]);
GO

-- oms.OwnerEventSubscriptions
--   Push the same stream outside the portal: email, LINE, or a signed webhook to the Owner own system.
CREATE TABLE [oms].[OwnerEventSubscriptions] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_Id] DEFAULT (NEWID()),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [Channel]                VARCHAR(10)        NOT NULL,
    [Endpoint]               NVARCHAR(500)      NOT NULL,
    [SecretEncrypted]        VARBINARY(MAX)     NULL,  -- webhook signing secret
    [CategoriesCsv]          VARCHAR(200)       NULL,  -- NULL = all categories
    [MinSeverity]            VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_MinSeverity] DEFAULT ('Info'),
    [IsActive]               BIT                NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_IsActive] DEFAULT (1),
    [LastDeliveredEventId]   BIGINT             NULL,
    [LastError]              NVARCHAR(500)      NULL,
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerEventSubscriptions] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerEventSubscriptions_Channel] CHECK ([Channel] IN ('Email', 'Line', 'Webhook')),
    CONSTRAINT [CK_OwnerEventSubscriptions_MinSeverity] CHECK ([MinSeverity] IN ('Info', 'Success', 'Warning', 'Error'))
);
CREATE INDEX [IX_OwnerEventSubscriptions_Owner] ON [oms].[OwnerEventSubscriptions] ([OwnerId], [IsActive]);
GO

/* --------------------------------------------------------------------------------------
   11. Platform settlement reconciliation
   -------------------------------------------------------------------------------------- */

-- oms.ChannelSettlements   [Phase 2 - schema only]
--   A payout statement from a platform.
CREATE TABLE [oms].[ChannelSettlements] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ChannelSettlements_Id] DEFAULT (NEWID()),
    [ShopId]         UNIQUEIDENTIFIER   NOT NULL,
    [StatementRef]   VARCHAR(100)       NOT NULL,
    [PeriodFrom]     DATE               NULL,
    [PeriodTo]       DATE               NULL,
    [PayoutAmount]   DECIMAL(18,2)      NOT NULL,
    [PayoutAt]       DATETIME2          NULL,
    [Status]         VARCHAR(20)        NOT NULL CONSTRAINT [DF_ChannelSettlements_Status] DEFAULT ('Imported'),
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_ChannelSettlements_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_ChannelSettlements_Version] DEFAULT (0),
    CONSTRAINT [PK_ChannelSettlements] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelSettlements_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ChannelSettlements_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ChannelSettlements_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ChannelSettlements_Status] CHECK ([Status] IN ('Imported', 'Matched', 'PartiallyMatched'))
);
CREATE UNIQUE INDEX [UX_ChannelSettlements_Shop_Ref] ON [oms].[ChannelSettlements] ([ShopId], [StatementRef]);
GO

-- oms.ChannelSettlementLines   [Phase 2 - schema only]
--   Statement transactions as the platform sends them.
CREATE TABLE [oms].[ChannelSettlementLines] (
    [Id]                    BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelSettlementId]   UNIQUEIDENTIFIER   NOT NULL,
    [ChannelOrderId]        UNIQUEIDENTIFIER   NULL,
    [ExternalOrderId]       VARCHAR(100)       NULL,
    [TransactionType]       VARCHAR(60)        NOT NULL,
    [FeeType]               VARCHAR(60)        NULL,
    [Amount]                DECIMAL(18,2)      NOT NULL,
    [RawJson]               NVARCHAR(MAX)      NULL,
    CONSTRAINT [PK_ChannelSettlementLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ChannelSettlementLines_ChannelSettlement] FOREIGN KEY ([ChannelSettlementId]) REFERENCES [oms].[ChannelSettlements] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ChannelSettlementLines_ChannelOrder] FOREIGN KEY ([ChannelOrderId]) REFERENCES [oms].[ChannelOrders] ([Id])
);
CREATE INDEX [IX_ChannelSettlementLines_Order] ON [oms].[ChannelSettlementLines] ([ChannelOrderId]);
CREATE INDEX [IX_ChannelSettlementLines_Settlement] ON [oms].[ChannelSettlementLines] ([ChannelSettlementId]);
GO

/* --------------------------------------------------------------------------------------
   12. AI chat core (reusable across projects): assistants, conversations, messages, tool calls. The assistant acts ONLY through registered tools that run with the user own permissions and Owner scope; every action is logged, and any change needs the user to confirm.
   -------------------------------------------------------------------------------------- */

-- ai.Assistants
--   A configured assistant (e.g. operations helper, portal helper). Prompt text lives in code/config and is versioned here.
CREATE TABLE [ai].[Assistants] (
    [Id]                UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Assistants_Id] DEFAULT (NEWID()),
    [AssistantKey]      VARCHAR(40)        NOT NULL,
    [Name]              NVARCHAR(100)      NOT NULL,
    [ModelName]         VARCHAR(60)        NOT NULL,
    [PromptVersion]     VARCHAR(20)        NOT NULL,
    [AllowedToolsCsv]   VARCHAR(1000)      NULL,
    [Audience]          VARCHAR(10)        NOT NULL CONSTRAINT [DF_Assistants_Audience] DEFAULT ('Operator'),
    [IsActive]          BIT                NOT NULL CONSTRAINT [DF_Assistants_IsActive] DEFAULT (1),
    [CreatedAt]         DATETIME2          NOT NULL CONSTRAINT [DF_Assistants_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2          NULL,
    [CreatedBy]         UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER   NULL,
    [Version]           INT                NOT NULL CONSTRAINT [DF_Assistants_Version] DEFAULT (0),
    CONSTRAINT [PK_Assistants] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Assistants_AssistantKey] UNIQUE ([AssistantKey]),
    CONSTRAINT [FK_Assistants_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Assistants_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Assistants_Audience] CHECK ([Audience] IN ('Operator', 'Portal', 'Both'))
);
GO

-- ai.Conversations
--   One chat thread of one user. Optional context = the record the user was looking at when asking.
CREATE TABLE [ai].[Conversations] (
    [Id]                  UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Conversations_Id] DEFAULT (NEWID()),
    [AssistantId]         UNIQUEIDENTIFIER   NOT NULL,
    [UserId]              UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]             UNIQUEIDENTIFIER   NULL,  -- set for portal users: hard scope for every tool call
    [Title]               NVARCHAR(200)      NULL,
    [ContextEntityType]   VARCHAR(40)        NULL,
    [ContextEntityId]     UNIQUEIDENTIFIER   NULL,
    [Status]              VARCHAR(10)        NOT NULL CONSTRAINT [DF_Conversations_Status] DEFAULT ('Open'),
    [LastMessageAt]       DATETIME2          NULL,
    [CreatedAt]           DATETIME2          NOT NULL CONSTRAINT [DF_Conversations_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]           DATETIME2          NULL,
    [CreatedBy]           UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]           UNIQUEIDENTIFIER   NULL,
    [Version]             INT                NOT NULL CONSTRAINT [DF_Conversations_Version] DEFAULT (0),
    CONSTRAINT [PK_Conversations] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_Conversations_Assistant] FOREIGN KEY ([AssistantId]) REFERENCES [ai].[Assistants] ([Id]),
    CONSTRAINT [FK_Conversations_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Conversations_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_Conversations_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Conversations_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Conversations_Status] CHECK ([Status] IN ('Open', 'Archived'))
);
CREATE INDEX [IX_Conversations_User] ON [ai].[Conversations] ([UserId], [LastMessageAt] DESC);
GO

-- ai.Messages
--   Messages in order. Content may be purged by retention without losing the audit of tool calls.
CREATE TABLE [ai].[Messages] (
    [Id]               BIGINT             IDENTITY(1,1) NOT NULL,
    [ConversationId]   UNIQUEIDENTIFIER   NOT NULL,
    [Role]             VARCHAR(10)        NOT NULL,
    [Content]          NVARCHAR(MAX)      NULL,
    [TokensIn]         INT                NULL,
    [TokensOut]        INT                NULL,
    [CreatedAt]        DATETIME2          NOT NULL CONSTRAINT [DF_Messages_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_Messages] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_Messages_Conversation] FOREIGN KEY ([ConversationId]) REFERENCES [ai].[Conversations] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_Messages_Role] CHECK ([Role] IN ('User', 'Assistant', 'Tool', 'System'))
);
CREATE INDEX [IX_Messages_Conversation] ON [ai].[Messages] ([ConversationId], [Id]);
GO

-- ai.ToolCalls
--   Every tool the assistant asked to run: arguments, result, who confirmed. Read tools run directly; write tools wait for confirmation.
CREATE TABLE [ai].[ToolCalls] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [MessageId]       BIGINT             NOT NULL,
    [ToolName]        VARCHAR(80)        NOT NULL,
    [ArgumentsJson]   NVARCHAR(MAX)      NULL,
    [IsWrite]         BIT                NOT NULL CONSTRAINT [DF_ToolCalls_IsWrite] DEFAULT (0),
    [Status]          VARCHAR(12)        NOT NULL CONSTRAINT [DF_ToolCalls_Status] DEFAULT ('Proposed'),
    [ConfirmedBy]     UNIQUEIDENTIFIER   NULL,
    [ConfirmedAt]     DATETIME2          NULL,
    [ResultSummary]   NVARCHAR(1000)     NULL,
    [EntityType]      VARCHAR(40)        NULL,
    [EntityId]        UNIQUEIDENTIFIER   NULL,
    [DurationMs]      INT                NULL,
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_ToolCalls_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ToolCalls] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ToolCalls_Message] FOREIGN KEY ([MessageId]) REFERENCES [ai].[Messages] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ToolCalls_ConfirmedBy] FOREIGN KEY ([ConfirmedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ToolCalls_Status] CHECK ([Status] IN ('Proposed', 'Confirmed', 'Executed', 'Rejected', 'Failed'))
);
CREATE INDEX [IX_ToolCalls_Message] ON [ai].[ToolCalls] ([MessageId]);
CREATE INDEX [IX_ToolCalls_Entity] ON [ai].[ToolCalls] ([EntityType], [EntityId]);
GO

-- ai.MessageFeedback
--   Thumbs up/down on an answer, for improving prompts and tools.
CREATE TABLE [ai].[MessageFeedback] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_MessageFeedback_Id] DEFAULT (NEWID()),
    [MessageId]   BIGINT             NOT NULL,
    [UserId]      UNIQUEIDENTIFIER   NOT NULL,
    [Rating]      VARCHAR(5)         NOT NULL,
    [Note]        NVARCHAR(500)      NULL,
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_MessageFeedback_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_MessageFeedback] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_MessageFeedback_Message] FOREIGN KEY ([MessageId]) REFERENCES [ai].[Messages] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_MessageFeedback_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_MessageFeedback_Rating] CHECK ([Rating] IN ('Up', 'Down'))
);
CREATE UNIQUE INDEX [UX_MessageFeedback_Message_User] ON [ai].[MessageFeedback] ([MessageId], [UserId]);
GO

/* --------------------------------------------------------------------------------------
   13. Bulk Excel jobs (added after v1.2 review: import / update / export with validate-then-confirm)
   -------------------------------------------------------------------------------------- */

-- integration.BulkJobs
--   One Excel/CSV import, update or export job. The file is validated first; nothing is written until confirmed.
CREATE TABLE [integration].[BulkJobs] (
    [Id]            UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_BulkJobs_Id] DEFAULT (NEWSEQUENTIALID()),
    [OwnerId]       UNIQUEIDENTIFIER   NULL,      -- NULL = operator-level job
    [JobType]       VARCHAR(40)        NOT NULL,  -- e.g. OrderImport, OrderUpdate, ProductImport, PriceUpdate, SkuMap, SkuUnmap, TrackingUpdate
    [Mode]          VARCHAR(10)        NOT NULL,  -- Import | Update | Export
    [FileName]      NVARCHAR(260)      NOT NULL,
    [FileUrl]       NVARCHAR(500)      NULL,
    [ErrorFileUrl]  NVARCHAR(500)      NULL,      -- rows with problems + reason, for download
    [Status]        VARCHAR(20)        NOT NULL CONSTRAINT [DF_BulkJobs_Status] DEFAULT ('Uploaded'),
    [OnError]       VARCHAR(12)        NOT NULL CONSTRAINT [DF_BulkJobs_OnError] DEFAULT ('SkipBadRows'),
    [TotalRows]     INT                NOT NULL CONSTRAINT [DF_BulkJobs_TotalRows] DEFAULT (0),
    [OkRows]        INT                NOT NULL CONSTRAINT [DF_BulkJobs_OkRows] DEFAULT (0),
    [WarningRows]   INT                NOT NULL CONSTRAINT [DF_BulkJobs_WarningRows] DEFAULT (0),
    [ErrorRows]     INT                NOT NULL CONSTRAINT [DF_BulkJobs_ErrorRows] DEFAULT (0),
    [AppliedRows]   INT                NOT NULL CONSTRAINT [DF_BulkJobs_AppliedRows] DEFAULT (0),
    [StartedAt]     DATETIME2          NULL,
    [FinishedAt]    DATETIME2          NULL,
    [CreatedAt]     DATETIME2          NOT NULL CONSTRAINT [DF_BulkJobs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]     DATETIME2          NULL,
    [CreatedBy]     UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]     UNIQUEIDENTIFIER   NULL,
    [Version]       INT                NOT NULL CONSTRAINT [DF_BulkJobs_Version] DEFAULT (0),
    CONSTRAINT [PK_BulkJobs] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BulkJobs_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BulkJobs_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BulkJobs_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_BulkJobs_Mode] CHECK ([Mode] IN ('Import', 'Update', 'Export')),
    CONSTRAINT [CK_BulkJobs_Status] CHECK ([Status] IN ('Uploaded', 'Validating', 'Validated', 'Applying', 'Completed', 'Failed', 'Cancelled')),
    CONSTRAINT [CK_BulkJobs_OnError] CHECK ([OnError] IN ('SkipBadRows', 'AllOrNothing'))
);
CREATE INDEX [IX_BulkJobs_Owner_CreatedAt] ON [integration].[BulkJobs] ([OwnerId], [CreatedAt] DESC) INCLUDE ([JobType], [Mode], [Status], [FileName], [TotalRows], [ErrorRows]);
CREATE INDEX [IX_BulkJobs_Active] ON [integration].[BulkJobs] ([Status], [CreatedAt]) WHERE [Status] IN ('Uploaded', 'Validating', 'Applying');
GO

-- integration.BulkJobRows
--   Per-row validation result. Only rows with a warning or an error are stored (append-only).
CREATE TABLE [integration].[BulkJobRows] (
    [Id]          BIGINT             IDENTITY(1,1) NOT NULL,
    [BulkJobId]   UNIQUEIDENTIFIER   NOT NULL,
    [RowNo]       INT                NOT NULL,
    [Severity]    VARCHAR(8)         NOT NULL,   -- Warning | Error
    [ColumnName]  NVARCHAR(100)      NULL,
    [RawValue]    NVARCHAR(400)      NULL,
    [ReasonCode]  VARCHAR(40)        NOT NULL,
    [Message]     NVARCHAR(400)      NOT NULL,
    CONSTRAINT [PK_BulkJobRows] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BulkJobRows_BulkJob] FOREIGN KEY ([BulkJobId]) REFERENCES [integration].[BulkJobs] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_BulkJobRows_Severity] CHECK ([Severity] IN ('Warning', 'Error'))
);
CREATE INDEX [IX_BulkJobRows_Job_Row] ON [integration].[BulkJobRows] ([BulkJobId], [RowNo]) INCLUDE ([Severity], [ColumnName], [ReasonCode], [Message]);
GO

-- PART B ---------------------------------------------------------------------------------
-- Channels the OMS needs. master.Channels.Type CHECK already allows Direct / Marketplace.
INSERT INTO [master].[Channels] ([Id], [Code], [Name], [Type], [DisplayOrder], [IsActive], [CreatedAt])
SELECT NEWID(), v.Code, v.Name, v.Type, v.DisplayOrder, 1, SYSUTCDATETIME()
FROM (VALUES
    ('SHOPEE', N'Shopee',        'Marketplace', 10),
    ('LAZADA', N'Lazada',        'Marketplace', 20),
    ('TIKTOK', N'TikTok Shop',   'Marketplace', 30),
    ('WEBSTORE', N'Webstore (Shopify / WooCommerce / own site)', 'Direct', 35),
    ('MANUAL', N'Manual entry',  'Direct',      40),
    ('IMPORT', N'File import',   'Direct',      50),
    ('API',    N'Owner API',     'Direct',      60)
) AS v(Code, Name, Type, DisplayOrder)
WHERE NOT EXISTS (SELECT 1 FROM [master].[Channels] c WHERE c.[Code] = v.Code);
GO

-- PART C ---------------------------------------------------------------------------------
-- Changes on existing WMS tables. Each one touches shipped behaviour - decide before migrating.
-- C1 + C2 decided 2026-12-10 and migrated as Migration_20261210_019_AddOmsColumnsToOutbound.
-- C3 a/c/d decided 2026-12-10 (code, no DDL); b and e deferred. See docs/oms/README.md.

-- C1. outbound.SalesOrders: carry the platform ship-by deadline so pick priority can use it.
ALTER TABLE [outbound].[SalesOrders] ADD [ShipByDeadline] DATETIME2 NULL;
GO
CREATE INDEX [IX_SalesOrders_ShipByDeadline] ON [outbound].[SalesOrders] ([ShipByDeadline]) WHERE [ShipByDeadline] IS NOT NULL;
GO

-- C2. outbound.Shipments: link the real carrier (today CarrierName is free text).
ALTER TABLE [outbound].[Shipments] ADD [CarrierId] UNIQUEIDENTIFIER NULL
    CONSTRAINT [FK_Shipments_Carrier] FOREIGN KEY REFERENCES [master].[Carriers] ([Id]);
GO

/* C3. NOT scripted here - needs a decision first:
   a) outbound.SalesOrders.CustomerId is NOT NULL. Marketplace buyers must not become master.Customers
      rows (PII, volume). Proposed: one placeholder customer per shop -> oms.Shops.DefaultCustomerId.
   b) outbound.Cartons has UX_Cartons_PackTask (1 carton per pack task). Multi-parcel orders and the
      per-box weight surcharge need N cartons per pack task - drop that unique index when ready.
   c) outbound.SalesOrders status flow needs a cancel path after Open (Allocated/Picking/Packed ->
      Cancelled) with allocation release, to answer oms.FulfillmentOrders.WmsCancelResult.
   d) Sellable stock (AfterReceived vs AfterPutaway) needs a way to tell staging locations from
      storage locations on master.Locations; ATP calculation lives in a service, not in this DDL.
   e) WMS services must write integration.OutboxEvents in the same transaction as inventory.Stock /
      SalesOrder changes, and billing.BillableActivities at receive / pick / pack / ship / return.
*/
