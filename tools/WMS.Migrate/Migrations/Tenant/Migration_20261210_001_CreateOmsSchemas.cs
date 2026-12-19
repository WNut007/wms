using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Schemas for the OMS module. CREATE SCHEMA must be alone in its batch, hence EXEC.
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210001L)]
[Tags("Tenant")]
public class Migration_20261210_001_CreateOmsSchemas : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"IF SCHEMA_ID(N'oms') IS NULL EXEC(N'CREATE SCHEMA [oms]');");

        Execute.Sql(@"IF SCHEMA_ID(N'shipping') IS NULL EXEC(N'CREATE SCHEMA [shipping]');");

        Execute.Sql(@"IF SCHEMA_ID(N'returns') IS NULL EXEC(N'CREATE SCHEMA [returns]');");

        Execute.Sql(@"IF SCHEMA_ID(N'billing') IS NULL EXEC(N'CREATE SCHEMA [billing]');");

        Execute.Sql(@"IF SCHEMA_ID(N'taxdoc') IS NULL EXEC(N'CREATE SCHEMA [taxdoc]');");

        Execute.Sql(@"IF SCHEMA_ID(N'integration') IS NULL EXEC(N'CREATE SCHEMA [integration]');");

        Execute.Sql(@"IF SCHEMA_ID(N'ai') IS NULL EXEC(N'CREATE SCHEMA [ai]');");
    }

    public override void Down()
    {
        Execute.Sql(@"IF SCHEMA_ID(N'ai') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'ai')) EXEC(N'DROP SCHEMA [ai]');");
        Execute.Sql(@"IF SCHEMA_ID(N'integration') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'integration')) EXEC(N'DROP SCHEMA [integration]');");
        Execute.Sql(@"IF SCHEMA_ID(N'taxdoc') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'taxdoc')) EXEC(N'DROP SCHEMA [taxdoc]');");
        Execute.Sql(@"IF SCHEMA_ID(N'billing') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'billing')) EXEC(N'DROP SCHEMA [billing]');");
        Execute.Sql(@"IF SCHEMA_ID(N'returns') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'returns')) EXEC(N'DROP SCHEMA [returns]');");
        Execute.Sql(@"IF SCHEMA_ID(N'shipping') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'shipping')) EXEC(N'DROP SCHEMA [shipping]');");
        Execute.Sql(@"IF SCHEMA_ID(N'oms') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'oms')) EXEC(N'DROP SCHEMA [oms]');");
    }
}
