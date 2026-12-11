using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 0: Address reference data (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210002L)]
[Tags("Tenant")]
public class Migration_20261210_002_CreateGeoAddressTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- master.GeoProvinces
--   Province master (official code).
CREATE TABLE [master].[GeoProvinces] (
    [Id]       UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoProvinces_Id] DEFAULT (NEWID()),
    [Code]     VARCHAR(2)         NOT NULL,  -- official 2-digit province code
    [NameTh]   NVARCHAR(100)      NOT NULL,
    [NameEn]   NVARCHAR(100)      NOT NULL,
    [Region]   VARCHAR(20)        NULL,
    CONSTRAINT [PK_GeoProvinces] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoProvinces_Code] UNIQUE ([Code])
);");

        Execute.Sql(@"-- master.GeoDistricts
--   District / khet master.
CREATE TABLE [master].[GeoDistricts] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoDistricts_Id] DEFAULT (NEWID()),
    [ProvinceId]   UNIQUEIDENTIFIER   NOT NULL,
    [Code]         VARCHAR(4)         NOT NULL,
    [NameTh]       NVARCHAR(100)      NOT NULL,
    [NameEn]       NVARCHAR(100)      NOT NULL,
    CONSTRAINT [PK_GeoDistricts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoDistricts_Code] UNIQUE ([Code]),
    CONSTRAINT [FK_GeoDistricts_Province] FOREIGN KEY ([ProvinceId]) REFERENCES [master].[GeoProvinces] ([Id])
);
CREATE INDEX [IX_GeoDistricts_Province] ON [master].[GeoDistricts] ([ProvinceId]);");

        Execute.Sql(@"-- master.GeoSubDistricts
--   Sub-district / khwaeng master.
CREATE TABLE [master].[GeoSubDistricts] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoSubDistricts_Id] DEFAULT (NEWID()),
    [DistrictId]   UNIQUEIDENTIFIER   NOT NULL,
    [Code]         VARCHAR(6)         NOT NULL,
    [NameTh]       NVARCHAR(100)      NOT NULL,
    [NameEn]       NVARCHAR(100)      NOT NULL,
    CONSTRAINT [PK_GeoSubDistricts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_GeoSubDistricts_Code] UNIQUE ([Code]),
    CONSTRAINT [FK_GeoSubDistricts_District] FOREIGN KEY ([DistrictId]) REFERENCES [master].[GeoDistricts] ([Id])
);
CREATE INDEX [IX_GeoSubDistricts_District] ON [master].[GeoSubDistricts] ([DistrictId]);");

        Execute.Sql(@"-- master.GeoPostalCodes
--   Postal code <-> sub-district (many-to-many: one code covers several sub-districts, sometimes across districts). Drives the entry cascade: type postal code first, pick the sub-district, district and province fill themselves.
CREATE TABLE [master].[GeoPostalCodes] (
    [Id]              UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_GeoPostalCodes_Id] DEFAULT (NEWID()),
    [PostalCode]      VARCHAR(5)         NOT NULL,
    [SubDistrictId]   UNIQUEIDENTIFIER   NOT NULL,
    CONSTRAINT [PK_GeoPostalCodes] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_GeoPostalCodes_SubDistrict] FOREIGN KEY ([SubDistrictId]) REFERENCES [master].[GeoSubDistricts] ([Id])
);
CREATE UNIQUE INDEX [UX_GeoPostalCodes_Code_SubDistrict] ON [master].[GeoPostalCodes] ([PostalCode], [SubDistrictId]);
CREATE INDEX [IX_GeoPostalCodes_SubDistrict] ON [master].[GeoPostalCodes] ([SubDistrictId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'master.GeoPostalCodes', N'U') IS NOT NULL DROP TABLE [master].[GeoPostalCodes];");
        Execute.Sql(@"IF OBJECT_ID(N'master.GeoSubDistricts', N'U') IS NOT NULL DROP TABLE [master].[GeoSubDistricts];");
        Execute.Sql(@"IF OBJECT_ID(N'master.GeoDistricts', N'U') IS NOT NULL DROP TABLE [master].[GeoDistricts];");
        Execute.Sql(@"IF OBJECT_ID(N'master.GeoProvinces', N'U') IS NOT NULL DROP TABLE [master].[GeoProvinces];");
    }
}
