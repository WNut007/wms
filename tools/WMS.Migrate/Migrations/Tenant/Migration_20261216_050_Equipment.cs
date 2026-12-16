using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Equipment registry (Nut007 2026-12-16): one master for every device in a warehouse — forklifts / reach trucks /
// pallet jacks, IP cameras, temperature + humidity sensors, scanners, printers, scales, tracking cards (RTLS / GPS tags).
// The floor plan + Control Room only place and show them; data arrives through the vendor-neutral ingest API
// (POST /api/v1/equipment/readings: { tag | code, at, value?, x?, y?, z?, lat?, lon?, battery? }).
//
//   master.Equipment          one row per device: type, code, zone, fixed position (X/Y/Z m, rotation) for cameras and
//                             sensors, connection (IP, stream URL, NVR channel), TagId = the tracking card bound to it
//                             (moving equipment or a person), thresholds (sensors), maintenance due, and the LATEST
//                             reading / position / battery / last seen (written by ingest, read by every screen).
//   master.EquipmentReadings  append-only history (sensor values + tag positions) for trails and charts; daily
//                             partitioning + retention job when volumes grow (same pattern as audit.ChangeLog).
//
// Index notes (real queries):
//   IX_Equipment_Wh_Type        list page per warehouse filtered by type / status; Control Room loads all of one warehouse
//                               (covering: position + latest state, no lookups).
//   UX_Equipment_Wh_Code        code unique per warehouse, search by code.
//   UX_Equipment_Tag            ingest resolves a tag id -> equipment in one seek (filtered: bound tags only).
//   IX_Equipment_Camera_Zone    cameras of a zone (Zone -> Camera ID, decided 2026-12-15).
//   PK EquipmentReadings        clustered (EquipmentId, At): trail / chart of one device over a time range = one range scan.
[Migration(20261216050L)]
[Tags("Tenant")]
public class Migration_20261216_050_Equipment : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [master].[Equipment] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_Equipment] PRIMARY KEY NONCLUSTERED,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_Equipment_Warehouse] REFERENCES [master].[Warehouses] ([Id]),
    [Type] VARCHAR(16) NOT NULL,
    [Code] VARCHAR(30) NOT NULL,
    [Name] NVARCHAR(100) NOT NULL,
    [ZoneId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Equipment_Zone] REFERENCES [master].[Zones] ([Id]),
    [X] DECIMAL(8,2) NULL, [Y] DECIMAL(8,2) NULL, [Z] DECIMAL(6,2) NULL,
    [Rotation] SMALLINT NOT NULL CONSTRAINT [DF_Equipment_Rotation] DEFAULT (0),
    [Brand] NVARCHAR(50) NULL, [Model] NVARCHAR(50) NULL, [SerialNo] NVARCHAR(60) NULL,
    [IpAddress] VARCHAR(45) NULL, [StreamUrl] NVARCHAR(400) NULL, [NvrChannel] VARCHAR(20) NULL,
    [TagId] VARCHAR(64) NULL,
    [Unit] NVARCHAR(10) NULL, [MinValue] DECIMAL(9,2) NULL, [MaxValue] DECIMAL(9,2) NULL, [WarnMargin] DECIMAL(9,2) NULL,
    [Status] VARCHAR(12) NOT NULL CONSTRAINT [DF_Equipment_Status] DEFAULT ('Active'),
    [MaintenanceDue] DATE NULL,
    [LastValue] DECIMAL(9,2) NULL, [LastX] DECIMAL(8,2) NULL, [LastY] DECIMAL(8,2) NULL, [LastZ] DECIMAL(6,2) NULL,
    [LastLat] DECIMAL(9,6) NULL, [LastLon] DECIMAL(9,6) NULL, [Battery] TINYINT NULL, [LastSeenAt] DATETIME2(3) NULL,
    [Notes] NVARCHAR(500) NULL,
    [CreatedAt] DATETIME2(3) NOT NULL CONSTRAINT [DF_Equipment_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2(3) NULL,
    [CreatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Equipment_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedBy] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Equipment_UpdatedBy] REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Equipment_Type] CHECK ([Type] IN ('Forklift','ReachTruck','PalletJack','Camera','TempSensor','HumiditySensor','Scanner','Printer','Scale','Tag','Other')),
    CONSTRAINT [CK_Equipment_Status] CHECK ([Status] IN ('Active','Maintenance','Retired')),
    CONSTRAINT [CK_Equipment_Range] CHECK ([MinValue] IS NULL OR [MaxValue] IS NULL OR [MinValue] < [MaxValue])
);
CREATE UNIQUE INDEX [UX_Equipment_Wh_Code] ON [master].[Equipment] ([WarehouseId], [Code]);
CREATE CLUSTERED INDEX [IX_Equipment_Wh_Type] ON [master].[Equipment] ([WarehouseId], [Type]);
CREATE UNIQUE INDEX [UX_Equipment_Tag] ON [master].[Equipment] ([TagId]) WHERE [TagId] IS NOT NULL;
CREATE INDEX [IX_Equipment_Camera_Zone] ON [master].[Equipment] ([ZoneId], [Code]) WHERE [Type] = 'Camera';

CREATE TABLE [master].[EquipmentReadings] (
    [EquipmentId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_EquipmentReadings_Equipment] REFERENCES [master].[Equipment] ([Id]) ON DELETE CASCADE,
    [At] DATETIME2(3) NOT NULL,
    [Value] DECIMAL(9,2) NULL,
    [X] DECIMAL(8,2) NULL, [Y] DECIMAL(8,2) NULL, [Z] DECIMAL(6,2) NULL,
    [Lat] DECIMAL(9,6) NULL, [Lon] DECIMAL(9,6) NULL,
    [Battery] TINYINT NULL,
    CONSTRAINT [PK_EquipmentReadings] PRIMARY KEY CLUSTERED ([EquipmentId], [At])
);

-- audit only what people edit; the Last* columns change on every reading and would flood audit.ChangeLog
IF OBJECT_ID('audit.AuditConfig') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM audit.AuditConfig WHERE TableName = 'master.Equipment')
    INSERT INTO audit.AuditConfig (TableName, Mode, Fields)
    VALUES ('master.Equipment', 'Fields', 'Type,Code,Name,ZoneId,X,Y,Z,Rotation,Brand,Model,SerialNo,IpAddress,StreamUrl,NvrChannel,TagId,Unit,MinValue,MaxValue,WarnMargin,Status,MaintenanceDue,Notes');
IF OBJECT_ID('audit.usp_EnableAudit') IS NOT NULL EXEC [audit].[usp_EnableAudit] 'master.Equipment';
");
    }

    public override void Down()
    {
        Execute.Sql(@"
DROP TABLE [master].[EquipmentReadings];
DROP TABLE [master].[Equipment];
IF OBJECT_ID('audit.AuditConfig') IS NOT NULL DELETE FROM audit.AuditConfig WHERE TableName = 'master.Equipment';
");
    }
}
