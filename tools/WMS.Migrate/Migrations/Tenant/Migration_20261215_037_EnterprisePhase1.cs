using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// WMS enterprise Phase 1 (gap report 2026-12-15, Nut007 picked "1").
//
//   1. audit.ChangeLog — central append-only change history (old -> new per field).
//      Written by generic AFTER INSERT/UPDATE/DELETE triggers (audit.usp_EnableAudit),
//      so every write path (BLL, OMS jobs, raw SQL fixes) is captured inside the same
//      transaction and nothing can bypass it. Who/where comes from SESSION_CONTEXT
//      (set by TenantConnectionFactory on every connection open). The table refuses
//      UPDATE/DELETE (trigger), so rows are immutable.
//   2. Lot attributes — master.LotAttributeTemplates + Fields (which lot fields are
//      Hidden/Optional/Required at receive, plus 8 custom "lottable" fields Attr01..08
//      stored on inventory.Lots).
//   3. master.InventoryPolicies — per Owner / Product / Owner+Product / tenant default:
//      allocation strategy (FIFO, FEFO, ...), minimum remaining shelf life, lot template.
//   4. Location limits — Locations.MaxQuantity (+ existing CapacityPolicy weight/volume)
//      now enforced in StockRepository; supporting index on Stock(LocationId).
//   5. IN-TRANSIT — zone type 'Transit'; TransferOrderLines.TransitLocationId so dispatched
//      stock sits in the destination warehouse's IN-TRANSIT location until received.
//
// Index notes (each index below names the query it serves).
[Migration(20261215037L)]
[Tags("Tenant")]
public class Migration_20261215_037_EnterprisePhase1 : MigrationBase
{
    // Business tables that get the change-log trigger:
    // (table, label column = document number / code shown in search, parent column, parent table).
    internal static readonly (string Table, string? Label, string? ParentCol, string? ParentTable)[] Audited =
    {
        ("master.Warehouses", "Code", null, null),
        ("master.Zones", "Code", "WarehouseId", "master.Warehouses"),
        ("master.Locations", "Code", "WarehouseId", "master.Warehouses"),
        ("master.Owners", "Code", null, null),
        ("master.Customers", "Code", null, null),
        ("master.Products", "Code", null, null),
        ("master.ProductBarcodes", "Barcode", "ProductId", "master.Products"),
        ("master.ProductOwners", "OwnerSku", "ProductId", "master.Products"),
        ("master.ProductPackingConfigs", null, "ProductId", "master.Products"),
        ("master.UomConversions", null, "ProductId", "master.Products"),
        ("master.ProductCategories", "Code", null, null),
        ("master.UnitsOfMeasure", "Code", null, null),
        ("master.BoxTypes", "Code", null, null),
        ("master.Carriers", "Code", null, null),
        ("master.CarrierConfigs", null, "CarrierId", "master.Carriers"),
        ("master.CarrierRates", null, "CarrierId", "master.Carriers"),
        ("master.Channels", "Code", null, null),
        ("master.PackStations", "Code", null, null),
        ("master.LotAttributeTemplates", "Code", null, null),
        ("master.LotAttributeFields", "FieldKey", "TemplateId", "master.LotAttributeTemplates"),
        ("master.InventoryPolicies", null, null, null),
        ("inventory.Lots", "LotNumber", "ProductId", "master.Products"),
        ("inventory.Pallets", "PalletNumber", null, null),
        ("inventory.Adjustments", "AdjustmentNumber", null, null),
        ("inventory.TransferOrders", "TransferNumber", null, null),
        ("inventory.TransferOrderLines", null, "TransferId", "inventory.TransferOrders"),
        ("inventory.SerialNumbers", "SerialNo", "ProductId", "master.Products"),
        ("inbound.PurchaseOrders", "PoNumber", null, null),
        ("inbound.PurchaseOrderLines", null, "PurchaseOrderId", "inbound.PurchaseOrders"),
        ("inbound.ReceivingHeaders", "ReceivingNumber", null, null),
        ("inbound.ReceivingLines", null, "ReceivingHeaderId", "inbound.ReceivingHeaders"),
        ("outbound.SalesOrders", "SoNumber", null, null),
        ("outbound.SalesOrderLines", null, "SalesOrderId", "outbound.SalesOrders"),
        ("outbound.OrderAllocations", null, "SalesOrderLineId", "outbound.SalesOrderLines"),
        ("outbound.PickTasks", "PickNumber", "SalesOrderId", "outbound.SalesOrders"),
        ("outbound.PickTaskLines", null, "PickTaskId", "outbound.PickTasks"),
        ("outbound.PackTasks", "PackNumber", "SalesOrderId", "outbound.SalesOrders"),
        ("outbound.Cartons", "CartonNumber", "PackTaskId", "outbound.PackTasks"),
        ("outbound.CartonLines", null, "CartonId", "outbound.Cartons"),
        ("outbound.Shipments", "ShipmentNumber", "SalesOrderId", "outbound.SalesOrders"),
        ("outbound.PackSettings", null, null, null),
        ("counts.CycleCounts", "CountNumber", null, null),
        ("counts.CycleCountLines", null, "CycleCountId", "counts.CycleCounts"),
        ("security.Users", "Email", null, null),
        ("security.Roles", "Code", null, null),
        ("security.UserRoles", null, "UserId", "security.Users"),
        ("security.RoleFunctionPermissions", null, "RoleId", "security.Roles"),
        ("oms.Shops", "Code", null, null),
        ("oms.ChannelOrders", "OrderNo", null, null),
        ("oms.ChannelOrderLines", null, "ChannelOrderId", "oms.ChannelOrders"),
        ("oms.FulfillmentOrders", "FulfillmentNo", "ChannelOrderId", "oms.ChannelOrders"),
        ("oms.SkuMappings", null, null, null),
        ("oms.SkuMappingComponents", null, "SkuMappingId", "oms.SkuMappings"),
        ("oms.OwnerSettings", null, null, null),
        ("oms.WarehouseSettings", null, null, null),
        ("oms.OwnerWarehouseSettings", null, null, null),
        ("oms.ShopWarehouses", null, "ShopId", "oms.Shops"),
        ("oms.PriceRules", null, null, null),
        ("oms.Promotions", "Code", null, null),
        ("oms.OwnerProductPrices", null, null, null),
        ("oms.StockBufferRules", null, null, null),
        ("oms.VerificationRules", null, null, null),
        ("billing.RateCards", "Code", null, null),
        ("billing.RateCardLines", null, "RateCardId", "billing.RateCards"),
        ("billing.RateCardTiers", null, null, null),
        ("billing.SurchargeRules", null, null, null),
        ("billing.Invoices", "InvoiceNumber", null, null),
        ("billing.CreditNotes", "CreditNoteNumber", null, null),
        ("shipping.CarrierAccounts", null, null, null),
        ("shipping.CarrierSelectionRules", null, null, null),
        ("shipping.Manifests", "ManifestNumber", null, null),
        ("shipping.Parcels", "TrackingNumber", null, null),
        ("shipping.OwnerCodPayouts", null, null, null),
        ("returns.ReturnRequests", null, null, null),
        ("returns.ReturnReceipts", null, null, null),
        ("taxdoc.BuyerDocuments", "DocumentNumber", null, null),
        ("taxdoc.OwnerDocProfiles", null, null, null),
        ("integration.ApiClients", null, null, null),
        ("integration.ShopCredentials", null, null, null),
        ("integration.PlatformApps", null, null, null),
    };

