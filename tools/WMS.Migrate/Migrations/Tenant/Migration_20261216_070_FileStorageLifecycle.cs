using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// File storage + archive (design approved by Nut007 2026-12-16, doc "ออกแบบการจัดเก็บไฟล์และ Archive"):
//
//   documents.Files gets what lifecycle needs: FileClass (drives folder, retention, licence),
//   OwnerId / WarehouseId (3PL scope), Tier (Hot / Cold / Purged), StoreId (which configured
//   store holds the bytes), Sha256, CapturedAt, MoveToColdAt / RetainUntil (computed ONCE when
//   the file is saved, recomputed only for an owner whose policy changes), LegalHold, and a
//   tombstone (PurgedAt / PurgeReason / PurgedBy). Rows are never deleted, so FKs from
//   PackVideos / PaymentSlips / Parcels... keep working and the UI can say "deleted by policy".
//
//   documents.RetentionPolicies  per FileClass, tenant default (OwnerId NULL) + per-owner rows.
//   documents.LegalHolds         stop purge for a file, a document (EntityType/EntityId) or a whole owner.
//   documents.FileEvents         append-only audit: Uploaded / Viewed / MovedToCold / Purged / Hold...
//
// Index notes (real queries):
//   IX_Files_Entity    (rebuilt) Detail-page file list + "video of this order"; skips purged rows.
//   IX_Files_ToCold    nightly tiering: Hot rows whose MoveToColdAt has passed, 500 at a time.
//   IX_Files_Purge     nightly purge: live rows whose RetainUntil has passed.
//   IX_Files_Owner     owner file browser / portal + GB-per-owner report (billing).
//   IX_Files_Hash      duplicate file / slip detection within an owner.
//   UX_RetentionPolicies_Owner / _Default  policy lookup at save time (one row per class per owner).
//   IX_LegalHolds_Entity / _Owner / _File  purge job NOT EXISTS checks (active holds only).
//   IX_FileEvents_File / _User             file history, "who opened this video" (PDPA).
[Migration(20261216070L)]
[Tags("Tenant")]
public class Migration_20261216_070_FileStorageLifecycle : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [documents].[Files] ADD
    [FileClass]     VARCHAR(30)      NOT NULL CONSTRAINT [DF_Files_FileClass] DEFAULT ('Attachment'),
    [OwnerId]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Files_Owner] REFERENCES [master].[Owners] ([Id]),
    [WarehouseId]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Files_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [Tier]          VARCHAR(10)      NOT NULL CONSTRAINT [DF_Files_Tier] DEFAULT ('Hot'),
    [StoreId]       SMALLINT         NOT NULL CONSTRAINT [DF_Files_StoreId] DEFAULT (1),
    [Sha256]        BINARY(32)       NULL,
    [CapturedAt]    DATETIME2        NULL,
    [DurationSec]   INT              NULL,
    [HasPersonalData] BIT            NOT NULL CONSTRAINT [DF_Files_HasPersonalData] DEFAULT (0),
    [MoveToColdAt]  DATETIME2        NULL,
    [RetainUntil]   DATETIME2        NULL,
    [LegalHold]     BIT              NOT NULL CONSTRAINT [DF_Files_LegalHold] DEFAULT (0),
    [PurgedAt]      DATETIME2        NULL,
    [PurgedBy]      UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Files_PurgedBy] REFERENCES [security].[Users] ([Id]),
    [PurgeReason]   VARCHAR(20)      NULL;");

        Execute.Sql(@"
UPDATE [documents].[Files] SET [CapturedAt] = [CreatedAt] WHERE [CapturedAt] IS NULL;
ALTER TABLE [documents].[Files] ALTER COLUMN [CapturedAt] DATETIME2 NOT NULL;
ALTER TABLE [documents].[Files] ADD
    CONSTRAINT [CK_Files_Tier] CHECK ([Tier] IN ('Hot','Cold','Purged')),
    CONSTRAINT [CK_Files_FileClass] CHECK ([FileClass] IN ('PackVideo','PackPhoto','ReceivingPhoto','ReturnPhoto','PaymentSlip',
        'ShippingLabel','CartonDoc','Signature','AccountingDoc','ProductImage','Attachment','ApiPayload','Export')),
    CONSTRAINT [CK_Files_PurgeReason] CHECK ([PurgeReason] IS NULL OR [PurgeReason] IN ('Policy','Manual','OwnerOffboard','PdpaRequest')),
    CONSTRAINT [CK_Files_Purged] CHECK (([Tier] = 'Purged' AND [PurgedAt] IS NOT NULL) OR ([Tier] <> 'Purged' AND [PurgedAt] IS NULL));");

        // Backfill FileClass / Owner for what already exists.
        Execute.Sql(@"
UPDATE f SET FileClass = 'PackVideo', HasPersonalData = 1 FROM [documents].[Files] f WHERE f.Category = 'PackVideo';
UPDATE f SET FileClass = 'ShippingLabel', HasPersonalData = 1 FROM [documents].[Files] f WHERE f.Category = 'Label' OR f.EntityType = 'Parcel';
UPDATE f SET OwnerId = fo.OwnerId, WarehouseId = fo.WarehouseId
    FROM [documents].[Files] f JOIN [shipping].[Parcels] p ON p.LabelFileId = f.Id
    JOIN [oms].[FulfillmentOrders] fo ON fo.Id = p.FulfillmentOrderId;
UPDATE f SET FileClass = 'ReturnPhoto' FROM [documents].[Files] f WHERE f.EntityType LIKE 'Return%';
UPDATE f SET FileClass = 'PaymentSlip', HasPersonalData = 1, OwnerId = s.OwnerId
    FROM [documents].[Files] f JOIN [oms].[PaymentSlips] s ON s.FileId = f.Id;
UPDATE f SET FileClass = 'Signature', HasPersonalData = 1
    FROM [documents].[Files] f JOIN [shipping].[Manifests] m ON m.SignatureFileId = f.Id;
UPDATE f SET FileClass = 'ProductImage'
    FROM [documents].[Files] f JOIN [oms].[ProductListingImages] i ON i.FileId = f.Id;
UPDATE f SET FileClass = 'AccountingDoc', HasPersonalData = 1
    FROM [documents].[Files] f WHERE EXISTS (SELECT 1 FROM [taxdoc].[BuyerDocuments] b WHERE b.FileId = f.Id)
                                  OR EXISTS (SELECT 1 FROM [taxdoc].[OwnerDocProfiles] p WHERE p.TemplateFileId = f.Id);");
        Execute.Sql(@"
IF OBJECT_ID(N'billing.Invoices', N'U') IS NOT NULL
    EXEC(N'UPDATE f SET FileClass = ''AccountingDoc'' FROM [documents].[Files] f JOIN [billing].[Invoices] i ON i.DocumentFileId = f.Id;');");

        Execute.Sql(@"
CREATE TABLE [documents].[RetentionPolicies] (
    [Id]               UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_RetentionPolicies_Id] DEFAULT (NEWID()),
    [FileClass]        VARCHAR(30)      NOT NULL,
    [OwnerId]          UNIQUEIDENTIFIER NULL,
    [ColdAfterDays]    INT              NULL,   -- NULL = stays in Hot until deleted / forever
    [DeleteAfterDays]  INT              NULL,   -- NULL = keep forever
    [CreatedAt]        DATETIME2        NOT NULL CONSTRAINT [DF_RetentionPolicies_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]        DATETIME2        NULL,
    [CreatedBy]        UNIQUEIDENTIFIER NULL,
    [UpdatedBy]        UNIQUEIDENTIFIER NULL,
    [Version]          INT              NOT NULL CONSTRAINT [DF_RetentionPolicies_Version] DEFAULT (0),
    CONSTRAINT [PK_RetentionPolicies] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_RetentionPolicies_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_RetentionPolicies_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_RetentionPolicies_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_RetentionPolicies_Days] CHECK (([ColdAfterDays] IS NULL OR [ColdAfterDays] >= 1)
        AND ([DeleteAfterDays] IS NULL OR [DeleteAfterDays] >= 1)
        AND ([ColdAfterDays] IS NULL OR [DeleteAfterDays] IS NULL OR [DeleteAfterDays] >= [ColdAfterDays]))
);
CREATE UNIQUE INDEX [UX_RetentionPolicies_Owner] ON [documents].[RetentionPolicies] ([FileClass], [OwnerId]) WHERE [OwnerId] IS NOT NULL;
CREATE UNIQUE INDEX [UX_RetentionPolicies_Default] ON [documents].[RetentionPolicies] ([FileClass]) WHERE [OwnerId] IS NULL;

INSERT INTO [documents].[RetentionPolicies] ([FileClass], [OwnerId], [ColdAfterDays], [DeleteAfterDays]) VALUES
 ('PackVideo', NULL, 14, 180), ('PackPhoto', NULL, 90, 730), ('ReceivingPhoto', NULL, 90, 730),
 ('ReturnPhoto', NULL, 90, 730), ('PaymentSlip', NULL, 30, 365), ('ShippingLabel', NULL, 30, 180),
 ('CartonDoc', NULL, 30, 365), ('Signature', NULL, 365, 1825), ('AccountingDoc', NULL, 365, NULL),
 ('ProductImage', NULL, NULL, NULL), ('Attachment', NULL, 365, 1825), ('ApiPayload', NULL, 14, 365),
 ('Export', NULL, NULL, 7);");

        Execute.Sql(@"
UPDATE f SET
    MoveToColdAt = CASE WHEN p.ColdAfterDays IS NULL THEN NULL ELSE DATEADD(DAY, p.ColdAfterDays, f.CapturedAt) END,
    RetainUntil  = CASE WHEN p.DeleteAfterDays IS NULL THEN NULL ELSE DATEADD(DAY, p.DeleteAfterDays, f.CapturedAt) END
FROM [documents].[Files] f
JOIN [documents].[RetentionPolicies] p ON p.FileClass = f.FileClass AND p.OwnerId IS NULL;");

        Execute.Sql(@"
CREATE TABLE [documents].[LegalHolds] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_LegalHolds_Id] DEFAULT (NEWID()),
    [Scope]       VARCHAR(10)      NOT NULL,
    [FileId]      UNIQUEIDENTIFIER NULL,
    [EntityType]  VARCHAR(50)      NULL,
    [EntityId]    NVARCHAR(100)    NULL,
    [OwnerId]     UNIQUEIDENTIFIER NULL,
    [Reason]      NVARCHAR(300)    NOT NULL,
    [CreatedAt]   DATETIME2        NOT NULL CONSTRAINT [DF_LegalHolds_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]   UNIQUEIDENTIFIER NULL,
    [ReleasedAt]  DATETIME2        NULL,
    [ReleasedBy]  UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_LegalHolds] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_LegalHolds_File] FOREIGN KEY ([FileId]) REFERENCES [documents].[Files] ([Id]),
    CONSTRAINT [FK_LegalHolds_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_LegalHolds_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_LegalHolds_ReleasedBy] FOREIGN KEY ([ReleasedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_LegalHolds_Scope] CHECK (
           ([Scope] = 'File'   AND [FileId] IS NOT NULL)
        OR ([Scope] = 'Entity' AND [EntityType] IS NOT NULL AND [EntityId] IS NOT NULL)
        OR ([Scope] = 'Owner'  AND [OwnerId] IS NOT NULL))
);
CREATE INDEX [IX_LegalHolds_Entity] ON [documents].[LegalHolds] ([EntityType], [EntityId]) WHERE [ReleasedAt] IS NULL AND [Scope] = 'Entity';
CREATE INDEX [IX_LegalHolds_Owner] ON [documents].[LegalHolds] ([OwnerId]) WHERE [ReleasedAt] IS NULL AND [Scope] = 'Owner';
CREATE INDEX [IX_LegalHolds_File] ON [documents].[LegalHolds] ([FileId]) WHERE [ReleasedAt] IS NULL AND [Scope] = 'File';

CREATE TABLE [documents].[FileEvents] (
    [Id]          BIGINT IDENTITY(1,1) NOT NULL,
    [FileId]      UNIQUEIDENTIFIER NOT NULL,   -- no FK on purpose: append-only, cheap insert
    [EventType]   VARCHAR(20)      NOT NULL,
    [UserId]      UNIQUEIDENTIFIER NULL,
    [At]          DATETIME2        NOT NULL CONSTRAINT [DF_FileEvents_At] DEFAULT (SYSUTCDATETIME()),
    [ClientIp]    VARCHAR(45)      NULL,
    [Detail]      NVARCHAR(400)    NULL,
    CONSTRAINT [PK_FileEvents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_FileEvents_Type] CHECK ([EventType] IN ('Uploaded','Viewed','Downloaded','MovedToCold','MoveFailed',
        'Purged','PurgeFailed','HoldOn','HoldOff','RetentionChanged'))
);
CREATE INDEX [IX_FileEvents_File] ON [documents].[FileEvents] ([FileId], [Id] DESC);
CREATE INDEX [IX_FileEvents_User] ON [documents].[FileEvents] ([UserId], [At] DESC) WHERE [UserId] IS NOT NULL;");

        Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Files_Entity' AND object_id = OBJECT_ID('documents.Files'))
    DROP INDEX [IX_Files_Entity] ON [documents].[Files];
CREATE INDEX [IX_Files_Entity] ON [documents].[Files] ([EntityType], [EntityId], [CreatedAt] DESC)
    INCLUDE ([FileClass], [FileName], [FileSize], [Tier]) WHERE [PurgedAt] IS NULL AND [IsArchived] = 0;
CREATE INDEX [IX_Files_ToCold] ON [documents].[Files] ([MoveToColdAt]) INCLUDE ([StoreId], [RetainUntil], [LegalHold])
    WHERE [Tier] = 'Hot' AND [MoveToColdAt] IS NOT NULL;
CREATE INDEX [IX_Files_Purge] ON [documents].[Files] ([RetainUntil]) INCLUDE ([Tier], [StoreId], [OwnerId], [EntityType], [EntityId])
    WHERE [PurgedAt] IS NULL AND [LegalHold] = 0 AND [RetainUntil] IS NOT NULL;
CREATE INDEX [IX_Files_Owner] ON [documents].[Files] ([OwnerId], [FileClass], [CapturedAt] DESC) INCLUDE ([FileSize], [Tier])
    WHERE [PurgedAt] IS NULL;
CREATE INDEX [IX_Files_Hash] ON [documents].[Files] ([OwnerId], [Sha256]) WHERE [Sha256] IS NOT NULL;");

        // Policy changes go into the central audit trail (audit.ChangeLog).
        Execute.Sql(@"
IF OBJECT_ID(N'audit.AuditConfig', N'U') IS NOT NULL
BEGIN
    INSERT INTO [audit].[AuditConfig] (TableName, Mode, Fields, LabelColumn, ParentColumn, ParentType)
    VALUES ('documents.RetentionPolicies', 'All', NULL, 'FileClass', NULL, NULL);
    EXEC [audit].[usp_ApplyAuditConfig] @Table = 'documents.RetentionPolicies';
END");
        // Permission for Settings > File storage (View / Edit policies, Approve = legal hold).
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'MASTER.FILE_STORAGE', N'File storage & retention', 'Master', 90, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] WHERE Code = 'MASTER.FILE_STORAGE');
INSERT INTO [security].[RoleFunctionPermissions] (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 1, 1, 0, 1, SYSUTCDATETIME()
FROM [security].[Roles] r CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'MASTER.FILE_STORAGE'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] x WHERE x.RoleId = r.Id AND x.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE x FROM [security].[RoleFunctionPermissions] x JOIN [security].[Functions] f ON f.Id = x.FunctionId
WHERE f.Code = 'MASTER.FILE_STORAGE';
DELETE FROM [security].[Functions] WHERE Code = 'MASTER.FILE_STORAGE';
IF OBJECT_ID(N'audit.AuditConfig', N'U') IS NOT NULL
BEGIN
    UPDATE [audit].[AuditConfig] SET Mode = 'Off' WHERE TableName = 'documents.RetentionPolicies';
    EXEC [audit].[usp_ApplyAuditConfig] @Table = 'documents.RetentionPolicies';
    DELETE FROM [audit].[AuditConfig] WHERE TableName = 'documents.RetentionPolicies';
