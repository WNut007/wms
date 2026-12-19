using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS carriers for off-platform orders + COD tracking:
//   - OMS.CARRIERS  carrier accounts + selection rules. MANAGER: view only (keys are ADMIN's).
//   - OMS.COD       COD board + carrier remittance import. MANAGER: view, add, edit.
//   - master.Carriers 'OWN' "ส่งเอง / ขนส่งอื่น": a carrier with no API (print our own label, key the tracking number).
//   - shipping.CarrierRemittanceLines: each line of an imported statement and how it matched.
[Migration(20261210025L)]
[Tags("Tenant")]
public class Migration_20261210_025_OmsCarriersCod : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), v.Code, v.Name, 'Oms', v.DisplayOrder, 1, SYSUTCDATETIME()
FROM (VALUES ('OMS.CARRIERS', N'OMS carriers', 7), ('OMS.COD', N'OMS COD', 8)) v(Code, Name, DisplayOrder)
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = v.Code);

INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1,
       CASE WHEN f.Code = 'OMS.COD' THEN 1 ELSE 0 END,
       CASE WHEN f.Code = 'OMS.COD' THEN 1 ELSE 0 END, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code IN ('OMS.CARRIERS', 'OMS.COD')
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] rfp WHERE rfp.RoleId = r.Id AND rfp.FunctionId = f.Id);

IF NOT EXISTS (SELECT 1 FROM [master].[Carriers] WHERE Code = 'OWN')
    INSERT INTO [master].[Carriers] (Id, Code, Name, Type, Country, Status, DisplayOrder, IsActive, CreatedAt)
    VALUES (NEWID(), 'OWN', N'ส่งเอง / ขนส่งอื่น', NULL, 'TH', 'Production', 99, 1, SYSUTCDATETIME());");

        Execute.Sql(@"
IF OBJECT_ID(N'shipping.CarrierRemittanceLines', N'U') IS NULL
CREATE TABLE [shipping].[CarrierRemittanceLines] (
    [Id]                    BIGINT             IDENTITY(1,1) NOT NULL,
    [CarrierRemittanceId]   UNIQUEIDENTIFIER   NOT NULL,
    [TrackingNumber]        VARCHAR(100)       NOT NULL,
    [Amount]                DECIMAL(18,2)      NOT NULL,
    [CodCollectionId]       UNIQUEIDENTIFIER   NULL,
    [MatchStatus]           VARCHAR(15)        NOT NULL,
    CONSTRAINT [PK_CarrierRemittanceLines] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_CarrierRemittanceLines_Remittance] FOREIGN KEY ([CarrierRemittanceId]) REFERENCES [shipping].[CarrierRemittances] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_CarrierRemittanceLines_Cod] FOREIGN KEY ([CodCollectionId]) REFERENCES [shipping].[CodCollections] ([Id]),
    CONSTRAINT [CK_CarrierRemittanceLines_Match] CHECK ([MatchStatus] IN ('Matched', 'AmountDiffers', 'NotFound', 'AlreadyRemitted'))
);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'shipping.CarrierRemittanceLines', N'U') IS NOT NULL DROP TABLE [shipping].[CarrierRemittanceLines];");
        Execute.Sql(@"
DELETE rfp FROM [security].[RoleFunctionPermissions] rfp
JOIN [security].[Functions] f ON f.Id = rfp.FunctionId
WHERE f.Code IN ('OMS.CARRIERS', 'OMS.COD');
DELETE FROM [security].[Functions] WHERE Code IN ('OMS.CARRIERS', 'OMS.COD');
DELETE FROM [master].[Carriers] WHERE Code = 'OWN'
  AND NOT EXISTS (SELECT 1 FROM [shipping].[CarrierAccounts] a JOIN [master].[Carriers] c ON c.Id = a.CarrierId WHERE c.Code = 'OWN');");
    }
}
