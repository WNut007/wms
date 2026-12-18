using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Set 2 real build (2026-12-18): warehouse / zone / location setup screens (/Master/Warehouses, /Master/Locations).
//  - master.Warehouses: English name, status, split address (postcode-first), floors, area, cut-off, default, temp note,
//    pack video, flow zones (receive / ship / return / QC) + transit location. Type CK widened with Cold + Bonded.
//  - master.WarehouseHours (new, 1 row per weekday). Holidays reuse master.HolidayCalendar (Type 'Company').
//  - master.WarehouseDocks: leveller + truck size (now audited under the warehouse).
//  - master.Zones: pick sequence, rotation, mix SKU, max kg, allow pick / putaway, replenish-from, min-max, ABC, floor,
//    camera / sensor codes, allowed Storer codes.
//  - master.Locations: kind (rack/shelf/floor/lane/station), block reason, mix lot, ABC.
// Indexes (real queries):
//  - IX_Locations_Wh_Zone_Status (WarehouseId, ZoneId, Status) INCLUDE (Code, LocKind, MaxQuantity): location list per
//    warehouse filtered by zone / tab, ordered by code (UX_Locations_Warehouse_Code serves the plain list).
//  - UX_WarehouseHours (WarehouseId, DayNo); IX_HolidayCalendar_Wh_Date (WarehouseId, Date) for the warehouse pane.
//  Stock per location is read through the existing IX_Stock_Location (LocationId INCLUDE qty).
[Migration(20261218081L)]
[Tags("Tenant")]
public sealed class Migration_20261218_081_SiteSetup : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [master].[Warehouses] DROP CONSTRAINT [CK_Warehouses_Type];
ALTER TABLE [master].[Warehouses] ADD CONSTRAINT [CK_Warehouses_Type] CHECK ([Type] IN ('Main','Satellite','Branch','Cold','Bonded'));
ALTER TABLE [master].[Warehouses] ADD
    [NameEn]      NVARCHAR(200) NULL,
    [Status]      VARCHAR(20)   NOT NULL CONSTRAINT [DF_Warehouses_Status] DEFAULT ('Active'),
    [AddrLine]    NVARCHAR(300) NULL,
    [Zip]         VARCHAR(10)   NULL,
    [SubDistrict] NVARCHAR(100) NULL,
    [District]    NVARCHAR(100) NULL,
    [Province]    NVARCHAR(100) NULL,
    [Floors]      INT           NOT NULL CONSTRAINT [DF_Warehouses_Floors] DEFAULT (1),
    [AreaSqm]     DECIMAL(12,2) NULL,
    [CutoffTime]  VARCHAR(5)    NULL,
    [IsDefault]   BIT           NOT NULL CONSTRAINT [DF_Warehouses_IsDefault] DEFAULT (0),
    [TempNote]    NVARCHAR(50)  NULL,
    [PackVideo]   BIT           NOT NULL CONSTRAINT [DF_Warehouses_PackVideo] DEFAULT (1),
    [RecvZone]    VARCHAR(20)   NULL,
    [ShipZone]    VARCHAR(20)   NULL,
    [ReturnZone]  VARCHAR(20)   NULL,
    [QcZone]      VARCHAR(20)   NULL,
    [TransitLoc]  VARCHAR(20)   NULL;");
        Execute.Sql(@"
UPDATE [master].[Warehouses] SET [Status] = CASE WHEN [IsActive] = 1 THEN 'Active' ELSE 'Inactive' END, [TransitLoc] = 'IN-TRANSIT';
ALTER TABLE [master].[Warehouses] ADD CONSTRAINT [CK_Warehouses_Status] CHECK ([Status] IN ('Active','Onboarding','Inactive'));

CREATE TABLE [master].[WarehouseHours] (
    [Id]          UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_WarehouseHours] PRIMARY KEY,
    [WarehouseId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_WarehouseHours_Warehouse] REFERENCES [master].[Warehouses] ([Id]) ON DELETE CASCADE,
    [DayNo]       TINYINT          NOT NULL CONSTRAINT [CK_WarehouseHours_Day] CHECK ([DayNo] BETWEEN 1 AND 7),
    [IsOpen]      BIT              NOT NULL,
    [OpenTime]    VARCHAR(5)       NULL,
    [CloseTime]   VARCHAR(5)       NULL,
    [CutoffTime]  VARCHAR(5)       NULL,
    [Rounds]      VARCHAR(100)     NULL,
    [CreatedAt]   DATETIME2        NOT NULL CONSTRAINT [DF_WarehouseHours_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CreatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_WarehouseHours_CreatedBy] REFERENCES [security].[Users] ([Id]),
    [UpdatedAt]   DATETIME2        NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER NULL CONSTRAINT [FK_WarehouseHours_UpdatedBy] REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_WarehouseHours] ON [master].[WarehouseHours] ([WarehouseId], [DayNo]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HolidayCalendar_Wh_Date' AND object_id = OBJECT_ID('master.HolidayCalendar'))
    CREATE INDEX [IX_HolidayCalendar_Wh_Date] ON [master].[HolidayCalendar] ([WarehouseId], [Date]) INCLUDE ([Name], [Notes], [IsActive]);

ALTER TABLE [master].[WarehouseDocks] ADD
    [HasLeveller] BIT          NOT NULL CONSTRAINT [DF_WarehouseDocks_Leveller] DEFAULT (1),
    [TruckSize]   NVARCHAR(20) NULL;

ALTER TABLE [master].[Zones] ADD
    [PickSequence] INT           NULL,
    [Rotation]     VARCHAR(10)   NULL CONSTRAINT [CK_Zones_Rotation] CHECK ([Rotation] IS NULL OR [Rotation] IN ('FIFO','FEFO','LIFO')),
    [AllowMixSku]  BIT           NOT NULL CONSTRAINT [DF_Zones_AllowMixSku] DEFAULT (1),
    [MaxWeightKg]  DECIMAL(12,2) NULL,
    [AllowPick]    BIT           NOT NULL CONSTRAINT [DF_Zones_AllowPick] DEFAULT (1),
    [AllowPutaway] BIT           NOT NULL CONSTRAINT [DF_Zones_AllowPutaway] DEFAULT (1),
    [ReplenFrom]   VARCHAR(100)  NULL,
    [MinMax]       BIT           NOT NULL CONSTRAINT [DF_Zones_MinMax] DEFAULT (0),
    [AbcClass]     CHAR(1)       NULL,
    [FloorNo]      INT           NOT NULL CONSTRAINT [DF_Zones_FloorNo] DEFAULT (1),
    [CameraCode]   VARCHAR(30)   NULL,
    [SensorCode]   VARCHAR(30)   NULL,
    [StorerCodes]  VARCHAR(300)  NULL;

ALTER TABLE [master].[Locations] ADD
    [LocKind]     VARCHAR(10)   NULL CONSTRAINT [CK_Locations_LocKind] CHECK ([LocKind] IS NULL OR [LocKind] IN ('rack','shelf','floor','lane','station')),
    [BlockReason] NVARCHAR(200) NULL,
    [AllowMixLot] BIT           NOT NULL CONSTRAINT [DF_Locations_AllowMixLot] DEFAULT (1),
    [AbcClass]    CHAR(1)       NULL;");
        Execute.Sql(@"
CREATE INDEX [IX_Locations_Wh_Zone_Status] ON [master].[Locations] ([WarehouseId], [ZoneId], [Status]) INCLUDE ([Code], [LocKind], [MaxQuantity]);

INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
    ('master.WarehouseHours', 'DayNo', 'WarehouseId', 'master.Warehouses'),
    ('master.WarehouseDocks', 'Code', 'WarehouseId', 'master.Warehouses')) v (t, l, pc, pt)
WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
EXEC [audit].[usp_EnableAudit] @Table = 'master.Warehouses';
EXEC [audit].[usp_EnableAudit] @Table = 'master.Zones';
EXEC [audit].[usp_EnableAudit] @Table = 'master.Locations';
EXEC [audit].[usp_EnableAudit] @Table = 'master.WarehouseHours';
EXEC [audit].[usp_EnableAudit] @Table = 'master.WarehouseDocks';");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE audit.AuditConfig WHERE TableName IN ('master.WarehouseHours','master.WarehouseDocks');
DROP TRIGGER IF EXISTS [master].[TR_WarehouseDocks_Audit];
DROP INDEX [IX_Locations_Wh_Zone_Status] ON [master].[Locations];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HolidayCalendar_Wh_Date' AND object_id = OBJECT_ID('master.HolidayCalendar'))
    DROP INDEX [IX_HolidayCalendar_Wh_Date] ON [master].[HolidayCalendar];
DROP TABLE [master].[WarehouseHours];
ALTER TABLE [master].[Locations] DROP CONSTRAINT [CK_Locations_LocKind], [DF_Locations_AllowMixLot];
ALTER TABLE [master].[Locations] DROP COLUMN [LocKind], [BlockReason], [AllowMixLot], [AbcClass];
ALTER TABLE [master].[Zones] DROP CONSTRAINT [CK_Zones_Rotation], [DF_Zones_AllowMixSku], [DF_Zones_AllowPick], [DF_Zones_AllowPutaway], [DF_Zones_MinMax], [DF_Zones_FloorNo];
ALTER TABLE [master].[Zones] DROP COLUMN [PickSequence], [Rotation], [AllowMixSku], [MaxWeightKg], [AllowPick], [AllowPutaway], [ReplenFrom], [MinMax], [AbcClass], [FloorNo], [CameraCode], [SensorCode], [StorerCodes];
ALTER TABLE [master].[WarehouseDocks] DROP CONSTRAINT [DF_WarehouseDocks_Leveller];
ALTER TABLE [master].[WarehouseDocks] DROP COLUMN [HasLeveller], [TruckSize];
ALTER TABLE [master].[Warehouses] DROP CONSTRAINT [CK_Warehouses_Status], [DF_Warehouses_Status], [DF_Warehouses_Floors], [DF_Warehouses_IsDefault], [DF_Warehouses_PackVideo];
ALTER TABLE [master].[Warehouses] DROP COLUMN [NameEn], [Status], [AddrLine], [Zip], [SubDistrict], [District], [Province], [Floors], [AreaSqm], [CutoffTime], [IsDefault], [TempNote], [PackVideo], [RecvZone], [ShipZone], [ReturnZone], [QcZone], [TransitLoc];
EXEC [audit].[usp_EnableAudit] @Table = 'master.Warehouses';
UPDATE [master].[Warehouses] SET [Type] = 'Main' WHERE [Type] IN ('Cold','Bonded');
ALTER TABLE [master].[Warehouses] DROP CONSTRAINT [CK_Warehouses_Type];
ALTER TABLE [master].[Warehouses] ADD CONSTRAINT [CK_Warehouses_Type] CHECK ([Type] IN ('Main','Satellite','Branch'));");
        Execute.Sql(@"
EXEC [audit].[usp_EnableAudit] @Table = 'master.Zones';
EXEC [audit].[usp_EnableAudit] @Table = 'master.Locations';");
    }
}
