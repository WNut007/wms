using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Order entry grid:
//   - oms.DeliveryPoints   per-owner list of drop points (region → branch + address) for B2B orders.
//                          A draft line may name one; on confirm the draft becomes one order per drop point.
//   - oms.OrderDrafts      an order being keyed. Lines are saved as they are typed so the grid can page on
//                          the server and nothing is lost when the page closes. Not an order: list pages,
//                          sync jobs and billing never read drafts.
//   - oms.OrderDraftLines  Seq = the order lines were keyed (newest first view); Position = the line number (#)
//                          the user sees and reorders. Deleted lines are kept (IsDeleted) so delete can be undone.
[Migration(20261210028L)]
[Tags("Tenant")]
public class Migration_20261210_028_OmsOrderDrafts : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [oms].[DeliveryPoints] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_DeliveryPoints_Id] DEFAULT (NEWID()),
    [OwnerId]        UNIQUEIDENTIFIER   NOT NULL,
    [Region]         NVARCHAR(60)       NOT NULL,
    [Name]           NVARCHAR(200)      NOT NULL,
    [Code]           VARCHAR(30)        NULL,
    [RecipientName]  NVARCHAR(200)      NOT NULL,
    [RecipientPhone] VARCHAR(20)        NULL,
    [PostalCode]     VARCHAR(5)         NOT NULL,
    [SubDistrictId]  UNIQUEIDENTIFIER   NULL,
    [AddressLine]    NVARCHAR(500)      NOT NULL,
    [IsActive]       BIT                NOT NULL CONSTRAINT [DF_DeliveryPoints_IsActive] DEFAULT (1),
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_DeliveryPoints_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_DeliveryPoints_Version] DEFAULT (0),
    CONSTRAINT [PK_DeliveryPoints] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_DeliveryPoints_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_DeliveryPoints_SubDistrict] FOREIGN KEY ([SubDistrictId]) REFERENCES [master].[GeoSubDistricts] ([Id]),
    CONSTRAINT [FK_DeliveryPoints_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_DeliveryPoints_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_DeliveryPoints_Owner_Region_Name] ON [oms].[DeliveryPoints] ([OwnerId], [Region], [Name]);

CREATE TABLE [oms].[OrderDrafts] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OrderDrafts_Id] DEFAULT (NEWID()),
    [OwnerId]     UNIQUEIDENTIFIER   NOT NULL,
    [Status]      VARCHAR(12)        NOT NULL CONSTRAINT [DF_OrderDrafts_Status] DEFAULT ('Open'),
    [HeaderJson]  NVARCHAR(MAX)      NULL,
    [LastSeq]     INT                NOT NULL CONSTRAINT [DF_OrderDrafts_LastSeq] DEFAULT (0),
    [ResultJson]  NVARCHAR(MAX)      NULL,      -- orders created on confirm: [{id, number}]
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_OrderDrafts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2          NULL,
    [CreatedBy]   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER   NULL,
    CONSTRAINT [PK_OrderDrafts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OrderDrafts_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OrderDrafts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OrderDrafts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OrderDrafts_Status] CHECK ([Status] IN ('Open', 'Submitted', 'Discarded'))
);
CREATE INDEX [IX_OrderDrafts_Owner_Status] ON [oms].[OrderDrafts] ([OwnerId], [Status], [CreatedBy]);

CREATE TABLE [oms].[OrderDraftLines] (
    [Id]              BIGINT IDENTITY(1,1) NOT NULL,
    [DraftId]         UNIQUEIDENTIFIER   NOT NULL,
    [Seq]             INT                NOT NULL,
    [Position]        INT                NOT NULL,
    [ProductId]       UNIQUEIDENTIFIER   NULL,      -- null = pack / bundle SKU, resolved by code on confirm
    [ProductCode]     VARCHAR(100)       NOT NULL,
    [ItemName]        NVARCHAR(500)      NOT NULL,
    [UomId]           UNIQUEIDENTIFIER   NULL,
    [UomCode]         NVARCHAR(20)       NULL,
    [Quantity]        DECIMAL(18,4)      NOT NULL,
    [UnitPrice]       DECIMAL(18,2)      NULL,
    [LineDiscount]    DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_OrderDraftLines_LineDiscount] DEFAULT (0),
    [WeightKg]        DECIMAL(10,3)      NULL,      -- per unit of UomId
    [DeliveryPointId] UNIQUEIDENTIFIER   NULL,
    [IsDeleted]       BIT                NOT NULL CONSTRAINT [DF_OrderDraftLines_IsDeleted] DEFAULT (0),
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_OrderDraftLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]       DATETIME2          NULL,
    CONSTRAINT [PK_OrderDraftLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OrderDraftLines_Draft] FOREIGN KEY ([DraftId]) REFERENCES [oms].[OrderDrafts] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_OrderDraftLines_DeliveryPoint] FOREIGN KEY ([DeliveryPointId]) REFERENCES [oms].[DeliveryPoints] ([Id]),
    CONSTRAINT [CK_OrderDraftLines_Quantity] CHECK ([Quantity] > 0),
    CONSTRAINT [CK_OrderDraftLines_Money] CHECK ([LineDiscount] >= 0 AND ([UnitPrice] IS NULL OR [UnitPrice] >= 0))
);
CREATE INDEX [IX_OrderDraftLines_Draft_Position] ON [oms].[OrderDraftLines] ([DraftId], [IsDeleted], [Position])
    INCLUDE ([Seq], [Quantity], [UnitPrice], [LineDiscount], [WeightKg]);
CREATE INDEX [IX_OrderDraftLines_Draft_Seq] ON [oms].[OrderDraftLines] ([DraftId], [IsDeleted], [Seq]);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP TABLE IF EXISTS [oms].[OrderDraftLines];
DROP TABLE IF EXISTS [oms].[OrderDrafts];
DROP TABLE IF EXISTS [oms].[DeliveryPoints];");
    }
}