    public override void Up()
    {
        // ================= 1. audit.ChangeLog =================
        Execute.Sql(@"IF SCHEMA_ID('audit') IS NULL EXEC('CREATE SCHEMA [audit]');");
        Execute.Sql(@"
CREATE TABLE [audit].[ChangeLog] (
    [Id]            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_ChangeLog] PRIMARY KEY CLUSTERED,
    [OccurredAt]    DATETIME2(3)     NOT NULL CONSTRAINT [DF_ChangeLog_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [EntityType]    VARCHAR(100)     NOT NULL,   -- schema.Table
    [EntityId]      NVARCHAR(64)     NOT NULL,
    [Action]        CHAR(1)          NOT NULL,   -- I / U / D
    [Label]         NVARCHAR(200)    NULL,       -- document number / code, for search
    [ParentType]    VARCHAR(100)     NULL,
    [ParentId]      NVARCHAR(64)     NULL,
    [OwnerId]       UNIQUEIDENTIFIER NULL,
    [WarehouseId]   UNIQUEIDENTIFIER NULL,
    [Changes]       NVARCHAR(MAX)    NULL,       -- [{""f"":field,""o"":old,""n"":new}]
    [UserId]        UNIQUEIDENTIFIER NULL,       -- no FK: the log outlives users
    [UserName]      NVARCHAR(200)    NULL,
    [Source]        VARCHAR(20)      NULL,       -- Web / Mobile / Job / Api / Sql
    [CorrelationId] VARCHAR(64)      NULL,
    [ClientIp]      VARCHAR(45)      NULL,
    [DeviceId]      NVARCHAR(100)    NULL,
    [Reason]        NVARCHAR(500)    NULL,
    CONSTRAINT [CK_ChangeLog_Action] CHECK ([Action] IN ('I','U','D'))
) WITH (DATA_COMPRESSION = PAGE);");
        Execute.Sql(@"
-- history tab of one record (newest first)
CREATE INDEX [IX_ChangeLog_Entity] ON [audit].[ChangeLog] ([EntityType], [EntityId], [Id] DESC) WITH (DATA_COMPRESSION = PAGE);
-- header history incl. its lines (e.g. SO + SO lines)
CREATE INDEX [IX_ChangeLog_Parent] ON [audit].[ChangeLog] ([ParentType], [ParentId], [Id] DESC) WHERE [ParentId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);
-- search page: date range feed (+ type/action filters resolved from the include)
CREATE INDEX [IX_ChangeLog_OccurredAt] ON [audit].[ChangeLog] ([OccurredAt] DESC) INCLUDE ([EntityType], [Action], [UserId], [OwnerId]) WITH (DATA_COMPRESSION = PAGE);
-- search page: who changed what
CREATE INDEX [IX_ChangeLog_User] ON [audit].[ChangeLog] ([UserId], [Id] DESC) WHERE [UserId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);
-- search page: document number / code prefix search (LIKE 'SO-2026%')
CREATE INDEX [IX_ChangeLog_Label] ON [audit].[ChangeLog] ([Label], [Id] DESC) WHERE [Label] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);
-- 3PL: everything for one owner (future owner portal)
CREATE INDEX [IX_ChangeLog_Owner] ON [audit].[ChangeLog] ([OwnerId], [Id] DESC) WHERE [OwnerId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);
-- all changes of one request / job run
CREATE INDEX [IX_ChangeLog_Correlation] ON [audit].[ChangeLog] ([CorrelationId]) WHERE [CorrelationId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);");
        Execute.Sql(@"
CREATE TRIGGER [audit].[TR_ChangeLog_Immutable] ON [audit].[ChangeLog]
INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51000, 'audit.ChangeLog is append-only: rows cannot be updated or deleted.', 1;
END;");

        // Generic trigger generator. Trigger body is the same for every table: it diffs
        // FOR JSON of inserted vs deleted at runtime, so new columns are picked up
        // automatically (no regeneration needed). Noise columns are skipped, secrets masked,
        // long values truncated to 1000 chars.
        Execute.Sql(@"
CREATE OR ALTER PROCEDURE [audit].[usp_EnableAudit]
    @Table       SYSNAME,          -- 'schema.Table'
    @LabelColumn SYSNAME = NULL,
    @ParentColumn SYSNAME = NULL,
    @ParentType  VARCHAR(100) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @obj INT = OBJECT_ID(@Table);
    IF @obj IS NULL RETURN;                                          -- table not in this tenant version
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = @obj AND name = 'Id') RETURN;
    IF @LabelColumn IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = @obj AND name = @LabelColumn) SET @LabelColumn = NULL;
    IF @ParentColumn IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = @obj AND name = @ParentColumn) SET @ParentColumn = NULL;

    DECLARE @sch SYSNAME = OBJECT_SCHEMA_NAME(@obj), @tbl SYSNAME = OBJECT_NAME(@obj);
    DECLARE @trg NVARCHAR(300) = QUOTENAME(@sch) + N'.' + QUOTENAME(N'TR_' + @tbl + N'_Audit');
    DECLARE @label NVARCHAR(400) = CASE WHEN @LabelColumn IS NULL THEN N'NULL'
        ELSE N'LEFT(COALESCE(JSON_VALUE(j.nj, ''$.' + @LabelColumn + N'''), JSON_VALUE(j.oj, ''$.' + @LabelColumn + N''')), 200)' END;
    DECLARE @parent NVARCHAR(400) = CASE WHEN @ParentColumn IS NULL THEN N'NULL'
        ELSE N'COALESCE(JSON_VALUE(j.nj, ''$.' + @ParentColumn + N'''), JSON_VALUE(j.oj, ''$.' + @ParentColumn + N'''))' END;
    DECLARE @ptype NVARCHAR(200) = CASE WHEN @ParentColumn IS NULL OR @ParentType IS NULL THEN N'NULL' ELSE N'''' + @ParentType + N'''' END;

    DECLARE @sql NVARCHAR(MAX) = N'
