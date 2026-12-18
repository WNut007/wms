using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Serial capture at receive + pick, and checking outbound serials against what came in (Nut007 2026-12-18).
// Config lives on master.InventoryPolicies next to the lot template (SKU > Storer > tenant default, NULL = inherit):
//   SerialInbound  None | Optional | Required        scan serials when receiving
//   SerialOutbound None | Pick | Pack | PickPack     where serials are scanned going out
//   SerialCheck    None | Warn | Strict              outbound serial must be one we received (InStock)
//   SerialCheckLocation / SerialCheckLot             strict also checks the picked location / reserved lot
//   SerialPerLevel Base | Case                       one serial per base unit or per case (Pack Key)
//   SerialPattern / SerialMinLen / SerialMaxLen / SerialNormalize (trim + upper) / SerialAllowPaste
//   SerialLegacy: stock already on hand when serial became Required -> Scan (count it later) | Exempt (old units pass Strict with a warning)
// Save model (Nut007: 1,000 serials in one go must survive a timeout): every scan is written on the server at once.
//   inbound.ReceivingSerialDrafts   scans for a draft receipt line (ReceiptKey = draft header id, LineKey = line key the
//                                   screen keeps across draft saves). Post turns them into SerialNumbers (InStock) +
//                                   inbound.ReceivingLineSerials + SerialMovements(Receive) in one set-based statement.
//   outbound.PickTaskLineSerials    scans while picking; the serial goes to Status 'Picked' right away (reserved).
// Existing SKUs with TrackingMethod 'LotAndSerial' keep today's behaviour: Inbound Optional, Outbound Pack, Check None.
// Indexes (real queries):
// - PK ReceivingSerialDrafts (ReceiptKey, LineKey, SerialNo): panel list / count per line, resume after re-login,
//   idempotent re-send of the same scan (PK hit = no-op).
// - UX_ReceivingSerialDrafts_Serial (OwnerId, ProductId, SerialNo): one serial cannot be drafted twice (other line,
//   other receipt, other device) — seek per scan.
// - UX_SerialNumbers_Owner_Product_Serial rebuilt with INCLUDE (Status, CurrentLocationId, LotId, CycleNo): the
//   per-scan "already in stock?" (receive) and strict pick check read only this index.
// - IX_SerialNumbers_Location (CurrentLocationId, ProductId) INCLUDE (Status, SerialNo, LotId) filtered: serials at a
//   location (location page, count, stock mismatch).
// - PK ReceivingLineSerials (ReceivingLineId, SerialId) + IX (SerialId): serials of a posted line / which receipt a
//   serial came in on.
// - PK PickTaskLineSerials (PickTaskLineId, SerialId) + UX (SerialId) WHERE Status='Picked': picked serials of a line,
//   and a serial can be on only one live pick (pack check reads it by SerialId).
// - IX_InventoryPolicies_Serial (OwnerId, ProductId) INCLUDE serial modes WHERE ProductId IS NOT NULL: Storer page
//   "SKUs of this Storer with their own serial setting" (filtered indexes cannot use OR, so the filter is product rows).
[Migration(20261218095L)]
[Tags("Tenant")]
public sealed class Migration_20261218_095_SerialTracking : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF COL_LENGTH('master.InventoryPolicies', 'SerialInbound') IS NULL
    ALTER TABLE [master].[InventoryPolicies] ADD
        [SerialInbound]       VARCHAR(10)   NULL CONSTRAINT [CK_InventoryPolicies_SerialInbound]
            CHECK ([SerialInbound] IN ('None','Optional','Required')),
        [SerialOutbound]      VARCHAR(10)   NULL CONSTRAINT [CK_InventoryPolicies_SerialOutbound]
            CHECK ([SerialOutbound] IN ('None','Pick','Pack','PickPack')),
        [SerialCheck]         VARCHAR(10)   NULL CONSTRAINT [CK_InventoryPolicies_SerialCheck]
            CHECK ([SerialCheck] IN ('None','Warn','Strict')),
        [SerialCheckLocation] BIT           NULL,
        [SerialCheckLot]      BIT           NULL,
        [SerialPerLevel]      VARCHAR(10)   NULL CONSTRAINT [CK_InventoryPolicies_SerialPerLevel]
            CHECK ([SerialPerLevel] IN ('Base','Case')),
        [SerialPattern]       NVARCHAR(200) NULL,
        [SerialMinLen]        TINYINT       NULL,
        [SerialMaxLen]        TINYINT       NULL,
        [SerialNormalize]     BIT           NULL,
        [SerialAllowPaste]    BIT           NULL,
        [SerialLegacy]        VARCHAR(10)   NULL CONSTRAINT [CK_InventoryPolicies_SerialLegacy]
            CHECK ([SerialLegacy] IN ('Scan','Exempt'));

IF COL_LENGTH('inventory.SerialNumbers', 'ReceivedVia') IS NULL
    ALTER TABLE [inventory].[SerialNumbers] ADD [ReceivedVia] VARCHAR(10) NULL
        CONSTRAINT [CK_SerialNumbers_ReceivedVia] CHECK ([ReceivedVia] IN ('Receive','Pack','Pick','Import','Adjust'));

