using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 7: Returns (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210010L)]
[Tags("Tenant")]
public class Migration_20261210_010_CreateReturnsTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- returns.ReturnRequests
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
CREATE INDEX [IX_ReturnRequests_Status] ON [returns].[ReturnRequests] ([Status], [ReturnType]);");

        Execute.Sql(@"-- returns.ReturnRequestLines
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
);");

        Execute.Sql(@"-- returns.ReturnReceipts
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
CREATE INDEX [IX_ReturnReceipts_Tracking] ON [returns].[ReturnReceipts] ([ScannedTrackingNumber]);");

        Execute.Sql(@"-- returns.ReturnReceiptLines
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
CREATE INDEX [IX_ReturnReceiptLines_Receipt] ON [returns].[ReturnReceiptLines] ([ReturnReceiptId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'returns.ReturnReceiptLines', N'U') IS NOT NULL DROP TABLE [returns].[ReturnReceiptLines];");
        Execute.Sql(@"IF OBJECT_ID(N'returns.ReturnReceipts', N'U') IS NOT NULL DROP TABLE [returns].[ReturnReceipts];");
        Execute.Sql(@"IF OBJECT_ID(N'returns.ReturnRequestLines', N'U') IS NOT NULL DROP TABLE [returns].[ReturnRequestLines];");
        Execute.Sql(@"IF OBJECT_ID(N'returns.ReturnRequests', N'U') IS NOT NULL DROP TABLE [returns].[ReturnRequests];");
    }
}
