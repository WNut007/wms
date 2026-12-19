using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Putaway Strategy (menu "กลยุทธ์จัดเก็บ", 2026-12-19): a third kind 'put' on the existing named strategies
// (outbound.Strategies + StrategyAssignments, migration 045). Settings JSON = bin-choice order (same SKU / empty / mixed),
// pick faces, tie-break, zones, reason on override, late after N hours. Assignable per warehouse / Storer / product / category;
// most specific wins. Each putaway writes the strategy code into the movement note (the "work that used it" tab).
// Seeds PUT-STD = the old built-in rule, default for every active warehouse.
// Indexes: none new. The resolver reads UX_StrategyAssignments_Scope by (Kind, WarehouseId) like alloc / pick.
[Migration(20261219120L)]
[Tags("Tenant")]
public sealed class Migration_20261219_120_PutawayStrategy : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
ALTER TABLE [outbound].[Strategies] DROP CONSTRAINT [CK_Strategies_Kind];
ALTER TABLE [outbound].[Strategies] ADD CONSTRAINT [CK_Strategies_Kind] CHECK ([Kind] IN ('alloc','pick','put'));
ALTER TABLE [outbound].[StrategyAssignments] DROP CONSTRAINT [CK_StrategyAssignments_Kind];
ALTER TABLE [outbound].[StrategyAssignments] ADD CONSTRAINT [CK_StrategyAssignments_Kind] CHECK ([Kind] IN ('alloc','pick','put'));
");
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM [outbound].[Strategies] WHERE Kind = 'put')
BEGIN
    DECLARE @s UNIQUEIDENTIFIER = NEWID();
    INSERT INTO [outbound].[Strategies] (Id, Kind, Code, Name, Note, SettingsJson) VALUES
     (@s, 'put', 'PUT-STD', N'มาตรฐาน รวม SKU เดียวกัน', N'เก็บรวมกับ SKU เดิมก่อน แล้วช่องว่าง แล้วช่องรวมสินค้า · เลี่ยงช่องหยิบ',
      N'{""steps"":[""same"",""empty"",""mixed""],""pickface"":""last"",""tie"":""rank"",""pickZone"":false,""reason"":true,""lateHours"":4,""alts"":2}');
    INSERT INTO [outbound].[StrategyAssignments] (StrategyId, Kind, WarehouseId)
    SELECT @s, 'put', Id FROM [master].[Warehouses] WHERE IsActive = 1;
END");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE FROM [outbound].[StrategyAssignments] WHERE Kind = 'put';
DELETE FROM [outbound].[Strategies] WHERE Kind = 'put';
ALTER TABLE [outbound].[StrategyAssignments] DROP CONSTRAINT [CK_StrategyAssignments_Kind];
ALTER TABLE [outbound].[StrategyAssignments] ADD CONSTRAINT [CK_StrategyAssignments_Kind] CHECK ([Kind] IN ('alloc','pick'));
ALTER TABLE [outbound].[Strategies] DROP CONSTRAINT [CK_Strategies_Kind];
ALTER TABLE [outbound].[Strategies] ADD CONSTRAINT [CK_Strategies_Kind] CHECK ([Kind] IN ('alloc','pick'));
");
    }
}
