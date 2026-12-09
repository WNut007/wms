using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 4b: AI-assisted verification of orders and payment slips (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210007L)]
[Tags("Tenant")]
public class Migration_20261210_007_CreateOmsVerificationTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.OwnerBankAccounts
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
CREATE INDEX [IX_OwnerBankAccounts_Owner] ON [oms].[OwnerBankAccounts] ([OwnerId], [IsActive]);");

        Execute.Sql(@"-- oms.VerificationRules
--   A configured condition. Built-in types take parameters; Custom takes a plain-language condition the AI evaluates. Most specific scope wins (Shop > Owner > all).
CREATE TABLE [oms].[VerificationRules] (
    [Id]                  UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_VerificationRules_Id] DEFAULT (NEWID()),
    [OwnerId]             UNIQUEIDENTIFIER   NULL,
    [ShopId]              UNIQUEIDENTIFIER   NULL,
    [Name]                NVARCHAR(200)      NOT NULL,
    [RuleType]            VARCHAR(25)        NOT NULL,
    [ParamsJson]          NVARCHAR(MAX)      NULL,  -- e.g. {""toleranceBaht"":0,""maxAgeHours"":48}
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
CREATE INDEX [IX_VerificationRules_Scope] ON [oms].[VerificationRules] ([OwnerId], [ShopId], [IsActive]);");

        Execute.Sql(@"-- oms.PaymentSlips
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
CREATE INDEX [IX_PaymentSlips_Queue] ON [oms].[PaymentSlips] ([MatchStatus], [CreatedAt]);");

        Execute.Sql(@"-- oms.OrderVerifications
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
CREATE INDEX [IX_OrderVerifications_Order] ON [oms].[OrderVerifications] ([ChannelOrderId], [CheckedAt]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.OrderVerifications', N'U') IS NOT NULL DROP TABLE [oms].[OrderVerifications];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.PaymentSlips', N'U') IS NOT NULL DROP TABLE [oms].[PaymentSlips];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.VerificationRules', N'U') IS NOT NULL DROP TABLE [oms].[VerificationRules];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerBankAccounts', N'U') IS NOT NULL DROP TABLE [oms].[OwnerBankAccounts];");
    }
}
