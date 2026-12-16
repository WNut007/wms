using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// ADR-022 phase 1 (named PublicApi* because integration.ApiClients / ApiCallLog already belong to OMS order intake + platform calls): who may call api.shipcodehub.com for this tenant.
//
//   integration.PublicApiClients       one row per connected system (customer ERP, external OMS...):
//                                scopes, rate limit, IP allowlist. Keys live in master.ApiKeys.
//   integration.PublicApiClientOwners  which Storers (master.Owners) the client may read / write.
//   integration.PublicApiCallLog       one row per API call (method, path, status, ms, error code), kept 30 days.
//
// Queries and their indexes:
//   API auth (each call, cached 60 s)  PublicApiClients by Id (PK) + PublicApiClientOwners WHERE ApiClientId (PK leads)
//   clients page list                  WHERE Status / Code LIKE / Name LIKE ORDER BY Code -> UX_PublicApiClients_Code
//                                      covers the sort; the table is tiny (tens of rows) so no other index
//   "which clients can see Storer X"   IX_PublicApiClientOwners_Owner (OwnerId)
//   call log for one client            WHERE ApiClientId ORDER BY Id DESC -> IX_PublicApiCallLog_Client (ApiClientId, Id DESC)
//                                      INCLUDE the grid columns (no key lookups on a busy append-only table)
//   errors in the last day             WHERE ApiClientId AND Status >= 400 -> filtered IX_PublicApiCallLog_Errors
//   30-day purge                       WHERE Id < @cut in batches (clustered Id = time order)
//   GET /wms/v1/products?updatedSince  WHERE OwnerId AND ChangedAt > @since ORDER BY ChangedAt, Id (keyset)
//                                      -> IX_Products_Owner_Changed on the new persisted ChangedAt column
//   GET /wms/v1/inventory/balances     WHERE OwnerId [AND ProductId] -> IX_Stock_Owner INCLUDE the quantities
[Migration(20261217080L)]
[Tags("Tenant")]
public class Migration_20261217_080_IntegrationPublicApiClients : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
IF SCHEMA_ID('integration') IS NULL EXEC('CREATE SCHEMA integration');");

        Execute.Sql(@"
IF OBJECT_ID('integration.PublicApiClients', 'U') IS NULL
BEGIN
    CREATE TABLE integration.PublicApiClients (
        Id              UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_PublicApiClients PRIMARY KEY,
        Code            VARCHAR(30)      NOT NULL,
        Name            NVARCHAR(100)    NOT NULL,
        Status          VARCHAR(10)      NOT NULL CONSTRAINT DF_PublicApiClients_Status DEFAULT ('Active'),
        Scopes          VARCHAR(1000)    NOT NULL CONSTRAINT DF_PublicApiClients_Scopes DEFAULT (''),
        RateLimitPerMin INT              NOT NULL CONSTRAINT DF_PublicApiClients_Rate DEFAULT (600),
        IpAllowlist     VARCHAR(1000)    NULL,
        ContactName     NVARCHAR(100)    NULL,
        ContactEmail    NVARCHAR(200)    NULL,
        Notes           NVARCHAR(400)    NULL,
        LastCallAt      DATETIME2        NULL,
        CreatedAt       DATETIME2        NOT NULL,
        UpdatedAt       DATETIME2        NULL,
        CreatedBy       UNIQUEIDENTIFIER NULL CONSTRAINT FK_PublicApiClients_CreatedBy REFERENCES security.Users(Id),
        UpdatedBy       UNIQUEIDENTIFIER NULL CONSTRAINT FK_PublicApiClients_UpdatedBy REFERENCES security.Users(Id),
        Version         INT              NOT NULL CONSTRAINT DF_PublicApiClients_Version DEFAULT (0),
        CONSTRAINT CK_PublicApiClients_Status CHECK (Status IN ('Active','Suspended')),
        CONSTRAINT CK_PublicApiClients_Rate CHECK (RateLimitPerMin BETWEEN 1 AND 100000)
    );
    CREATE UNIQUE INDEX UX_PublicApiClients_Code ON integration.PublicApiClients (Code) INCLUDE (Name, Status);
END

IF OBJECT_ID('integration.PublicApiClientOwners', 'U') IS NULL
BEGIN
    CREATE TABLE integration.PublicApiClientOwners (
        Id          UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_PublicApiClientOwners_Id DEFAULT (NEWID()),
        ApiClientId UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_PublicApiClientOwners_Client REFERENCES integration.PublicApiClients(Id) ON DELETE CASCADE,
        OwnerId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_PublicApiClientOwners_Owner REFERENCES master.Owners(Id),
        CreatedAt   DATETIME2        NOT NULL CONSTRAINT DF_PublicApiClientOwners_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_PublicApiClientOwners PRIMARY KEY (ApiClientId, OwnerId)
    );
    CREATE UNIQUE INDEX UX_PublicApiClientOwners_Id ON integration.PublicApiClientOwners (Id);
    CREATE INDEX IX_PublicApiClientOwners_Owner ON integration.PublicApiClientOwners (OwnerId);
END

IF OBJECT_ID('integration.PublicApiCallLog', 'U') IS NULL
BEGIN
    CREATE TABLE integration.PublicApiCallLog (
        Id          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PublicApiCallLog PRIMARY KEY CLUSTERED,
        ApiClientId UNIQUEIDENTIFIER NOT NULL,
        KeyId       CHAR(12)         NOT NULL,
        Environment VARCHAR(4)       NOT NULL,
        Method      VARCHAR(7)       NOT NULL,
        Path        VARCHAR(300)     NOT NULL,
        Status      SMALLINT         NOT NULL,
        DurationMs  INT              NOT NULL,
        RequestId   VARCHAR(40)      NOT NULL,
        ErrorCode   VARCHAR(50)      NULL,
        ItemCount   INT              NULL,
        Ip          VARCHAR(45)      NULL,
        At          DATETIME2        NOT NULL CONSTRAINT DF_PublicApiCallLog_At DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_PublicApiCallLog_Client ON integration.PublicApiCallLog (ApiClientId, Id DESC)
        INCLUDE (At, Method, Path, Status, DurationMs, ErrorCode, ItemCount, RequestId, KeyId);
END");
        // Own batch: a filtered index's WHERE is bound at parse time, before the table exists.
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PublicApiCallLog_Errors' AND object_id = OBJECT_ID('integration.PublicApiCallLog'))
    CREATE INDEX IX_PublicApiCallLog_Errors ON integration.PublicApiCallLog (ApiClientId, Id DESC)
        INCLUDE (At, Status, ErrorCode) WHERE Status >= 400;");

        // History tab on the clients page (audit.ChangeLog via the shared trigger generator).
        Execute.Sql(@"
IF OBJECT_ID('audit.AuditConfig', 'U') IS NOT NULL
BEGIN
    INSERT audit.AuditConfig (TableName, Mode, LabelColumn, ParentColumn, ParentType)
    SELECT v.t, 'All', v.l, v.pc, v.pt FROM (VALUES
        ('integration.PublicApiClients', 'Code', NULL, NULL),
        ('integration.PublicApiClientOwners', 'OwnerId', 'ApiClientId', 'integration.PublicApiClients')) v (t, l, pc, pt)
    WHERE NOT EXISTS (SELECT 1 FROM audit.AuditConfig a WHERE a.TableName = v.t);
    EXEC [audit].[usp_EnableAudit] @Table = 'integration.PublicApiClients';
    EXEC [audit].[usp_EnableAudit] @Table = 'integration.PublicApiClientOwners';
END");

        // Public API sync reads: products changed since X, stock per Storer.
        Execute.Sql(@"
IF COL_LENGTH('master.Products', 'ChangedAt') IS NULL
    ALTER TABLE master.Products ADD ChangedAt AS COALESCE(UpdatedAt, CreatedAt) PERSISTED;");
        Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Products_Owner_Changed' AND object_id = OBJECT_ID('master.Products'))
    CREATE INDEX IX_Products_Owner_Changed ON master.Products (OwnerId, ChangedAt, Id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Stock_Owner' AND object_id = OBJECT_ID('inventory.Stock'))
    CREATE INDEX IX_Stock_Owner ON inventory.Stock (OwnerId, ProductId)
        INCLUDE (LocationId, LotId, QuantityOnHand, QuantityAllocated, LastMovementAt);");

        // Permission: ADMIN gets every active function automatically (PermissionRepository).
        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'INTEGRATION.API', N'API clients, keys and webhooks', 'Integration', 1, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'INTEGRATION.API');");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE rfp FROM [security].[RoleFunctionPermissions] rfp
JOIN [security].[Functions] f ON f.Id = rfp.FunctionId WHERE f.Code = 'INTEGRATION.API';
DELETE FROM [security].[Functions] WHERE Code = 'INTEGRATION.API';
IF OBJECT_ID('audit.AuditConfig', 'U') IS NOT NULL
    DELETE FROM audit.AuditConfig WHERE TableName IN ('integration.PublicApiClients', 'integration.PublicApiClientOwners');
DROP INDEX IF EXISTS IX_Stock_Owner ON inventory.Stock;
DROP INDEX IF EXISTS IX_Products_Owner_Changed ON master.Products;
IF COL_LENGTH('master.Products', 'ChangedAt') IS NOT NULL ALTER TABLE master.Products DROP COLUMN ChangedAt;
DROP TABLE IF EXISTS integration.PublicApiCallLog;
DROP TABLE IF EXISTS integration.PublicApiClientOwners;
DROP TABLE IF EXISTS integration.PublicApiClients;");
    }
}