END
DROP TABLE IF EXISTS [documents].[FileEvents];
DROP TABLE IF EXISTS [documents].[LegalHolds];
DROP TABLE IF EXISTS [documents].[RetentionPolicies];
DROP INDEX IF EXISTS [IX_Files_ToCold] ON [documents].[Files];
DROP INDEX IF EXISTS [IX_Files_Purge] ON [documents].[Files];
DROP INDEX IF EXISTS [IX_Files_Owner] ON [documents].[Files];
DROP INDEX IF EXISTS [IX_Files_Hash] ON [documents].[Files];
DROP INDEX IF EXISTS [IX_Files_Entity] ON [documents].[Files];
CREATE INDEX [IX_Files_Entity] ON [documents].[Files] ([EntityType], [EntityId], [CreatedAt] DESC) WHERE [IsArchived] = 0;
ALTER TABLE [documents].[Files] DROP CONSTRAINT [CK_Files_Tier], [CK_Files_FileClass], [CK_Files_PurgeReason], [CK_Files_Purged],
    [FK_Files_Owner], [FK_Files_Warehouse], [FK_Files_PurgedBy],
    [DF_Files_FileClass], [DF_Files_Tier], [DF_Files_StoreId], [DF_Files_HasPersonalData], [DF_Files_LegalHold];
ALTER TABLE [documents].[Files] DROP COLUMN [FileClass], [OwnerId], [WarehouseId], [Tier], [StoreId], [Sha256], [CapturedAt],
    [DurationSec], [HasPersonalData], [MoveToColdAt], [RetainUntil], [LegalHold], [PurgedAt], [PurgedBy], [PurgeReason];");
    }
}
