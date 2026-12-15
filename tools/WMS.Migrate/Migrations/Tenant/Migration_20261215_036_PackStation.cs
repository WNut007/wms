using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Scan-to-pack station (owner approved mockup v6, 2026-12-15).
//   - Cartons become N per pack task (Seq, Status Open|Closed|Voided, pieces, open/close audit, station).
//   - CartonLines: what is in each carton (one row per carton + pack-task line), serials per line.
//   - PackStationSessions + PackScanEvents: append-only scan audit trail (every scan, ok or rejected).
//   - SerialNumbers: ONE permanent row per (Owner, Product, SerialNo) + append-only SerialMovements with a
//     CycleNo, so a serial that comes back is reactivated (cycle + 1) and its full history stays traceable.
//   - BoxTypes: scan barcode + shared/owner-specific; OwnerBoxTypes = per-owner allow list, hotkey, charge mode.
//   - PackSettings: pack proof (none/photo/video), defaults per tenant with per-owner override.
//   - IntegrationOutbox: order.packed / carton.closed events for outbound APIs.
// Every query of the pack screen has its index here (see DESIGN.md "Index table").
[Migration(20261215036L)]
[Tags("Tenant")]
public class Migration_20261215_036_PackStation : MigrationBase
{
    public override void Up()
    {
        // ---- Cartons: N per task -------------------------------------------------------------
        Execute.Sql(@"
DROP INDEX IF EXISTS [UX_Cartons_PackTask] ON [outbound].[Cartons];
ALTER TABLE [outbound].[Cartons] ADD
    [Seq]              INT              NOT NULL CONSTRAINT [DF_Cartons_Seq] DEFAULT (1),
    [Status]           VARCHAR(10)      NOT NULL CONSTRAINT [DF_Cartons_Status] DEFAULT ('Closed'),
    [OwnerId]          UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Cartons_Owner] REFERENCES [master].[Owners] ([Id]),
    [Pieces]           DECIMAL(18,4)    NOT NULL CONSTRAINT [DF_Cartons_Pieces] DEFAULT (0),
    [OpenedAt]         DATETIME2        NULL,
    [OpenedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Cartons_OpenedBy] REFERENCES [security].[Users] ([Id]),
    [ClosedAt]         DATETIME2        NULL,
    [ClosedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Cartons_ClosedBy] REFERENCES [security].[Users] ([Id]),
    [PackStationId]    UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Cartons_PackStation] REFERENCES [master].[PackStations] ([Id]),
    [StationSessionId] UNIQUEIDENTIFIER NULL,
    [PrintCount]       INT              NOT NULL CONSTRAINT [DF_Cartons_PrintCount] DEFAULT (0);");
        Execute.Sql(@"
UPDATE c SET ClosedAt = c.CreatedAt, OpenedAt = c.CreatedAt,
    OwnerId = (SELECT TOP 1 l.OwnerId FROM [outbound].[PackTaskLines] l WHERE l.PackTaskId = c.PackTaskId)
FROM [outbound].[Cartons] c;
ALTER TABLE [outbound].[Cartons] ADD CONSTRAINT [CK_Cartons_Status] CHECK ([Status] IN ('Open','Closed','Voided'));
ALTER TABLE [outbound].[Cartons] ADD CONSTRAINT [CK_Cartons_Pieces_NonNegative] CHECK ([Pieces] >= 0);
-- carton navigator: current/prev/next by Seq, keyset pages of 50 (B2B orders with hundreds of cartons)
CREATE UNIQUE INDEX [UX_Cartons_PackTask_Seq] ON [outbound].[Cartons] ([PackTaskId], [Seq] DESC) INCLUDE ([Status], [Pieces], [BoxTypeId], [CartonNumber]);
-- at most one open carton per task
CREATE UNIQUE INDEX [UX_Cartons_PackTask_Open] ON [outbound].[Cartons] ([PackTaskId]) WHERE [Status] = 'Open';
-- station productivity + owner billing (closed cartons per box type)
CREATE INDEX [IX_Cartons_Station_Closed] ON [outbound].[Cartons] ([PackStationId], [ClosedAt]) WHERE [Status] = 'Closed';
CREATE INDEX [IX_Cartons_Owner_Closed] ON [outbound].[Cartons] ([OwnerId], [ClosedAt]) INCLUDE ([BoxTypeId]) WHERE [Status] = 'Closed';");

        // ---- Stations + sessions -------------------------------------------------------------
        Execute.Sql(@"
ALTER TABLE [master].[PackStations] ADD
    [Name]            NVARCHAR(100) NULL,
    [ManifestPrinter] NVARCHAR(100) NULL,
    [LabelPrinter]    NVARCHAR(100) NULL,
    [ScaleDevice]     NVARCHAR(100) NULL,
    [CameraDevice]    NVARCHAR(100) NULL,
    [DeviceKey]       VARCHAR(64)   NULL;");
        Execute.Sql(@"
CREATE UNIQUE INDEX [UX_PackStations_DeviceKey] ON [master].[PackStations] ([DeviceKey]) WHERE [DeviceKey] IS NOT NULL;
CREATE TABLE [outbound].[PackStationSessions] (
    [Id]            UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_PackStationSessions_Id] DEFAULT (NEWID()),
    [PackStationId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PackStationSessions_Station] REFERENCES [master].[PackStations] ([Id]),
    [UserId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PackStationSessions_User] REFERENCES [security].[Users] ([Id]),
    [StartedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_PackStationSessions_StartedAt] DEFAULT (SYSUTCDATETIME()),
    [EndedAt]       DATETIME2        NULL,
    [DeviceInfo]    NVARCHAR(200)    NULL,
    CONSTRAINT [PK_PackStationSessions] PRIMARY KEY CLUSTERED ([Id])
);
-- one live session per station; operator history
CREATE UNIQUE INDEX [UX_PackStationSessions_Live] ON [outbound].[PackStationSessions] ([PackStationId]) WHERE [EndedAt] IS NULL;
CREATE INDEX [IX_PackStationSessions_User] ON [outbound].[PackStationSessions] ([UserId], [StartedAt] DESC);");

        // ---- Box types: scan barcode, shared vs owner, per-owner allow list ---------------------
        Execute.Sql(@"
ALTER TABLE [master].[BoxTypes] ADD
    [Barcode]  VARCHAR(50)      NULL,
    [IsShared] BIT              NOT NULL CONSTRAINT [DF_BoxTypes_IsShared] DEFAULT (1),
    [OwnerId]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_BoxTypes_Owner] REFERENCES [master].[Owners] ([Id]);");
        Execute.Sql(@"
CREATE UNIQUE INDEX [UX_BoxTypes_Barcode] ON [master].[BoxTypes] ([Barcode]) WHERE [Barcode] IS NOT NULL;
CREATE INDEX [IX_BoxTypes_Owner] ON [master].[BoxTypes] ([OwnerId]) WHERE [OwnerId] IS NOT NULL;
ALTER TABLE [master].[BoxTypes] ADD CONSTRAINT [CK_BoxTypes_SharedOwner] CHECK (([IsShared] = 1 AND [OwnerId] IS NULL) OR ([IsShared] = 0 AND [OwnerId] IS NOT NULL));
CREATE TABLE [master].[OwnerBoxTypes] (
    [OwnerId]    UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_OwnerBoxTypes_Owner] REFERENCES [master].[Owners] ([Id]),
    [BoxTypeId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_OwnerBoxTypes_BoxType] REFERENCES [master].[BoxTypes] ([Id]) ON DELETE CASCADE,
    [SortOrder]  INT              NOT NULL CONSTRAINT [DF_OwnerBoxTypes_SortOrder] DEFAULT (0),
    [Hotkey]     TINYINT          NULL,
    [ChargeMode] VARCHAR(10)      NOT NULL CONSTRAINT [DF_OwnerBoxTypes_ChargeMode] DEFAULT ('RateCard'),
    [IsActive]   BIT              NOT NULL CONSTRAINT [DF_OwnerBoxTypes_IsActive] DEFAULT (1),
    [UpdatedAt]  DATETIME2        NULL,
    [UpdatedBy]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_OwnerBoxTypes_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [PK_OwnerBoxTypes] PRIMARY KEY CLUSTERED ([OwnerId], [BoxTypeId]),
    CONSTRAINT [CK_OwnerBoxTypes_Hotkey] CHECK ([Hotkey] IS NULL OR [Hotkey] BETWEEN 1 AND 9),
    CONSTRAINT [CK_OwnerBoxTypes_ChargeMode] CHECK ([ChargeMode] IN ('RateCard','NoCharge'))
);
CREATE UNIQUE INDEX [UX_OwnerBoxTypes_Hotkey] ON [master].[OwnerBoxTypes] ([OwnerId], [Hotkey]) WHERE [Hotkey] IS NOT NULL;");

        // ---- Serials: one permanent row + append-only movements (cycle aware) ------------------
        Execute.Sql(@"
CREATE TABLE [inventory].[SerialNumbers] (
    [Id]                UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_SerialNumbers_Id] DEFAULT (NEWID()),
    [OwnerId]           UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SerialNumbers_Owner] REFERENCES [master].[Owners] ([Id]),
    [ProductId]         UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SerialNumbers_Product] REFERENCES [master].[Products] ([Id]),
    [SerialNo]          NVARCHAR(100)    NOT NULL,
    [Status]            VARCHAR(12)      NOT NULL CONSTRAINT [DF_SerialNumbers_Status] DEFAULT ('InStock'),
    [CycleNo]           INT              NOT NULL CONSTRAINT [DF_SerialNumbers_CycleNo] DEFAULT (1),
    [LotId]             UNIQUEIDENTIFIER NULL,
    [CurrentLocationId] UNIQUEIDENTIFIER NULL,
    [CurrentCartonId]   UNIQUEIDENTIFIER NULL,
    [CreatedAt]         DATETIME2        NOT NULL CONSTRAINT [DF_SerialNumbers_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2        NULL,
    [CreatedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SerialNumbers_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SerialNumbers_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    [Version]           INT              NOT NULL CONSTRAINT [DF_SerialNumbers_Version] DEFAULT (0),
    CONSTRAINT [PK_SerialNumbers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_SerialNumbers_Status] CHECK ([Status] IN ('InStock','Allocated','Packed','Shipped','Returned','Quarantine','Blocked','Scrapped')),
    CONSTRAINT [CK_SerialNumbers_CycleNo] CHECK ([CycleNo] >= 1)
);
-- never two live rows for the same serial of the same product + owner
CREATE UNIQUE INDEX [UX_SerialNumbers_Owner_Product_Serial] ON [inventory].[SerialNumbers] ([OwnerId], [ProductId], [SerialNo]);
-- pack scan resolver: serial typed alone, owner known from the order
CREATE INDEX [IX_SerialNumbers_Owner_Serial] ON [inventory].[SerialNumbers] ([OwnerId], [SerialNo]) INCLUDE ([ProductId], [Status], [CycleNo], [CurrentCartonId]);
CREATE INDEX [IX_SerialNumbers_Carton] ON [inventory].[SerialNumbers] ([CurrentCartonId]) WHERE [CurrentCartonId] IS NOT NULL;
CREATE INDEX [IX_SerialNumbers_Product_Status] ON [inventory].[SerialNumbers] ([ProductId], [Status]);
CREATE TABLE [inventory].[SerialMovements] (
    [Id]         BIGINT IDENTITY(1,1) NOT NULL,
    [SerialId]   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SerialMovements_Serial] REFERENCES [inventory].[SerialNumbers] ([Id]),
    [CycleNo]    INT              NOT NULL,
    [Action]     VARCHAR(12)      NOT NULL,
    [FromStatus] VARCHAR(12)      NULL,
    [ToStatus]   VARCHAR(12)      NOT NULL,
    [RefType]    VARCHAR(30)      NULL,
    [RefId]      UNIQUEIDENTIFIER NULL,
    [RefNumber]  VARCHAR(50)      NULL,
    [LocationId] UNIQUEIDENTIFIER NULL,
    [UserId]     UNIQUEIDENTIFIER NULL CONSTRAINT [FK_SerialMovements_User] REFERENCES [security].[Users] ([Id]),
    [DeviceId]   VARCHAR(100)     NULL,
    [Reason]     NVARCHAR(500)    NULL,
    [At]         DATETIME2        NOT NULL CONSTRAINT [DF_SerialMovements_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_SerialMovements] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_SerialMovements_Action] CHECK ([Action] IN ('Receive','Putaway','Pick','Pack','Unpack','Ship','Return','Reactivate','Block','Unblock','Adjust','Scrap'))
);
CREATE INDEX [IX_SerialMovements_Serial] ON [inventory].[SerialMovements] ([SerialId], [Id]);
CREATE INDEX [IX_SerialMovements_Ref] ON [inventory].[SerialMovements] ([RefType], [RefId]) WHERE [RefId] IS NOT NULL;");

