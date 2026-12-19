using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 8: 3PL service billing: rate cards, activities, charges, invoices (10 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210011L)]
[Tags("Tenant")]
public class Migration_20261210_011_CreateBillingTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- billing.RateCards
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
CREATE INDEX [IX_RateCards_Owner_Effective] ON [billing].[RateCards] ([OwnerId], [EffectiveFrom], [EffectiveTo]);");

        Execute.Sql(@"-- billing.RateCardLines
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
CREATE UNIQUE INDEX [UX_RateCardLines_Card_Activity] ON [billing].[RateCardLines] ([RateCardId], [ActivityType]);");

        Execute.Sql(@"-- billing.RateCardTiers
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
CREATE UNIQUE INDEX [UX_RateCardTiers_Line_From] ON [billing].[RateCardTiers] ([RateCardLineId], [RangeFrom]);");

        Execute.Sql(@"-- billing.SurchargeRules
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
CREATE UNIQUE INDEX [UX_SurchargeRules_Card_Code] ON [billing].[SurchargeRules] ([RateCardId], [Code]);");

        Execute.Sql(@"-- billing.BillingRuns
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
CREATE INDEX [IX_BillingRuns_Owner_Period] ON [billing].[BillingRuns] ([OwnerId], [PeriodFrom]);");

        Execute.Sql(@"-- billing.BillableActivities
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
CREATE INDEX [IX_BillableActivities_Run] ON [billing].[BillableActivities] ([BillingRunId]);");

        Execute.Sql(@"-- billing.Invoices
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
CREATE INDEX [IX_Invoices_Owner_Date] ON [billing].[Invoices] ([OwnerId], [InvoiceDate] DESC);");

        Execute.Sql(@"-- billing.InvoiceLines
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
CREATE UNIQUE INDEX [UX_InvoiceLines_Invoice_LineNumber] ON [billing].[InvoiceLines] ([InvoiceId], [LineNumber]);");

        Execute.Sql(@"-- billing.ChargeLines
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
CREATE INDEX [IX_ChargeLines_Activity] ON [billing].[ChargeLines] ([BillableActivityId]);");

        Execute.Sql(@"-- billing.CreditNotes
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
);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'billing.CreditNotes', N'U') IS NOT NULL DROP TABLE [billing].[CreditNotes];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.ChargeLines', N'U') IS NOT NULL DROP TABLE [billing].[ChargeLines];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.InvoiceLines', N'U') IS NOT NULL DROP TABLE [billing].[InvoiceLines];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.Invoices', N'U') IS NOT NULL DROP TABLE [billing].[Invoices];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.BillableActivities', N'U') IS NOT NULL DROP TABLE [billing].[BillableActivities];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.BillingRuns', N'U') IS NOT NULL DROP TABLE [billing].[BillingRuns];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.SurchargeRules', N'U') IS NOT NULL DROP TABLE [billing].[SurchargeRules];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.RateCardTiers', N'U') IS NOT NULL DROP TABLE [billing].[RateCardTiers];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.RateCardLines', N'U') IS NOT NULL DROP TABLE [billing].[RateCardLines];");
        Execute.Sql(@"IF OBJECT_ID(N'billing.RateCards', N'U') IS NOT NULL DROP TABLE [billing].[RateCards];");
    }
}
