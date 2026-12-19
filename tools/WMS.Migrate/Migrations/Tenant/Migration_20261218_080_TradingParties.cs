using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Trading-party masters (Nut007 OK'd mockup set 1, 2026-12-18): Storer / Consignee / Supplier screens.
//   Storer   = master.Owners with OwnerType Self / Customer3PL / VMI   (stock owner, 3PL client)
//   Supplier = master.Owners with OwnerType Supplier / VMI             (PO + ASN already point SupplierId here)
//   Consignee = master.Customers (ship-to party, now scoped to a Storer) + master.CustomerShipTos
// New columns hold the company data, working rules (receiving / rotation / lot / serial / pack video) and the
// supplier receiving rules. Contacts and supplier SKU codes get child tables. Service rates stay in
// billing.RateCards (the Storer screen only shows the active card).
// Indexes (real queries):
//   IX_Owners_Type_Status   storer + supplier lists: WHERE OwnerType IN (..) [AND Status = ..] ORDER BY Code
//   IX_Owners_Parent        supplier list filtered by Storer; storer pane "suppliers of this storer"
//   IX_OwnerContacts_Owner  pane section 2 (contacts of one owner, SortNo order)
//   IX_Customers_Owner      consignee list filtered by Storer + status
//   UX_CustomerShipTos      ship-to list of one consignee; code unique per consignee
//   UX_SupplierProducts     supplier SKU codes of one supplier; one row per (supplier, product)
//   IX_SupplierProducts_Product / _SupSku   PO line entry: supplier code -> our SKU, and our SKU -> supplier codes
//   IX_Stock_Owner          Storer list: on-hand qty + pallets per Storer (seek per page row, not a Stock scan)
//   (consignee "last order / orders in 30 days" uses the existing IX_SalesOrders_Customer)
[Migration(20261218080L)]
[Tags("Tenant")]
public sealed class Migration_20261218_080_TradingParties : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [master].[Owners] ADD
    [NameEn]          NVARCHAR(200) NULL,
    [Status]          VARCHAR(12)   NOT NULL CONSTRAINT [DF_Owners_Status] DEFAULT ('Active'),
    [ParentOwnerId]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Owners_Parent] REFERENCES [master].[Owners] ([Id]),
    [Branch]          NVARCHAR(60)  NULL,
    [Business]        NVARCHAR(200) NULL,
    [ContractStart]   DATE          NULL,
    [ContractEnd]     DATE          NULL,
    [AddrLine]        NVARCHAR(300) NULL,
    [Zip]             VARCHAR(10)   NULL,
    [SubDistrict]     NVARCHAR(100) NULL,
    [District]        NVARCHAR(100) NULL,
    [Province]        NVARCHAR(100) NULL,
    [Country]         VARCHAR(2)    NOT NULL CONSTRAINT [DF_Owners_Country] DEFAULT ('TH'),
    [Rotation]        VARCHAR(4)    NOT NULL CONSTRAINT [DF_Owners_Rotation] DEFAULT ('FIFO'),
    [LotControl]      VARCHAR(10)   NOT NULL CONSTRAINT [DF_Owners_LotControl] DEFAULT ('none'),
    [SerialControl]   VARCHAR(10)   NOT NULL CONSTRAINT [DF_Owners_SerialControl] DEFAULT ('none'),
    [RecvTolPct]      DECIMAL(5,2)  NOT NULL CONSTRAINT [DF_Owners_RecvTolPct] DEFAULT (0),
    [BlindReceive]    BIT           NOT NULL CONSTRAINT [DF_Owners_BlindReceive] DEFAULT (0),
    [OverReceive]     BIT           NOT NULL CONSTRAINT [DF_Owners_OverReceive] DEFAULT (0),
    [QcHold]          BIT           NOT NULL CONSTRAINT [DF_Owners_QcHold] DEFAULT (0),
    [LpnRequired]     BIT           NOT NULL CONSTRAINT [DF_Owners_LpnRequired] DEFAULT (0),
    [MixLot]          BIT           NOT NULL CONSTRAINT [DF_Owners_MixLot] DEFAULT (1),
    [PackVideo]       BIT           NOT NULL CONSTRAINT [DF_Owners_PackVideo] DEFAULT (0),
    [DefaultCarrier]  NVARCHAR(100) NULL,
    [CutoffTime]      VARCHAR(5)    NULL,
    [LeadDays]        INT           NULL,
    [AsnRequired]     BIT           NOT NULL CONSTRAINT [DF_Owners_AsnRequired] DEFAULT (0),
    [AsnLeadHours]    INT           NULL,
    [QcMode]          VARCHAR(4)    NOT NULL CONSTRAINT [DF_Owners_QcMode] DEFAULT ('none'),
    [Aql]             NVARCHAR(30)  NULL,
    [LabelReq]        NVARCHAR(100) NULL,
    [MinShelfPct]     INT           NULL,
    [DockHint]        NVARCHAR(30)  NULL,
    [ApptRequired]    BIT           NOT NULL CONSTRAINT [DF_Owners_ApptRequired] DEFAULT (0),
    [Incoterm]        NVARCHAR(40)  NULL;");
        Execute.Sql(@"
UPDATE [master].[Owners] SET [Status] = CASE WHEN IsActive = 1 THEN 'Active' ELSE 'Inactive' END;
ALTER TABLE [master].[Owners] ADD
    CONSTRAINT [CK_Owners_Status] CHECK ([Status] IN ('Active','Onboarding','Suspended','Inactive')),
    CONSTRAINT [CK_Owners_Rotation] CHECK ([Rotation] IN ('FIFO','FEFO','LIFO')),
    CONSTRAINT [CK_Owners_LotControl] CHECK ([LotControl] IN ('none','lot','lotexp')),
    CONSTRAINT [CK_Owners_SerialControl] CHECK ([SerialControl] IN ('none','in','out','both')),
    CONSTRAINT [CK_Owners_QcMode] CHECK ([QcMode] IN ('none','aql','full')),
    CONSTRAINT [CK_Owners_RecvTolPct] CHECK ([RecvTolPct] BETWEEN 0 AND 100),
    CONSTRAINT [CK_Owners_NotOwnParent] CHECK ([ParentOwnerId] IS NULL OR [ParentOwnerId] <> [Id]);
CREATE INDEX [IX_Owners_Type_Status] ON [master].[Owners] ([OwnerType], [Status]) INCLUDE ([Code], [Name], [ParentOwnerId]);
CREATE INDEX [IX_Owners_Parent] ON [master].[Owners] ([ParentOwnerId]) INCLUDE ([OwnerType], [Status]) WHERE [ParentOwnerId] IS NOT NULL;");

        Execute.Sql(@"
CREATE TABLE [master].[OwnerContacts] (
    [Id]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_OwnerContacts] PRIMARY KEY,
    [OwnerId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_OwnerContacts_Owner] REFERENCES [master].[Owners] ([Id]) ON DELETE CASCADE,
    [SortNo]       INT              NOT NULL CONSTRAINT [DF_OwnerContacts_SortNo] DEFAULT (0),
    [Name]         NVARCHAR(100)    NOT NULL,
    [Role]         NVARCHAR(60)     NULL,
    [Phone]        VARCHAR(30)      NULL,
    [Email]        VARCHAR(120)     NULL,
    [PortalAccess] BIT              NOT NULL CONSTRAINT [DF_OwnerContacts_Portal] DEFAULT (0),
    [Notify]       NVARCHAR(100)    NULL,
    [CreatedAt]    DATETIME2        NOT NULL CONSTRAINT [DF_OwnerContacts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OwnerContacts_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]    DATETIME2        NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OwnerContacts_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE INDEX [IX_OwnerContacts_Owner] ON [master].[OwnerContacts] ([OwnerId], [SortNo]);");

        Execute.Sql(@"
ALTER TABLE [master].[Customers] ADD
    [OwnerId]        UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Customers_Owner] REFERENCES [master].[Owners] ([Id]),
    [ConsigneeType]  VARCHAR(6)    NULL,
    [ReceiveWindow]  NVARCHAR(100) NULL,
    [ApptRequired]   BIT           NOT NULL CONSTRAINT [DF_Customers_ApptRequired] DEFAULT (0),
    [ApptLeadHours]  INT           NULL,
    [AsnRequired]    BIT           NOT NULL CONSTRAINT [DF_Customers_AsnRequired] DEFAULT (0),
    [MinShelfPct]    INT           NULL,
    [LabelReq]       NVARCHAR(100) NULL,
    [PalletReq]      NVARCHAR(60)  NULL,
    [MaxHeightCm]    INT           NULL,
    [DefaultCarrier] NVARCHAR(100) NULL,
    [PodReq]         NVARCHAR(100) NULL,
    [DocsReq]        NVARCHAR(150) NULL,
    [SingleLot]      BIT           NOT NULL CONSTRAINT [DF_Customers_SingleLot] DEFAULT (0),
    [DeliveryNote]   NVARCHAR(500) NULL;");
        Execute.Sql(@"
ALTER TABLE [master].[Customers] ADD CONSTRAINT [CK_Customers_ConsigneeType] CHECK ([ConsigneeType] IS NULL OR [ConsigneeType] IN ('mt','store','dist','b2b'));
CREATE INDEX [IX_Customers_Owner] ON [master].[Customers] ([OwnerId], [Status]) INCLUDE ([Code], [Name], [ConsigneeType]);
CREATE TABLE [master].[CustomerShipTos] (
    [Id]            UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_CustomerShipTos] PRIMARY KEY,
    [CustomerId]    UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CustomerShipTos_Customer] REFERENCES [master].[Customers] ([Id]) ON DELETE CASCADE,
    [Code]          VARCHAR(20)      NOT NULL,
    [Name]          NVARCHAR(200)    NOT NULL,
    [AddrLine]      NVARCHAR(300)    NULL,
    [Zip]           VARCHAR(10)      NULL,
    [SubDistrict]   NVARCHAR(100)    NULL,
    [District]      NVARCHAR(100)    NULL,
    [Province]      NVARCHAR(100)    NULL,
    [ReceiveWindow] NVARCHAR(100)    NULL,
    [ContactName]   NVARCHAR(100)    NULL,
    [Phone]         VARCHAR(30)      NULL,
    [IsDefault]     BIT              NOT NULL CONSTRAINT [DF_CustomerShipTos_IsDefault] DEFAULT (0),
    [IsActive]      BIT              NOT NULL CONSTRAINT [DF_CustomerShipTos_IsActive] DEFAULT (1),
    [CreatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_CustomerShipTos_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_CustomerShipTos_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]     DATETIME2        NULL,
    [UpdatedBy]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_CustomerShipTos_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_CustomerShipTos] ON [master].[CustomerShipTos] ([CustomerId], [Code]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Stock_Owner' AND object_id = OBJECT_ID('inventory.Stock'))
    CREATE INDEX [IX_Stock_Owner] ON [inventory].[Stock] ([OwnerId]) INCLUDE ([QuantityOnHand], [PalletId]);");

        Execute.Sql(@"
CREATE TABLE [master].[SupplierProducts] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_SupplierProducts] PRIMARY KEY,
    [SupplierId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SupplierProducts_Supplier] REFERENCES [master].[Owners] ([Id]) ON DELETE CASCADE,
    [ProductId]   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SupplierProducts_Product] REFERENCES [master].[Products] ([Id]),
    [SupplierSku] NVARCHAR(50)     NOT NULL,
    [PackText]    NVARCHAR(50)     NULL,
    [Moq]         DECIMAL(18,4)    NULL,
    [LeadDays]    INT              NULL,
    [Barcode]     VARCHAR(50)      NULL,
    [CreatedAt]   DATETIME2        NOT NULL CONSTRAINT [DF_SupplierProducts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SupplierProducts_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]   DATETIME2        NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SupplierProducts_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_SupplierProducts] ON [master].[SupplierProducts] ([SupplierId], [ProductId]);
