using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 6: Shipping: carrier accounts, parcels, manifests, self-pickup, COD (9 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210009L)]
[Tags("Tenant")]
public class Migration_20261210_009_CreateShippingTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- shipping.CarrierAccounts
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
CREATE INDEX [IX_CarrierAccounts_Owner] ON [shipping].[CarrierAccounts] ([OwnerId], [IsActive]);");

        Execute.Sql(@"-- shipping.CarrierSelectionRules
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
CREATE INDEX [IX_CarrierSelectionRules_Owner_Priority] ON [shipping].[CarrierSelectionRules] ([OwnerId], [Priority]);");

        Execute.Sql(@"-- shipping.Manifests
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
);");

        Execute.Sql(@"-- shipping.Parcels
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
CREATE UNIQUE INDEX [UX_Parcels_Carton] ON [shipping].[Parcels] ([CartonId]) WHERE [CartonId] IS NOT NULL;");

        Execute.Sql(@"-- shipping.ParcelTrackingEvents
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
CREATE UNIQUE INDEX [UX_ParcelTrackingEvents_Dedup] ON [shipping].[ParcelTrackingEvents] ([ParcelId], [EventCode], [OccurredAt]);");

        Execute.Sql(@"-- shipping.PickupHandovers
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
);");

        Execute.Sql(@"-- shipping.CarrierRemittances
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
CREATE UNIQUE INDEX [UX_CarrierRemittances_Account_Ref] ON [shipping].[CarrierRemittances] ([CarrierAccountId], [RemittanceRef]);");

        Execute.Sql(@"-- shipping.OwnerCodPayouts   [only if CodRemitTo = Operator is used]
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
);");

        Execute.Sql(@"-- shipping.CodCollections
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
CREATE INDEX [IX_CodCollections_Owner_Status] ON [shipping].[CodCollections] ([OwnerId], [Status]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'shipping.CodCollections', N'U') IS NOT NULL DROP TABLE [shipping].[CodCollections];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.OwnerCodPayouts', N'U') IS NOT NULL DROP TABLE [shipping].[OwnerCodPayouts];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.CarrierRemittances', N'U') IS NOT NULL DROP TABLE [shipping].[CarrierRemittances];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.PickupHandovers', N'U') IS NOT NULL DROP TABLE [shipping].[PickupHandovers];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.ParcelTrackingEvents', N'U') IS NOT NULL DROP TABLE [shipping].[ParcelTrackingEvents];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.Parcels', N'U') IS NOT NULL DROP TABLE [shipping].[Parcels];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.Manifests', N'U') IS NOT NULL DROP TABLE [shipping].[Manifests];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.CarrierSelectionRules', N'U') IS NOT NULL DROP TABLE [shipping].[CarrierSelectionRules];");
        Execute.Sql(@"IF OBJECT_ID(N'shipping.CarrierAccounts', N'U') IS NOT NULL DROP TABLE [shipping].[CarrierAccounts];");
    }
}
