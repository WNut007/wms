using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 4: Orders: channel order -> fulfillment order -> WMS sales order (7 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210006L)]
[Tags("Tenant")]
public class Migration_20261210_006_CreateOmsOrderTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.ChannelOrders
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
CREATE INDEX [IX_ChannelOrders_PurgeDue] ON [oms].[ChannelOrders] ([BuyerDataPurgeAfter]) WHERE [BuyerDataPurgedAt] IS NULL AND [BuyerDataPurgeAfter] IS NOT NULL;");

        Execute.Sql(@"-- oms.ChannelOrderLines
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
CREATE INDEX [IX_ChannelOrderLines_ChannelItem] ON [oms].[ChannelOrderLines] ([ChannelItemId]);");

        Execute.Sql(@"-- oms.ChannelOrderHolds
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
CREATE INDEX [IX_ChannelOrderHolds_Order] ON [oms].[ChannelOrderHolds] ([ChannelOrderId]);");

        Execute.Sql(@"-- oms.ChannelOrderStatusHistory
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
CREATE INDEX [IX_ChannelOrderStatusHistory_Order] ON [oms].[ChannelOrderStatusHistory] ([ChannelOrderId], [ChangedAt]);");

        Execute.Sql(@"-- oms.ChannelOrderFees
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
CREATE INDEX [IX_ChannelOrderFees_Order] ON [oms].[ChannelOrderFees] ([ChannelOrderId]);");

        Execute.Sql(@"-- oms.FulfillmentOrders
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
CREATE INDEX [IX_FulfillmentOrders_Owner_Status] ON [oms].[FulfillmentOrders] ([OwnerId], [Status]);");

        Execute.Sql(@"-- oms.FulfillmentOrderLines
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
CREATE INDEX [IX_FulfillmentOrderLines_Reserved] ON [oms].[FulfillmentOrderLines] ([OwnerId], [ProductId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.FulfillmentOrderLines', N'U') IS NOT NULL DROP TABLE [oms].[FulfillmentOrderLines];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.FulfillmentOrders', N'U') IS NOT NULL DROP TABLE [oms].[FulfillmentOrders];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrderFees', N'U') IS NOT NULL DROP TABLE [oms].[ChannelOrderFees];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrderStatusHistory', N'U') IS NOT NULL DROP TABLE [oms].[ChannelOrderStatusHistory];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrderHolds', N'U') IS NOT NULL DROP TABLE [oms].[ChannelOrderHolds];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrderLines', N'U') IS NOT NULL DROP TABLE [oms].[ChannelOrderLines];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrders', N'U') IS NOT NULL DROP TABLE [oms].[ChannelOrders];");
    }
}
