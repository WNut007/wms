using FluentMigrator;

namespace WMS.Migrate.Migrations.Master;

// ADR-022 public integration API. master.ApiKeys maps a key id to its tenant so
// api.shipcodehub.com finds the right tenant DB from the Bearer key alone (no tenant code
// in the URL). Only SHA-256(secret) + last 4 chars are stored; the full key is shown once.
//
// The API client itself (name, Storers, scopes) lives in the tenant DB
// (integration.ApiClients); ApiClientId here has no FK because it points across databases.
// CreatedByUserId / RevokedByUserId are tenant security.Users ids, also cross-DB, so they are
// plain columns with the display name copied alongside (master audit FKs point at SuperAdmins).
//
// Queries and their indexes:
//   every API call      WHERE KeyId = @k                 -> UX_ApiKeys_KeyId INCLUDE (all the columns the
//                                                           auth handler reads: no lookup into the clustered PK)
//   client pane list    WHERE TenantId = @t AND ApiClientId = @c ORDER BY CreatedAt DESC
//                                                        -> IX_ApiKeys_Client (TenantId, ApiClientId, CreatedAt DESC)
//   live-key count      same index (Status in INCLUDE)
[Migration(20261217014L)]
[Tags("Master")]
public class Migration_20261217_014_PublicApiKeys : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
IF OBJECT_ID('master.ApiKeys', 'U') IS NULL
BEGIN
    CREATE TABLE master.ApiKeys (
        Id              UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_ApiKeys PRIMARY KEY,
        KeyId           CHAR(12)         NOT NULL,
        TenantId        UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_ApiKeys_Tenant REFERENCES master.Tenants(Id),
        ApiClientId     UNIQUEIDENTIFIER NOT NULL,
        Environment     VARCHAR(4)       NOT NULL,
        Name            NVARCHAR(100)    NOT NULL,
        SecretHash      BINARY(32)       NOT NULL,
        Last4           CHAR(4)          NOT NULL,
        Status          VARCHAR(10)      NOT NULL CONSTRAINT DF_ApiKeys_Status DEFAULT ('Active'),
        ExpiresAt       DATETIME2        NULL,
        LastUsedAt      DATETIME2        NULL,
        CreatedAt       DATETIME2        NOT NULL CONSTRAINT DF_ApiKeys_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserId UNIQUEIDENTIFIER NULL,
        CreatedByName   NVARCHAR(200)    NULL,
        RevokedAt       DATETIME2        NULL,
        RevokedByUserId UNIQUEIDENTIFIER NULL,
        RevokedByName   NVARCHAR(200)    NULL,
        CONSTRAINT CK_ApiKeys_Environment CHECK (Environment IN ('live','test')),
        CONSTRAINT CK_ApiKeys_Status CHECK (Status IN ('Active','Revoked')),
        CONSTRAINT CK_ApiKeys_Revoked CHECK ((Status = 'Revoked' AND RevokedAt IS NOT NULL) OR (Status = 'Active' AND RevokedAt IS NULL))
    );
    CREATE UNIQUE INDEX UX_ApiKeys_KeyId ON master.ApiKeys (KeyId)
        INCLUDE (TenantId, ApiClientId, Environment, SecretHash, Status, ExpiresAt);
    CREATE INDEX IX_ApiKeys_Client ON master.ApiKeys (TenantId, ApiClientId, CreatedAt DESC)
        INCLUDE (KeyId, Environment, Name, Last4, Status, ExpiresAt, LastUsedAt);
END");
    }

    public override void Down() => Execute.Sql("IF OBJECT_ID('master.ApiKeys', 'U') IS NOT NULL DROP TABLE master.ApiKeys;");
}