CREATE INDEX [IX_SupplierProducts_Product] ON [master].[SupplierProducts] ([ProductId]);
CREATE INDEX [IX_SupplierProducts_SupSku] ON [master].[SupplierProducts] ([SupplierId], [SupplierSku]);");

        Execute.Sql(@"
INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('master.OwnerContacts', 'Name', 'OwnerId', 'master.Owners'),
    ('master.CustomerShipTos', 'Code', 'CustomerId', 'master.Customers'),
    ('master.SupplierProducts', 'SupplierSku', 'SupplierId', 'master.Owners')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'master.Owners';
EXEC [audit].[usp_EnableAudit] @Table = 'master.Customers';
EXEC [audit].[usp_EnableAudit] @Table = 'master.OwnerContacts';
EXEC [audit].[usp_EnableAudit] @Table = 'master.CustomerShipTos';
EXEC [audit].[usp_EnableAudit] @Table = 'master.SupplierProducts';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM audit.AuditConfig WHERE TableName IN ('master.OwnerContacts','master.CustomerShipTos','master.SupplierProducts');
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Stock_Owner' AND object_id = OBJECT_ID('inventory.Stock'))
    DROP INDEX [IX_Stock_Owner] ON [inventory].[Stock];
DROP TABLE [master].[SupplierProducts];
DROP TABLE [master].[CustomerShipTos];
DROP TABLE [master].[OwnerContacts];
DROP INDEX [IX_Customers_Owner] ON [master].[Customers];
ALTER TABLE [master].[Customers] DROP CONSTRAINT [CK_Customers_ConsigneeType], [FK_Customers_Owner],
    [DF_Customers_ApptRequired], [DF_Customers_AsnRequired], [DF_Customers_SingleLot];
ALTER TABLE [master].[Customers] DROP COLUMN [OwnerId], [ConsigneeType], [ReceiveWindow], [ApptRequired], [ApptLeadHours], [AsnRequired],
    [MinShelfPct], [LabelReq], [PalletReq], [MaxHeightCm], [DefaultCarrier], [PodReq], [DocsReq], [SingleLot], [DeliveryNote];
DROP INDEX [IX_Owners_Type_Status] ON [master].[Owners];
DROP INDEX [IX_Owners_Parent] ON [master].[Owners];
ALTER TABLE [master].[Owners] DROP CONSTRAINT [CK_Owners_Status], [CK_Owners_Rotation], [CK_Owners_LotControl], [CK_Owners_SerialControl],
    [CK_Owners_QcMode], [CK_Owners_RecvTolPct], [CK_Owners_NotOwnParent], [FK_Owners_Parent],
    [DF_Owners_Status], [DF_Owners_Country], [DF_Owners_Rotation], [DF_Owners_LotControl], [DF_Owners_SerialControl], [DF_Owners_RecvTolPct],
    [DF_Owners_BlindReceive], [DF_Owners_OverReceive], [DF_Owners_QcHold], [DF_Owners_LpnRequired], [DF_Owners_MixLot], [DF_Owners_PackVideo],
    [DF_Owners_AsnRequired], [DF_Owners_QcMode], [DF_Owners_ApptRequired];
ALTER TABLE [master].[Owners] DROP COLUMN [NameEn], [Status], [ParentOwnerId], [Branch], [Business], [ContractStart], [ContractEnd], [AddrLine], [Zip],
    [SubDistrict], [District], [Province], [Country], [Rotation], [LotControl], [SerialControl], [RecvTolPct], [BlindReceive], [OverReceive], [QcHold],
    [LpnRequired], [MixLot], [PackVideo], [DefaultCarrier], [CutoffTime], [LeadDays], [AsnRequired], [AsnLeadHours], [QcMode], [Aql], [LabelReq],
    [MinShelfPct], [DockHint], [ApptRequired], [Incoterm];
EXEC [audit].[usp_EnableAudit] @Table = 'master.Owners';
EXEC [audit].[usp_EnableAudit] @Table = 'master.Customers';");
    }
}
