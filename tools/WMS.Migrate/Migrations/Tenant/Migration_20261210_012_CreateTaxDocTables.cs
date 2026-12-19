using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 9: Buyer documents: receipt / abbreviated tax invoice in the box, QR request, full tax invoice (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210012L)]
[Tags("Tenant")]
public class Migration_20261210_012_CreateTaxDocTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- taxdoc.OwnerDocProfiles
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
);");

        Execute.Sql(@"-- taxdoc.DocumentSequences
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
CREATE UNIQUE INDEX [UX_DocumentSequences_Owner_Type_Period] ON [taxdoc].[DocumentSequences] ([OwnerId], [DocType], [PeriodKey]);");

        Execute.Sql(@"-- taxdoc.BuyerInvoiceRequests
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
CREATE INDEX [IX_BuyerInvoiceRequests_Queue] ON [taxdoc].[BuyerInvoiceRequests] ([OwnerId], [Status]);");

        Execute.Sql(@"-- taxdoc.BuyerDocuments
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
CREATE UNIQUE INDEX [UX_BuyerDocuments_QrToken] ON [taxdoc].[BuyerDocuments] ([QrToken]) WHERE [QrToken] IS NOT NULL;");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'taxdoc.BuyerDocuments', N'U') IS NOT NULL DROP TABLE [taxdoc].[BuyerDocuments];");
        Execute.Sql(@"IF OBJECT_ID(N'taxdoc.BuyerInvoiceRequests', N'U') IS NOT NULL DROP TABLE [taxdoc].[BuyerInvoiceRequests];");
        Execute.Sql(@"IF OBJECT_ID(N'taxdoc.DocumentSequences', N'U') IS NOT NULL DROP TABLE [taxdoc].[DocumentSequences];");
        Execute.Sql(@"IF OBJECT_ID(N'taxdoc.OwnerDocProfiles', N'U') IS NOT NULL DROP TABLE [taxdoc].[OwnerDocProfiles];");
    }
}
