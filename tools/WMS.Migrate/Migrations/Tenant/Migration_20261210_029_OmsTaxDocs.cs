using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Buyer tax documents (tables from _012) + the 3PL's own company on its billing invoices.
//   - taxdoc.BuyerDocumentLines: lines are copied onto the document when it is issued (an issued tax document
//     never changes, even if the order does later).
//   - taxdoc.BuyerDocuments: seller identity + VAT rate copied at issue time; CreditNote reason.
//   - billing.IssuerProfile: one row, the tenant's (3PL's) legal identity printed on billing invoices.
//   - billing.Invoices.IssuerJson: that identity frozen when the invoice is issued.
//   - permission function OMS.TAX_DOCS (MANAGER view/add/edit/approve; ADMIN via the bypass).
[Migration(20261210029L)]
[Tags("Tenant")]
public class Migration_20261210_029_OmsTaxDocs : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [taxdoc].[BuyerDocumentLines] (
    [Id]            BIGINT IDENTITY(1,1) NOT NULL,
    [DocumentId]    UNIQUEIDENTIFIER   NOT NULL,
    [LineNo]        INT                NOT NULL,
    [Sku]           VARCHAR(100)       NULL,
    [Description]   NVARCHAR(500)      NOT NULL,
    [Quantity]      DECIMAL(18,4)      NOT NULL,
    [UnitPrice]     DECIMAL(18,2)      NOT NULL,
    [Discount]      DECIMAL(18,2)      NOT NULL CONSTRAINT [DF_BuyerDocumentLines_Discount] DEFAULT (0),
    [Amount]        DECIMAL(18,2)      NOT NULL,
    CONSTRAINT [PK_BuyerDocumentLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BuyerDocumentLines_Document] FOREIGN KEY ([DocumentId]) REFERENCES [taxdoc].[BuyerDocuments] ([Id]) ON DELETE CASCADE
);
CREATE INDEX [IX_BuyerDocumentLines_Document] ON [taxdoc].[BuyerDocumentLines] ([DocumentId], [LineNo]);");

        Execute.Sql(@"
ALTER TABLE [taxdoc].[BuyerDocuments] ADD
    [SellerLegalName]   NVARCHAR(200)  NULL,
    [SellerTaxId]       VARCHAR(20)    NULL,
    [SellerBranchCode]  VARCHAR(10)    NULL,
    [SellerAddress]     NVARCHAR(500)  NULL,
    [VatRate]           DECIMAL(5,2)   NOT NULL CONSTRAINT [DF_BuyerDocuments_VatRate] DEFAULT (0),
    [ShippingFee]       DECIMAL(18,2)  NOT NULL CONSTRAINT [DF_BuyerDocuments_ShippingFee] DEFAULT (0),
    [Discount]          DECIMAL(18,2)  NOT NULL CONSTRAINT [DF_BuyerDocuments_Discount] DEFAULT (0),
    [Reason]            NVARCHAR(500)  NULL;");

        Execute.Sql(@"
CREATE INDEX [IX_BuyerDocuments_Owner_Issue] ON [taxdoc].[BuyerDocuments] ([OwnerId], [IssueDate] DESC, [DocNumber] DESC);");

        Execute.Sql(@"
CREATE TABLE [billing].[IssuerProfile] (
    [Id]           INT                NOT NULL CONSTRAINT [DF_IssuerProfile_Id] DEFAULT (1),
    [LegalName]    NVARCHAR(200)      NOT NULL,
    [TaxId]        VARCHAR(20)        NULL,
    [BranchCode]   VARCHAR(10)        NULL,
    [Address]      NVARCHAR(500)      NULL,
    [Phone]        VARCHAR(30)        NULL,
    [Email]        VARCHAR(200)       NULL,
    [BankDetails]  NVARCHAR(500)      NULL,
    [UpdatedAt]    DATETIME2          NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER   NULL,
    [Version]      INT                NOT NULL CONSTRAINT [DF_IssuerProfile_Version] DEFAULT (0),
    CONSTRAINT [PK_IssuerProfile] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_IssuerProfile_Single] CHECK ([Id] = 1),
    CONSTRAINT [FK_IssuerProfile_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
ALTER TABLE [billing].[Invoices] ADD [IssuerJson] NVARCHAR(2000) NULL;");

        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.TAX_DOCS', N'OMS buyer tax documents', 'Oms', 12, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.TAX_DOCS');
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 1, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.TAX_DOCS'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE rfp FROM [security].[RoleFunctionPermissions] rfp JOIN [security].[Functions] f ON f.Id = rfp.FunctionId WHERE f.Code = 'OMS.TAX_DOCS';
DELETE FROM [security].[Functions] WHERE Code = 'OMS.TAX_DOCS';
ALTER TABLE [billing].[Invoices] DROP COLUMN [IssuerJson];
DROP TABLE [billing].[IssuerProfile];
DROP INDEX [IX_BuyerDocuments_Owner_Issue] ON [taxdoc].[BuyerDocuments];
ALTER TABLE [taxdoc].[BuyerDocuments] DROP CONSTRAINT [DF_BuyerDocuments_VatRate], [DF_BuyerDocuments_ShippingFee], [DF_BuyerDocuments_Discount];
ALTER TABLE [taxdoc].[BuyerDocuments] DROP COLUMN [SellerLegalName], [SellerTaxId], [SellerBranchCode], [SellerAddress], [VatRate], [ShippingFee], [Discount], [Reason];
DROP TABLE [taxdoc].[BuyerDocumentLines];");
    }
}
