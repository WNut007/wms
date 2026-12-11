using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 11: Platform settlement reconciliation (2 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210015L)]
[Tags("Tenant")]
public class Migration_20261210_015_CreateOmsSettlementTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.ChannelSettlements   [Phase 2 - schema only]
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
CREATE UNIQUE INDEX [UX_ChannelSettlements_Shop_Ref] ON [oms].[ChannelSettlements] ([ShopId], [StatementRef]);");

        Execute.Sql(@"-- oms.ChannelSettlementLines   [Phase 2 - schema only]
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
CREATE INDEX [IX_ChannelSettlementLines_Settlement] ON [oms].[ChannelSettlementLines] ([ChannelSettlementId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelSettlementLines', N'U') IS NOT NULL DROP TABLE [oms].[ChannelSettlementLines];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelSettlements', N'U') IS NOT NULL DROP TABLE [oms].[ChannelSettlements];");
    }
}