IF COL_LENGTH('inbound.ReceivingLines', 'LineKey') IS NULL
    ALTER TABLE [inbound].[ReceivingLines] ADD [LineKey] UNIQUEIDENTIFIER NULL;");

        Execute.Sql(@"
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_Status];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_Status] CHECK ([Status] IN
    ('InStock','Allocated','Picked','Packed','Shipped','Returned','Quarantine','Blocked','Scrapped'));
UPDATE [inventory].[SerialNumbers] SET [ReceivedVia] = 'Pack' WHERE [ReceivedVia] IS NULL;
ALTER TABLE [inventory].[SerialMovements] DROP CONSTRAINT [CK_SerialMovements_Action];
ALTER TABLE [inventory].[SerialMovements] ADD CONSTRAINT [CK_SerialMovements_Action] CHECK ([Action] IN
    ('Receive','Putaway','Pick','Unpick','Pack','Unpack','Ship','Return','Reactivate','Block','Unblock','Adjust','Scrap'));

DROP INDEX IF EXISTS [UX_SerialNumbers_Owner_Product_Serial] ON [inventory].[SerialNumbers];
CREATE UNIQUE INDEX [UX_SerialNumbers_Owner_Product_Serial] ON [inventory].[SerialNumbers] ([OwnerId], [ProductId], [SerialNo])
    INCLUDE ([Status], [CurrentLocationId], [LotId], [CycleNo]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SerialNumbers_Location')
    CREATE INDEX [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers] ([CurrentLocationId], [ProductId])
        INCLUDE ([Status], [SerialNo], [LotId]) WHERE [CurrentLocationId] IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_InventoryPolicies_Serial')
    CREATE INDEX [IX_InventoryPolicies_Serial] ON [master].[InventoryPolicies] ([OwnerId], [ProductId])
        INCLUDE ([SerialInbound], [SerialOutbound], [SerialCheck]) WHERE [ProductId] IS NOT NULL;");

        Execute.Sql(@"
IF OBJECT_ID('inbound.ReceivingSerialDrafts') IS NULL
BEGIN
CREATE TABLE [inbound].[ReceivingSerialDrafts] (
    [ReceiptKey] UNIQUEIDENTIFIER NOT NULL,
    [LineKey]    UNIQUEIDENTIFIER NOT NULL,
    [SerialNo]   NVARCHAR(100)    NOT NULL,
    [OwnerId]    UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ReceivingSerialDrafts_Owner] REFERENCES [master].[Owners] ([Id]),
    [ProductId]  UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ReceivingSerialDrafts_Product] REFERENCES [master].[Products] ([Id]),
    [ScanId]     UNIQUEIDENTIFIER NULL,
    [DeviceId]   VARCHAR(100)     NULL,
    [Warning]    NVARCHAR(200)    NULL,
    [ScannedBy]  UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingSerialDrafts_User] REFERENCES [security].[Users] ([Id]),
    [ScannedAt]  DATETIME2        NOT NULL CONSTRAINT [DF_ReceivingSerialDrafts_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ReceivingSerialDrafts] PRIMARY KEY CLUSTERED ([ReceiptKey], [LineKey], [SerialNo])
);
CREATE UNIQUE INDEX [UX_ReceivingSerialDrafts_Serial] ON [inbound].[ReceivingSerialDrafts] ([OwnerId], [ProductId], [SerialNo])
    INCLUDE ([ReceiptKey], [LineKey]);
END

IF OBJECT_ID('inbound.ReceivingLineSerials') IS NULL
BEGIN
CREATE TABLE [inbound].[ReceivingLineSerials] (
    [ReceivingLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ReceivingLineSerials_Line] REFERENCES [inbound].[ReceivingLines] ([Id]),
    [SerialId]        UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_ReceivingLineSerials_Serial] REFERENCES [inventory].[SerialNumbers] ([Id]),
    [CycleNo]         INT              NOT NULL,
    [ScannedBy]       UNIQUEIDENTIFIER NULL CONSTRAINT [FK_ReceivingLineSerials_User] REFERENCES [security].[Users] ([Id]),
    [ScannedAt]       DATETIME2        NOT NULL,
    CONSTRAINT [PK_ReceivingLineSerials] PRIMARY KEY CLUSTERED ([ReceivingLineId], [SerialId])
);
CREATE INDEX [IX_ReceivingLineSerials_Serial] ON [inbound].[ReceivingLineSerials] ([SerialId]);
END