CREATE OR ALTER TRIGGER ' + @trg + N' ON ' + QUOTENAME(@sch) + N'.' + QUOTENAME(@tbl) + N'
AFTER INSERT, UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @act CHAR(1) =
        CASE WHEN EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted) THEN ''U''
             WHEN EXISTS (SELECT 1 FROM inserted) THEN ''I''
             WHEN EXISTS (SELECT 1 FROM deleted)  THEN ''D'' END;
    IF @act IS NULL RETURN;

    DECLARE @uid UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N''wms.uid''));

    INSERT INTO [audit].[ChangeLog]
        (EntityType, EntityId, [Action], Label, ParentType, ParentId, OwnerId, WarehouseId, Changes,
         UserId, UserName, Source, CorrelationId, ClientIp, DeviceId, Reason)
    SELECT ''' + @sch + N'.' + @tbl + N''', CONVERT(NVARCHAR(64), k.Id), @act,
           ' + @label + N', ' + @ptype + N', ' + @parent + N',
           TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.OwnerId''), JSON_VALUE(j.oj, ''$.OwnerId''))),
           TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.WarehouseId''), JSON_VALUE(j.oj, ''$.WarehouseId''))),
           c.ch,
           COALESCE(@uid, TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.UpdatedBy''), JSON_VALUE(j.nj, ''$.CreatedBy'')))),
           CONVERT(NVARCHAR(200), SESSION_CONTEXT(N''wms.uname'')),
           COALESCE(CONVERT(VARCHAR(20), SESSION_CONTEXT(N''wms.src'')), ''Sql''),
           CONVERT(VARCHAR(64), SESSION_CONTEXT(N''wms.cid'')),
           CONVERT(VARCHAR(45), SESSION_CONTEXT(N''wms.ip'')),
           CONVERT(NVARCHAR(100), SESSION_CONTEXT(N''wms.dev'')),
           CONVERT(NVARCHAR(500), SESSION_CONTEXT(N''wms.reason''))
    FROM (SELECT Id FROM inserted UNION SELECT Id FROM deleted) k
    CROSS APPLY (SELECT
        nj = (SELECT * FROM inserted x WHERE x.Id = k.Id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES),
        oj = (SELECT * FROM deleted  x WHERE x.Id = k.Id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) j
    CROSS APPLY (SELECT ch = (
        SELECT f = d.k,
               o = CASE WHEN d.secret = 1 AND d.ov IS NOT NULL THEN N''***'' ELSE LEFT(d.ov, 1000) END,
               n = CASE WHEN d.secret = 1 AND d.nv IS NOT NULL THEN N''***'' ELSE LEFT(d.nv, 1000) END
        FROM (SELECT k = COALESCE(n.[key], o.[key]), nv = n.[value], ov = o.[value],
                     secret = CASE WHEN COALESCE(n.[key], o.[key]) LIKE ''%Password%'' OR COALESCE(n.[key], o.[key]) LIKE ''%Secret%''
                                     OR COALESCE(n.[key], o.[key]) LIKE ''%Token%''   OR COALESCE(n.[key], o.[key]) LIKE ''%Hash%''
                                     OR COALESCE(n.[key], o.[key]) LIKE ''%ApiKey%''  OR COALESCE(n.[key], o.[key]) LIKE ''%BadgeCode%''
                                     OR COALESCE(n.[key], o.[key]) LIKE ''%Encrypted%'' THEN 1 ELSE 0 END
              FROM OPENJSON(j.nj) n FULL JOIN OPENJSON(j.oj) o ON o.[key] = n.[key]) d
        WHERE d.k NOT IN (''UpdatedAt'', ''UpdatedBy'', ''Version'', ''RowVersion'', ''LastMovementAt'', ''LastLoginAt'', ''LastLoginIp'')
          AND (@act <> ''U'' OR d.k NOT IN (''CreatedAt'', ''CreatedBy''))
          AND ISNULL(d.nv, N''<null>'') <> ISNULL(d.ov, N''<null>'')
        FOR JSON PATH)) c
    WHERE @act <> ''U'' OR c.ch IS NOT NULL;
END;';
    EXEC sys.sp_executesql @sql;
END;");

        foreach (var (table, label, parentCol, parentTable) in Audited)
        {
            Execute.Sql(
                $"EXEC [audit].[usp_EnableAudit] @Table = '{table}', " +
                $"@LabelColumn = {Q(label)}, @ParentColumn = {Q(parentCol)}, @ParentType = {Q(parentTable)};");
        }

        // ================= 2. Lot attributes =================
        Execute.Sql(@"
CREATE TABLE [master].[LotAttributeTemplates] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_LotAttributeTemplates] PRIMARY KEY DEFAULT (NEWSEQUENTIALID()),
    [Code]        VARCHAR(30)      NOT NULL,
    [Name]        NVARCHAR(100)    NOT NULL,
    [Description] NVARCHAR(500)    NULL,
    [IsActive]    BIT              NOT NULL CONSTRAINT [DF_LotAttributeTemplates_IsActive] DEFAULT (1),
    [CreatedAt]   DATETIME2        NOT NULL CONSTRAINT [DF_LotAttributeTemplates_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2        NULL,
    [CreatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_LotAttributeTemplates_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_LotAttributeTemplates_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version]     INT              NOT NULL CONSTRAINT [DF_LotAttributeTemplates_Version] DEFAULT (0)
);
-- settings list + lookup by code
CREATE UNIQUE INDEX [UX_LotAttributeTemplates_Code] ON [master].[LotAttributeTemplates] ([Code]) INCLUDE ([Name], [IsActive]);

CREATE TABLE [master].[LotAttributeFields] (
    [Id]         UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_LotAttributeFields] PRIMARY KEY DEFAULT (NEWSEQUENTIALID()),
    [TemplateId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_LotAttributeFields_Template]
                     REFERENCES [master].[LotAttributeTemplates] ([Id]) ON DELETE CASCADE,
    [FieldKey]   VARCHAR(30)      NOT NULL,
    [Label]      NVARCHAR(60)     NOT NULL,
    [DataType]   VARCHAR(10)      NOT NULL CONSTRAINT [DF_LotAttributeFields_DataType] DEFAULT ('Text'),
    [Mode]       VARCHAR(10)      NOT NULL CONSTRAINT [DF_LotAttributeFields_Mode] DEFAULT ('Optional'),
    [ListValues] NVARCHAR(1000)   NULL,      -- pipe separated, DataType = List
    [SortOrder]  INT              NOT NULL CONSTRAINT [DF_LotAttributeFields_SortOrder] DEFAULT (0),
    [CreatedAt]  DATETIME2        NOT NULL CONSTRAINT [DF_LotAttributeFields_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]  DATETIME2        NULL,
    [CreatedBy]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_LotAttributeFields_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_LotAttributeFields_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_LotAttributeFields_FieldKey] CHECK ([FieldKey] IN
        ('ExpiryDate','ManufactureDate','SupplierLotNumber',
         'Attr01','Attr02','Attr03','Attr04','Attr05','Attr06','Attr07','Attr08')),
    CONSTRAINT [CK_LotAttributeFields_DataType] CHECK ([DataType] IN ('Text','Date','Number','List')),
    CONSTRAINT [CK_LotAttributeFields_Mode] CHECK ([Mode] IN ('Hidden','Optional','Required'))
);
-- receive screen: all fields of one template in display order
CREATE UNIQUE INDEX [UX_LotAttributeFields_Template_Key] ON [master].[LotAttributeFields] ([TemplateId], [FieldKey])
    INCLUDE ([Label], [DataType], [Mode], [SortOrder]);");

        Execute.Sql(@"
ALTER TABLE [inventory].[Lots] ADD
    [Attr01] NVARCHAR(100) NULL, [Attr02] NVARCHAR(100) NULL, [Attr03] NVARCHAR(100) NULL, [Attr04] NVARCHAR(100) NULL,
    [Attr05] NVARCHAR(100) NULL, [Attr06] NVARCHAR(100) NULL, [Attr07] NVARCHAR(100) NULL, [Attr08] NVARCHAR(100) NULL,
    [StatusReason] NVARCHAR(200) NULL;");

        // Default template = today's behaviour (expiry/mfg/supplier lot all optional).
        Execute.Sql(@"
DECLARE @t UNIQUEIDENTIFIER = NEWID();
INSERT INTO [master].[LotAttributeTemplates] ([Id], [Code], [Name], [Description])
VALUES (@t, 'STANDARD', N'Standard lot', N'Expiry, manufacture date and supplier lot are optional.');
INSERT INTO [master].[LotAttributeFields] ([TemplateId], [FieldKey], [Label], [DataType], [Mode], [SortOrder]) VALUES
 (@t, 'ExpiryDate',        N'Expiry date',       'Date', 'Optional', 10),
 (@t, 'ManufactureDate',   N'Manufacture date',  'Date', 'Optional', 20),
 (@t, 'SupplierLotNumber', N'Supplier lot no.',  'Text', 'Optional', 30);

DECLARE @f UNIQUEIDENTIFIER = NEWID();
INSERT INTO [master].[LotAttributeTemplates] ([Id], [Code], [Name], [Description])
VALUES (@f, 'FOOD', N'Food / cosmetics (FEFO)', N'Expiry date required; manufacture date and supplier lot optional.');
INSERT INTO [master].[LotAttributeFields] ([TemplateId], [FieldKey], [Label], [DataType], [Mode], [SortOrder]) VALUES
 (@f, 'ExpiryDate',        N'Expiry date',       'Date', 'Required', 10),
 (@f, 'ManufactureDate',   N'Manufacture date',  'Date', 'Optional', 20),
 (@f, 'SupplierLotNumber', N'Supplier lot no.',  'Text', 'Optional', 30);");

        // ================= 3. Inventory policies =================
        Execute.Sql(@"
CREATE TABLE [master].[InventoryPolicies] (
    [Id]                        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_InventoryPolicies] PRIMARY KEY DEFAULT (NEWSEQUENTIALID()),
    [OwnerId]                   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_InventoryPolicies_Owner] REFERENCES [master].[Owners] ([Id]),
    [ProductId]                 UNIQUEIDENTIFIER NULL CONSTRAINT [FK_InventoryPolicies_Product] REFERENCES [master].[Products] ([Id]),
    [AllocationStrategy]        VARCHAR(20)      NULL,   -- FIFO / FEFO; NULL = inherit
    [MinRemainingShelfLifeDays] INT              NULL,   -- NULL = inherit, 0 = only block expired
    [LotAttributeTemplateId]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_InventoryPolicies_LotTemplate] REFERENCES [master].[LotAttributeTemplates] ([Id]),
    [IsActive]                  BIT              NOT NULL CONSTRAINT [DF_InventoryPolicies_IsActive] DEFAULT (1),
    [CreatedAt]                 DATETIME2        NOT NULL CONSTRAINT [DF_InventoryPolicies_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                 DATETIME2        NULL,
    [CreatedBy]                 UNIQUEIDENTIFIER NULL CONSTRAINT [FK_InventoryPolicies_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy]                 UNIQUEIDENTIFIER NULL CONSTRAINT [FK_InventoryPolicies_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version]                   INT              NOT NULL CONSTRAINT [DF_InventoryPolicies_Version] DEFAULT (0),
    CONSTRAINT [CK_InventoryPolicies_Strategy] CHECK ([AllocationStrategy] IS NULL OR [AllocationStrategy] IN ('FIFO','FEFO')),
    CONSTRAINT [CK_InventoryPolicies_ShelfLife] CHECK ([MinRemainingShelfLifeDays] IS NULL OR [MinRemainingShelfLifeDays] >= 0)
);
-- one row per scope (SQL Server unique treats NULL as a value: exactly one tenant default,
-- one per owner, one per product, one per owner+product). Also the resolver's seek:
-- WHERE (OwnerId = @o OR OwnerId IS NULL) AND (ProductId = @p OR ProductId IS NULL).
CREATE UNIQUE INDEX [UX_InventoryPolicies_Scope] ON [master].[InventoryPolicies] ([OwnerId], [ProductId])
    INCLUDE ([AllocationStrategy], [MinRemainingShelfLifeDays], [LotAttributeTemplateId], [IsActive]);
-- product-only lookups (product screen 'policy' panel)
CREATE INDEX [IX_InventoryPolicies_Product] ON [master].[InventoryPolicies] ([ProductId]) WHERE [ProductId] IS NOT NULL;

INSERT INTO [master].[InventoryPolicies] ([OwnerId], [ProductId], [AllocationStrategy], [MinRemainingShelfLifeDays], [LotAttributeTemplateId])
SELECT NULL, NULL, 'FIFO', 0, Id FROM [master].[LotAttributeTemplates] WHERE Code = 'STANDARD';");
        Execute.Sql(@"EXEC [audit].[usp_EnableAudit] @Table = 'master.InventoryPolicies';
EXEC [audit].[usp_EnableAudit] @Table = 'master.LotAttributeTemplates', @LabelColumn = 'Code';
EXEC [audit].[usp_EnableAudit] @Table = 'master.LotAttributeFields', @LabelColumn = 'FieldKey', @ParentColumn = 'TemplateId', @ParentType = 'master.LotAttributeTemplates';");

        // ================= 4. Location limits =================
        Execute.Sql(@"
ALTER TABLE [master].[Locations] ADD [MaxQuantity] DECIMAL(18,4) NULL;");
        Execute.Sql(@"
ALTER TABLE [master].[Locations] ADD CONSTRAINT [CK_Locations_MaxQuantity] CHECK ([MaxQuantity] IS NULL OR [MaxQuantity] > 0);

-- capacity check after every put into a bin: SUM(OnHand) / distinct products / weight+volume
-- per (Product, Uom) at one LocationId -> seek + covered.
DROP INDEX IF EXISTS [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId]) INCLUDE ([ProductId], [UomId], [OwnerId], [QuantityOnHand], [QuantityAllocated]);

-- allocation candidates: Product+Owner+Uom pool with stock, FIFO/FEFO sort done after the lot join.
CREATE INDEX [IX_Stock_AllocPool] ON [inventory].[Stock] ([ProductId], [OwnerId], [UomId])
    INCLUDE ([LocationId], [LotId], [QuantityOnHand], [QuantityAllocated], [CreatedAt]) WHERE [QuantityOnHand] > 0;

-- FEFO: lot status + expiry read per candidate (PK seek) -> covered
DROP INDEX IF EXISTS [IX_Lots_Expiry] ON [inventory].[Lots];
CREATE INDEX [IX_Lots_Expiry] ON [inventory].[Lots] ([ExpiryDate]) INCLUDE ([ProductId], [Status]) WHERE [ExpiryDate] IS NOT NULL;");

        // ================= 5. IN-TRANSIT =================
        Execute.Sql(@"
ALTER TABLE [master].[Zones] DROP CONSTRAINT [CK_Zones_Type];
ALTER TABLE [master].[Zones] ADD CONSTRAINT [CK_Zones_Type] CHECK ([Type] IN
    ('Receiving','Storage','Picking','Packing','Shipping','Staging','Quarantine','Returns','Transit'));

ALTER TABLE [inventory].[TransferOrderLines] ADD
    [TransitLocationId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_TransferOrderLines_TransitLocation] REFERENCES [master].[Locations] ([Id]),
    [QtyWrittenOff]     DECIMAL(18,4) NULL;");
        Execute.Sql(@"
-- one TRANSIT zone + IN-TRANSIT location per existing warehouse (new warehouses get one on first dispatch)
INSERT INTO [master].[Zones] ([WarehouseId], [Code], [Name], [Type])
SELECT w.Id, 'TRANSIT', N'In transit', 'Transit' FROM [master].[Warehouses] w
WHERE NOT EXISTS (SELECT 1 FROM [master].[Zones] z WHERE z.WarehouseId = w.Id AND z.Code = 'TRANSIT');

INSERT INTO [master].[Locations] ([WarehouseId], [ZoneId], [Code], [Description], [Show3D], [BinRank])
SELECT z.WarehouseId, z.Id, 'IN-TRANSIT', N'Stock dispatched from another warehouse, not yet received', 0, 9999
FROM [master].[Zones] z
WHERE z.Code = 'TRANSIT'
  AND NOT EXISTS (SELECT 1 FROM [master].[Locations] l WHERE l.WarehouseId = z.WarehouseId AND l.Code = 'IN-TRANSIT');");
    }

    public override void Down()
    {
        Execute.Sql(@"
DECLARE @s NVARCHAR(MAX) = N'';
SELECT @s += N'DROP TRIGGER ' + QUOTENAME(OBJECT_SCHEMA_NAME(t.parent_id)) + N'.' + QUOTENAME(t.name) + N';'
FROM sys.triggers t WHERE t.name LIKE 'TR[_]%[_]Audit' AND t.parent_class = 1;
EXEC sys.sp_executesql @s;
DROP TRIGGER IF EXISTS [audit].[TR_ChangeLog_Immutable];
DROP PROCEDURE IF EXISTS [audit].[usp_EnableAudit];
DROP TABLE IF EXISTS [audit].[ChangeLog];

DELETE l FROM [master].[Locations] l WHERE l.Code = 'IN-TRANSIT'
  AND NOT EXISTS (SELECT 1 FROM [inventory].[Stock] s WHERE s.LocationId = l.Id)
  AND NOT EXISTS (SELECT 1 FROM [inventory].[TransferOrderLines] t WHERE t.TransitLocationId = l.Id);
ALTER TABLE [inventory].[TransferOrderLines] DROP CONSTRAINT [FK_TransferOrderLines_TransitLocation];
ALTER TABLE [inventory].[TransferOrderLines] DROP COLUMN [TransitLocationId], [QtyWrittenOff];

DROP INDEX IF EXISTS [IX_Stock_AllocPool] ON [inventory].[Stock];
DROP INDEX IF EXISTS [IX_Stock_Location] ON [inventory].[Stock];
CREATE INDEX [IX_Stock_Location] ON [inventory].[Stock] ([LocationId]);
DROP INDEX IF EXISTS [IX_Lots_Expiry] ON [inventory].[Lots];
CREATE INDEX [IX_Lots_Expiry] ON [inventory].[Lots] ([ExpiryDate]);
ALTER TABLE [master].[Locations] DROP CONSTRAINT [CK_Locations_MaxQuantity];
ALTER TABLE [master].[Locations] DROP COLUMN [MaxQuantity];

DROP TABLE IF EXISTS [master].[InventoryPolicies];
ALTER TABLE [inventory].[Lots] DROP COLUMN [Attr01], [Attr02], [Attr03], [Attr04], [Attr05], [Attr06], [Attr07], [Attr08], [StatusReason];
DROP TABLE IF EXISTS [master].[LotAttributeFields];
DROP TABLE IF EXISTS [master].[LotAttributeTemplates];");
    }

    private static string Q(string? s) => s is null ? "NULL" : $"'{s}'";
}