        // ---- What is in each carton --------------------------------------------------------------
        Execute.Sql(@"
CREATE TABLE [outbound].[CartonLines] (
    [Id]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_CartonLines_Id] DEFAULT (NEWID()),
    [CartonId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLines_Carton] REFERENCES [outbound].[Cartons] ([Id]) ON DELETE CASCADE,
    [PackTaskLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLines_PackTaskLine] REFERENCES [outbound].[PackTaskLines] ([Id]),
    [ProductId]      UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLines_Product] REFERENCES [master].[Products] ([Id]),
    [OwnerId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLines_Owner] REFERENCES [master].[Owners] ([Id]),
    [UomId]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLines_Uom] REFERENCES [master].[UnitsOfMeasure] ([Id]),
    [Quantity]       DECIMAL(18,4)    NOT NULL,
    [LastScanAt]     DATETIME2        NOT NULL CONSTRAINT [DF_CartonLines_LastScanAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_CartonLines_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2        NULL,
    [CreatedBy]      UNIQUEIDENTIFIER NULL CONSTRAINT [FK_CartonLines_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy]      UNIQUEIDENTIFIER NULL CONSTRAINT [FK_CartonLines_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [PK_CartonLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_CartonLines_Quantity] CHECK ([Quantity] > 0)
);
-- one row per carton + task line (scan = UPDATE +qty); covering for carton content + totals
CREATE UNIQUE INDEX [UX_CartonLines_Carton_Line] ON [outbound].[CartonLines] ([CartonId], [PackTaskLineId]) INCLUDE ([Quantity], [ProductId], [LastScanAt]);
-- packed-so-far per task line (remaining qty check on every scan)
CREATE INDEX [IX_CartonLines_PackTaskLine] ON [outbound].[CartonLines] ([PackTaskLineId]) INCLUDE ([Quantity]);
CREATE TABLE [outbound].[CartonLineSerials] (
    [CartonLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLineSerials_Line] REFERENCES [outbound].[CartonLines] ([Id]) ON DELETE CASCADE,
    [SerialId]     UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_CartonLineSerials_Serial] REFERENCES [inventory].[SerialNumbers] ([Id]),
    [CycleNo]      INT              NOT NULL,
    [At]           DATETIME2        NOT NULL CONSTRAINT [DF_CartonLineSerials_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_CartonLineSerials] PRIMARY KEY CLUSTERED ([CartonLineId], [SerialId])
);
CREATE INDEX [IX_CartonLineSerials_Serial] ON [outbound].[CartonLineSerials] ([SerialId]);");

        // ---- Scan audit (append-only) ---------------------------------------------------------
        Execute.Sql(@"
CREATE TABLE [outbound].[PackScanEvents] (
    [Id]               BIGINT IDENTITY(1,1) NOT NULL,
    [PackTaskId]       UNIQUEIDENTIFIER NULL,
    [CartonId]         UNIQUEIDENTIFIER NULL,
    [StationSessionId] UNIQUEIDENTIFIER NULL,
    [OwnerId]          UNIQUEIDENTIFIER NULL,
    [Action]           VARCHAR(12)      NOT NULL,
    [RawValue]         NVARCHAR(200)    NULL,
    [ProductId]        UNIQUEIDENTIFIER NULL,
    [Quantity]         DECIMAL(18,4)    NULL,
    [Result]           VARCHAR(10)      NOT NULL,
    [Reason]           NVARCHAR(300)    NULL,
    [UserId]           UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackScanEvents_User] REFERENCES [security].[Users] ([Id]),
    [DeviceId]         VARCHAR(100)     NULL,
    [CorrelationId]    UNIQUEIDENTIFIER NULL,
    [At]               DATETIME2        NOT NULL CONSTRAINT [DF_PackScanEvents_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_PackScanEvents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_PackScanEvents_Action] CHECK ([Action] IN ('ScanOrder','OpenCarton','ScanItem','RemoveItem','CloseCarton','Reprint','ReopenCarton','ChangeBox','CloseOrder','ShortClose','Error')),
    CONSTRAINT [CK_PackScanEvents_Result] CHECK ([Result] IN ('Ok','Rejected'))
);
-- order audit log on the pack screen (latest first), station shift log, purge/report by time
CREATE INDEX [IX_PackScanEvents_Task] ON [outbound].[PackScanEvents] ([PackTaskId], [Id] DESC) WHERE [PackTaskId] IS NOT NULL;
CREATE INDEX [IX_PackScanEvents_Session] ON [outbound].[PackScanEvents] ([StationSessionId], [Id] DESC) WHERE [StationSessionId] IS NOT NULL;
CREATE INDEX [IX_PackScanEvents_At] ON [outbound].[PackScanEvents] ([At]);");

        // ---- Pack proof + station behaviour (tenant default + per-owner override) ----------------
        Execute.Sql(@"
CREATE TABLE [outbound].[PackSettings] (
    [Id]                UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_PackSettings_Id] DEFAULT (NEWID()),
    [OwnerId]           UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackSettings_Owner] REFERENCES [master].[Owners] ([Id]),
    [ScopeKey]          AS (ISNULL([OwnerId], CAST('00000000-0000-0000-0000-000000000000' AS UNIQUEIDENTIFIER))) PERSISTED,
    [ProofMode]         VARCHAR(10)      NOT NULL CONSTRAINT [DF_PackSettings_ProofMode] DEFAULT ('None'),
    [ProofRequired]     BIT              NOT NULL CONSTRAINT [DF_PackSettings_ProofRequired] DEFAULT (0),
    [RecordAudio]       BIT              NOT NULL CONSTRAINT [DF_PackSettings_RecordAudio] DEFAULT (0),
    [RetentionDays]     INT              NOT NULL CONSTRAINT [DF_PackSettings_RetentionDays] DEFAULT (10),
    [AutoPrintManifest] BIT              NOT NULL CONSTRAINT [DF_PackSettings_AutoPrintManifest] DEFAULT (1),
    [AutoPrintCaseMark] BIT              NOT NULL CONSTRAINT [DF_PackSettings_AutoPrintCaseMark] DEFAULT (1),
    [RequireWeight]     BIT              NOT NULL CONSTRAINT [DF_PackSettings_RequireWeight] DEFAULT (0),
    [UpdatedAt]         DATETIME2        NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PackSettings_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [PK_PackSettings] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_PackSettings_ProofMode] CHECK ([ProofMode] IN ('None','Photo','Video')),
    CONSTRAINT [CK_PackSettings_Retention] CHECK ([RetentionDays] BETWEEN 1 AND 365)
);
CREATE UNIQUE INDEX [UX_PackSettings_Scope] ON [outbound].[PackSettings] ([ScopeKey]);
INSERT INTO [outbound].[PackSettings] ([OwnerId]) VALUES (NULL);");

        // ---- Outbound events for APIs ----------------------------------------------------------
        Execute.Sql(@"
CREATE TABLE [outbound].[IntegrationOutbox] (
    [Id]            BIGINT IDENTITY(1,1) NOT NULL,
    [EventType]     VARCHAR(40)      NOT NULL,
    [AggregateType] VARCHAR(30)      NOT NULL,
    [AggregateId]   UNIQUEIDENTIFIER NOT NULL,
    [OwnerId]       UNIQUEIDENTIFIER NULL,
    [PayloadJson]   NVARCHAR(MAX)    NOT NULL,
    [Status]        VARCHAR(10)      NOT NULL CONSTRAINT [DF_IntegrationOutbox_Status] DEFAULT ('Pending'),
    [Attempts]      INT              NOT NULL CONSTRAINT [DF_IntegrationOutbox_Attempts] DEFAULT (0),
    [NextAttemptAt] DATETIME2        NOT NULL CONSTRAINT [DF_IntegrationOutbox_NextAttemptAt] DEFAULT (SYSUTCDATETIME()),
    [LastError]     NVARCHAR(1000)   NULL,
    [CreatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_IntegrationOutbox_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [SentAt]        DATETIME2        NULL,
    CONSTRAINT [PK_IntegrationOutbox] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_IntegrationOutbox_Status] CHECK ([Status] IN ('Pending','Sent','Failed'))
);
CREATE INDEX [IX_IntegrationOutbox_Due] ON [outbound].[IntegrationOutbox] ([NextAttemptAt]) WHERE [Status] = 'Pending';
CREATE INDEX [IX_IntegrationOutbox_Aggregate] ON [outbound].[IntegrationOutbox] ([AggregateId]);");

        // ---- Lookups the pack scan needs ---------------------------------------------------------
        Execute.Sql(@"
-- scan order: SO -> OMS order (channel, recipient, carrier)
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FulfillmentOrders_SalesOrder')
    CREATE INDEX [IX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders] ([SalesOrderId]) INCLUDE ([ChannelOrderId]) WHERE [SalesOrderId] IS NOT NULL;
-- scan order by platform order id (the existing unique index leads with ShopId, so it cannot seek on the id alone)
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChannelOrders_ExternalOrderId')
    CREATE INDEX [IX_ChannelOrders_ExternalOrderId] ON [oms].[ChannelOrders] ([ExternalOrderId]);
-- scan item: owner SKU / owner barcode of the order owner
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ProductOwners_Owner_Barcode')
    CREATE INDEX [IX_ProductOwners_Owner_Barcode] ON [master].[ProductOwners] ([OwnerId], [OwnerBarcode]) INCLUDE ([ProductId], [IsActive]) WHERE [OwnerBarcode] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ProductOwners_Owner_Sku')
    CREATE INDEX [IX_ProductOwners_Owner_Sku] ON [master].[ProductOwners] ([OwnerId], [OwnerSku]) INCLUDE ([ProductId], [IsActive]) WHERE [OwnerSku] IS NOT NULL;");

        // ---- Permissions -------------------------------------------------------------------------
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), v.Code, v.Name, v.Module, v.Ord, 1, SYSUTCDATETIME()
FROM (VALUES ('OUTBOUND.PACK_SETTINGS', N'Pack station settings', 'Outbound', 6),
             ('INVENTORY.SERIAL_REACTIVATE', N'Reactivate serial (data fix)', 'Inventory', 20)) v(Code, Name, Module, Ord)
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = v.Code);
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 1, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code IN ('OUTBOUND.PACK_SETTINGS', 'INVENTORY.SERIAL_REACTIVATE')
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code IN ('PACKER', 'MANAGER') AND f.Code = 'OUTBOUND.PACKS'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE x FROM [security].[RoleFunctionPermissions] x JOIN [security].[Functions] f ON f.Id = x.FunctionId
WHERE f.Code IN ('OUTBOUND.PACK_SETTINGS', 'INVENTORY.SERIAL_REACTIVATE');
DELETE FROM [security].[Functions] WHERE Code IN ('OUTBOUND.PACK_SETTINGS', 'INVENTORY.SERIAL_REACTIVATE');
DROP INDEX IF EXISTS [IX_ProductOwners_Owner_Sku] ON [master].[ProductOwners];
DROP INDEX IF EXISTS [IX_ProductOwners_Owner_Barcode] ON [master].[ProductOwners];
DROP INDEX IF EXISTS [IX_FulfillmentOrders_SalesOrder] ON [oms].[FulfillmentOrders];
DROP INDEX IF EXISTS [IX_ChannelOrders_ExternalOrderId] ON [oms].[ChannelOrders];
DROP TABLE [outbound].[IntegrationOutbox];
DROP TABLE [outbound].[PackSettings];
DROP TABLE [outbound].[PackScanEvents];
DROP TABLE [outbound].[CartonLineSerials];
DROP TABLE [outbound].[CartonLines];
DROP TABLE [inventory].[SerialMovements];
DROP TABLE [inventory].[SerialNumbers];
DROP TABLE [master].[OwnerBoxTypes];
DROP INDEX [IX_BoxTypes_Owner] ON [master].[BoxTypes];
DROP INDEX [UX_BoxTypes_Barcode] ON [master].[BoxTypes];
ALTER TABLE [master].[BoxTypes] DROP CONSTRAINT [CK_BoxTypes_SharedOwner], [FK_BoxTypes_Owner], [DF_BoxTypes_IsShared];
ALTER TABLE [master].[BoxTypes] DROP COLUMN [Barcode], [IsShared], [OwnerId];
DROP TABLE [outbound].[PackStationSessions];
DROP INDEX [UX_PackStations_DeviceKey] ON [master].[PackStations];
ALTER TABLE [master].[PackStations] DROP COLUMN [Name], [ManifestPrinter], [LabelPrinter], [ScaleDevice], [CameraDevice], [DeviceKey];
DROP INDEX [IX_Cartons_Owner_Closed] ON [outbound].[Cartons];
DROP INDEX [IX_Cartons_Station_Closed] ON [outbound].[Cartons];
DROP INDEX [UX_Cartons_PackTask_Open] ON [outbound].[Cartons];
DROP INDEX [UX_Cartons_PackTask_Seq] ON [outbound].[Cartons];
ALTER TABLE [outbound].[Cartons] DROP CONSTRAINT [CK_Cartons_Status], [CK_Cartons_Pieces_NonNegative],
    [FK_Cartons_Owner], [FK_Cartons_OpenedBy], [FK_Cartons_ClosedBy], [FK_Cartons_PackStation],
    [DF_Cartons_Seq], [DF_Cartons_Status], [DF_Cartons_Pieces], [DF_Cartons_PrintCount];
ALTER TABLE [outbound].[Cartons] DROP COLUMN [Seq], [Status], [OwnerId], [Pieces], [OpenedAt], [OpenedBy], [ClosedAt], [ClosedBy], [PackStationId], [StationSessionId], [PrintCount];
CREATE UNIQUE INDEX [UX_Cartons_PackTask] ON [outbound].[Cartons] ([PackTaskId]);");
    }
}