IF OBJECT_ID('outbound.PickTaskLineSerials') IS NULL
BEGIN
CREATE TABLE [outbound].[PickTaskLineSerials] (
    [PickTaskLineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PickTaskLineSerials_Line] REFERENCES [outbound].[PickTaskLines] ([Id]),
    [SerialId]       UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_PickTaskLineSerials_Serial] REFERENCES [inventory].[SerialNumbers] ([Id]),
    [CycleNo]        INT              NOT NULL,
    [Status]         VARCHAR(10)      NOT NULL CONSTRAINT [DF_PickTaskLineSerials_Status] DEFAULT ('Picked')
        CONSTRAINT [CK_PickTaskLineSerials_Status] CHECK ([Status] IN ('Picked','Packed','Removed')),
    [Warning]        NVARCHAR(200)    NULL,
    [DeviceId]       VARCHAR(100)     NULL,
    [ScannedBy]      UNIQUEIDENTIFIER NULL CONSTRAINT [FK_PickTaskLineSerials_User] REFERENCES [security].[Users] ([Id]),
    [ScannedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_PickTaskLineSerials_At] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_PickTaskLineSerials] PRIMARY KEY CLUSTERED ([PickTaskLineId], [SerialId])
);
CREATE UNIQUE INDEX [UX_PickTaskLineSerials_Live] ON [outbound].[PickTaskLineSerials] ([SerialId])
    INCLUDE ([PickTaskLineId]) WHERE [Status] = 'Picked';
END");

        // Today's LotAndSerial SKUs: serials only at the pack station, no check (unchanged behaviour).
        Execute.Sql(@"
UPDATE pol SET SerialInbound = COALESCE(pol.SerialInbound, 'Optional'), SerialOutbound = COALESCE(pol.SerialOutbound, 'Pack'),
       SerialCheck = COALESCE(pol.SerialCheck, 'None')
FROM master.InventoryPolicies pol JOIN master.Products p ON p.Id = pol.ProductId
WHERE pol.OwnerId IS NULL AND p.TrackingMethod = 'LotAndSerial';
INSERT master.InventoryPolicies (Id, OwnerId, ProductId, SerialInbound, SerialOutbound, SerialCheck, IsActive, CreatedAt)
SELECT NEWID(), NULL, p.Id, 'Optional', 'Pack', 'None', 1, SYSUTCDATETIME()
FROM master.Products p
WHERE p.TrackingMethod = 'LotAndSerial'
  AND NOT EXISTS (SELECT 1 FROM master.InventoryPolicies x WHERE x.ProductId = p.Id AND x.OwnerId IS NULL);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP TABLE IF EXISTS [outbound].[PickTaskLineSerials];
DROP TABLE IF EXISTS [inbound].[ReceivingLineSerials];
DROP TABLE IF EXISTS [inbound].[ReceivingSerialDrafts];
DROP INDEX IF EXISTS [IX_InventoryPolicies_Serial] ON [master].[InventoryPolicies];
DROP INDEX IF EXISTS [IX_SerialNumbers_Location] ON [inventory].[SerialNumbers];
DROP INDEX IF EXISTS [UX_SerialNumbers_Owner_Product_Serial] ON [inventory].[SerialNumbers];
CREATE UNIQUE INDEX [UX_SerialNumbers_Owner_Product_Serial] ON [inventory].[SerialNumbers] ([OwnerId], [ProductId], [SerialNo]);
UPDATE [inventory].[SerialNumbers] SET [Status] = 'InStock' WHERE [Status] = 'Picked';
DELETE FROM [inventory].[SerialMovements] WHERE [Action] = 'Unpick';
ALTER TABLE [inventory].[SerialMovements] DROP CONSTRAINT [CK_SerialMovements_Action];
ALTER TABLE [inventory].[SerialMovements] ADD CONSTRAINT [CK_SerialMovements_Action] CHECK ([Action] IN
    ('Receive','Putaway','Pick','Pack','Unpack','Ship','Return','Reactivate','Block','Unblock','Adjust','Scrap'));
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_Status];
ALTER TABLE [inventory].[SerialNumbers] ADD CONSTRAINT [CK_SerialNumbers_Status] CHECK ([Status] IN
    ('InStock','Allocated','Packed','Shipped','Returned','Quarantine','Blocked','Scrapped'));
ALTER TABLE [inventory].[SerialNumbers] DROP CONSTRAINT [CK_SerialNumbers_ReceivedVia];
ALTER TABLE [inventory].[SerialNumbers] DROP COLUMN [ReceivedVia];
ALTER TABLE [inbound].[ReceivingLines] DROP COLUMN [LineKey];
ALTER TABLE [master].[InventoryPolicies] DROP CONSTRAINT [CK_InventoryPolicies_SerialInbound], [CK_InventoryPolicies_SerialOutbound],
    [CK_InventoryPolicies_SerialCheck], [CK_InventoryPolicies_SerialPerLevel], [CK_InventoryPolicies_SerialLegacy];
ALTER TABLE [master].[InventoryPolicies] DROP COLUMN [SerialInbound], [SerialOutbound], [SerialCheck], [SerialCheckLocation],
    [SerialCheckLot], [SerialPerLevel], [SerialPattern], [SerialMinLen], [SerialMaxLen], [SerialNormalize], [SerialAllowPaste], [SerialLegacy];");
    }
}
